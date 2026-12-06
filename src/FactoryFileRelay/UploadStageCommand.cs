using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class UploadStageCommand
{
    public static int WatchAll(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (args.Length is not (6 or 7) || (args.Length == 7 && args[6] != "--stop-on-eof") ||
            !TryReadNumber(args[4], 86400, out var seconds) || !TryReadNumber(args[5], 32, out var parallelism))
        {
            error.WriteLine("Usage: FactoryFileRelay upload-watch-all <loopback-url> <scan.yaml> <state-directory> <poll-seconds 1-86400> <max-parallel 1-32> [--stop-on-eof]");
            return 2;
        }

        return ForegroundWorker.Run(args.Length == 7, error, token =>
        {
            try
            {
                var config = ScanConfiguration.Load(args[2]);
                var directory = ValidateStateDirectory(config, args[3]);
                var endpoint = new Uri(args[1]);
                RcloneRc.ValidateEndpoint(endpoint);
                var user = Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "";
                var password = Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "";
                if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password) || user.Contains(':'))
                    throw new ArgumentException("RC requires Basic authentication credentials.");
                using var state = StateSession.TryOpen(directory);
                if (state is null)
                {
                    error.WriteLine("Another FactoryFileRelay worker is running.");
                    return 3;
                }

                async Task Round(CancellationToken roundToken)
                {
                    var results = await RunParallelRoundAsync(config.Tasks, parallelism, async (task, taskToken) =>
                    {
                        using var connection = state.OpenWorkerConnection();
                        using var relay = new RcloneUploadRelay(endpoint, user, password, task.DriveFolder, task.SourceRoot);
                        return await new UploadCycle(new WorkStore(connection), relay, clock).RunAsync(task, taskToken);
                    }, roundToken);

                    for (var i = 0; i < results.Length; i++)
                    {
                        var taskId = config.Tasks[i].TaskId;
                        if (results[i].Result is { } result)
                            Report(taskId, result, output);
                        else
                            output.WriteLine(JsonSerializer.Serialize(new { taskId, failure = results[i].Failure }));
                    }
                    output.Flush();
                }

                WorkerSchedule.RunAsync(TimeSpan.FromSeconds(seconds), clock, Round, token).GetAwaiter().GetResult();
                return 0;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex) when (IsUploadFailure(ex))
            {
                error.WriteLine($"Upload stopped ({ex.GetType().Name}).");
                return 2;
            }
        });
    }

    internal static async Task<(UploadCycleResult? Result, string? Failure)[]> RunParallelRoundAsync(
        IReadOnlyList<ScanTask> tasks, int parallelism,
        Func<ScanTask, CancellationToken, Task<UploadCycleResult>> runTask, CancellationToken token)
    {
        var results = new (UploadCycleResult?, string?)[tasks.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, tasks.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
            async (index, taskToken) =>
            {
                try
                {
                    taskToken.ThrowIfCancellationRequested();
                    results[index] = (await runTask(tasks[index], taskToken), null);
                }
                catch (Exception ex) when (IsUploadFailure(ex))
                {
                    results[index] = (null, ex.GetType().Name);
                }
            });
        return results;
    }

    public static int Watch(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (args.Length is not (6 or 7) || (args.Length == 7 && args[6] != "--stop-on-eof") ||
            !TryReadNumber(args[5], 86400, out var seconds))
        {
            error.WriteLine("Usage: FactoryFileRelay upload-watch <loopback-url> <scan.yaml> <state-directory> <task-id> <poll-seconds 1-86400> [--stop-on-eof]");
            return 2;
        }

        return ForegroundWorker.Run(args.Length == 7, error,
            token => Run(args[..5], output, error, clock, TimeSpan.FromSeconds(seconds), token));
    }

    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider clock,
        TimeSpan? interval = null, CancellationToken token = default)
    {
        if (args is not [_, var endpoint, var yaml, var directory, var taskId] ||
            !TaskIdentity.IsValid(taskId))
        {
            error.WriteLine("Usage: FactoryFileRelay upload-once|upload-stage-once <loopback-url> <scan.yaml> <state-directory> <task-id>");
            return 2;
        }

        try
        {
            var config = ScanConfiguration.Load(yaml);
            var task = config.Tasks.Find(item => item.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
            if (task is null)
                throw new InvalidDataException("Upload task is not configured.");

            var stateDirectory = ValidateStateDirectory(config, directory);
            using var state = StateSession.TryOpen(stateDirectory);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            using var relay = new RcloneUploadRelay(new Uri(endpoint),
                Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
                Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", task.DriveFolder, task.SourceRoot);
            if (args[0] is "upload-once" or "upload-watch")
            {
                var cycle = new UploadCycle(state.Store, relay, clock);
                async Task<int> Round(CancellationToken roundToken) =>
                    Report(task.TaskId, await cycle.RunAsync(task, roundToken), output);

                if (interval is null)
                    return Round(token).GetAwaiter().GetResult();

                // Keep the state lock on this thread until the scheduler and its active round have stopped.
                WorkerSchedule.RunAsync(interval.Value, clock, Round, token).GetAwaiter().GetResult();
                return 0;
            }
            var pending = state.Store.PendingUploadBatches(task.TaskId);
            if (pending.Any(batch => batch.SourceRoot != task.SourceRoot || batch.DriveFolder != task.DriveFolder))
                throw new InvalidDataException("Pending upload batch differs from the configured task scope.");
            if (pending.Count == 0 && new UploadBatchPlanner(state.Store, clock).Plan(task) is { } planned)
                pending = [planned];

            var incomplete = false;
            foreach (var batch in pending)
            {
                var result = StageBatch(state.Store, relay, task, batch);
                incomplete |= result.Status != "Verified";
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    taskId = task.TaskId, batchId = batch.BatchId, members = batch.Members.Length,
                    status = result.Status, integrity = result.Integrity,
                }));
            }
            if (pending.Count == 0)
                output.WriteLine(JsonSerializer.Serialize(new { taskId = task.TaskId, status = "NoCandidates" }));
            return incomplete ? 4 : 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex) when (IsUploadFailure(ex))
        {
            error.WriteLine($"Upload stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    private static bool TryReadNumber(string value, int max, out int parsed) =>
        int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out parsed) && parsed >= 1 && parsed <= max;

    private static string ValidateStateDirectory(ScanConfiguration config, string directory)
    {
        var stateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (config.Tasks.Any(item => ScanConfiguration.Overlaps(item.SourceRoot, stateDirectory,
                Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new InvalidDataException("Upload sources and state directory must be disjoint.");
        DownloadStaging.VerifyLocalRoot(stateDirectory);
        return stateDirectory;
    }

    private static bool IsUploadFailure(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or UriFormatException
            or NotSupportedException or InvalidOperationException or SqliteException or JsonException;

    private static int Report(string taskId, UploadCycleResult result, TextWriter output)
    {
        output.WriteLine(JsonSerializer.Serialize(new
        {
            taskId, planning = result.Planning.ToString(), publishedFiles = result.PublishedFiles,
            sourceCleanup = result.SourceCleanup.Select(item => new
            {
                batchId = item.BatchId, relativePath = item.RelativePath, status = item.Status.ToString(),
            }),
            batches = result.Batches.Select(batch => new
            {
                batchId = batch.BatchId, members = batch.Members, resumed = batch.Resumed,
                status = batch.Publication?.Status.ToString(), transfer = batch.Publication?.Transfer?.Status.ToString(),
                failure = batch.Failure?.ToString(), remoteFailure = batch.RemoteFailure?.ToString(),
            }),
        }));
        output.Flush();
        return result.Planning is UploadPlanningStatus.Failed or UploadPlanningStatus.Deferred ||
            result.Batches.Any(batch => batch.Publication?.Status != BatchPublicationStatus.Published) ||
            result.SourceCleanup.Any(item => item.Status != SourceDeletionStatus.Completed) ? 4 : 0;
    }

    private static (string Status, string? Integrity) StageBatch(WorkStore store, IUploadTransferRelay relay,
        ScanTask task, UploadBatchPlan batch)
    {
        if (store.Find(new WorkKey(WorkOperation.Publication, task.TaskId, batch.BatchId, "")) is not null)
            return ("PublicationReconciliationRequired", null);

        try
        {
            var result = new UploadBatchTransfer(store, relay).VerifyAsync(task, batch.BatchId, CancellationToken.None)
                .GetAwaiter().GetResult();
            return (result.Status.ToString(), result.Integrity?.ToString());
        }
        catch (RcException ex)
        {
            return (ex.Failure.ToString(), null);
        }
    }
}
