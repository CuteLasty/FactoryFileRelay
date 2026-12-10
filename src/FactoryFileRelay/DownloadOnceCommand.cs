using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadOnceCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 2)
            return RunConfiguration(args[1], output, error);

        if (args.Length is not (6 or 7) || !TaskIdentity.IsValid(args[3]) ||
            (args.Length == 7 && args[6] is not ("rename" or "skip" or "overwrite")))
        {
            error.WriteLine("Usage: FactoryFileRelay download-once <config.yaml> | download-once <loopback-url> <remote:folder> <task-id> <destination-dir> <state-dir> [rename|skip|overwrite]");
            return 2;
        }

        try
        {
            var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[4]));
            var stateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[5]));
            if (Contains(destination, stateDirectory) || Contains(stateDirectory, destination))
                throw new ArgumentException("Destination and state directories must be disjoint.");
            DownloadStaging.VerifyLocalRoot(stateDirectory);
            var policy = args.Length == 6 ? DownloadCollisionPolicy.Rename : Enum.Parse<DownloadCollisionPolicy>(args[6], true);
            return RunWithState(stateDirectory, output, error, store =>
            {
                using var relay = new RcloneDownloadRelay(new Uri(args[1]), Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
                    Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", args[2], destination);
                return new DownloadCycle(store, relay, baseFolderManifest: true)
                    .RunAsync(args[3], policy, CancellationToken.None).GetAwaiter().GetResult();
            });
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download cycle stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    public static int Watch(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (args is not (["download-watch", _] or ["download-watch", _, "--stop-on-eof"]))
        {
            error.WriteLine("Usage: FactoryFileRelay download-watch <config.yaml> [--stop-on-eof]");
            return 2;
        }
        return ForegroundWorker.Run(args.Length == 3, error, token => RunConfiguration(args[1], output, error, clock, token));
    }

    internal static int RunConfiguration(string path, TextWriter output, TextWriter error,
        TimeProvider? watchClock = null, CancellationToken token = default)
    {
        try
        {
            var config = ReceiveConfiguration.Load(path);
            var endpoint = new Uri(config.RcEndpoint, UriKind.Absolute);
            var user = Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "";
            var password = Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "";
            using var api = config.CleanupAfterReceive ? DriveConditionalTrash.CreateClient() : null;
            var trash = api is null ? null : new DriveConditionalTrash(api, DriveAccessTokenSource.FromEnvironment());
            return WithState(config.StateDirectory, error, state =>
            {
                var log = config.RollingLog is null ? null : new TransferRollingLog(config.StateDirectory, config.RollingLog);
                Task<int> Round(CancellationToken roundToken) => RunTasksAsync(config, output, async (task, taskToken) =>
                {
                    using var connection = config.MaxParallel > 1 ? state.OpenWorkerConnection() : null;
                    var store = connection is null ? state.Store : new WorkStore(connection);
                    using var relay = new RcloneDownloadRelay(endpoint, user, password, task.DriveFolder, task.DestinationRoot,
                        trash: trash);
                    var received = await new DownloadCycle(store, relay, config.DiscoveryRetry, watchClock, baseFolderManifest: true)
                        .RunAsync(task.TaskId, task.CollisionPolicy, taskToken);
                    if (trash is null || received.DiscoveryFailure is not null)
                        return received;
                    var cleaned = await new DownloadCleanupCycle(store, relay, task.BaseFolderId).RunAsync(task.TaskId, finalize: true, taskToken);
                    return received with { Cleanup = cleaned,
                        AwaitingCleanup = DownloadCycle.PendingCleanup(store, task.TaskId, relay.Scope, baseFolderManifest: true) };
                }, roundToken, log, watchClock);

                if (watchClock is null)
                    return Round(token).GetAwaiter().GetResult();

                WorkerSchedule.RunAsync(TimeSpan.FromSeconds(config.PollSeconds), watchClock, Round, token)
                    .GetAwaiter().GetResult();
                return 0;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download configuration or cycle stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    internal static int RunTasksWithState(ReceiveConfiguration config, TextWriter output, TextWriter error,
        Func<WorkStore, ReceiveTask, DownloadCycleResult> run) =>
        WithState(config.StateDirectory, error, state => RunTasksAsync(config, output,
            (task, _) =>
            {
                using var connection = config.MaxParallel > 1 ? state.OpenWorkerConnection() : null;
                return Task.FromResult(run(connection is null ? state.Store : new WorkStore(connection), task));
            }, CancellationToken.None).GetAwaiter().GetResult());

    internal static async Task<int> RunTasksAsync(ReceiveConfiguration config, TextWriter output,
        Func<ReceiveTask, CancellationToken, Task<DownloadCycleResult>> run, CancellationToken token,
        TransferRollingLog? log = null, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        if (config.MaxParallel > 1)
        {
            var results = await WorkerSchedule.RunParallelAsync(config.Tasks, config.MaxParallel, async (task, taskToken) =>
            {
                var started = clock.GetTimestamp();
                var result = await run(task, taskToken);
                return (task.TaskId, Result: result, At: clock.GetUtcNow(), Elapsed: clock.GetElapsedTime(started));
            }, token);
            var parallelExit = 0;
            foreach (var item in results)
                parallelExit = Math.Max(parallelExit, WriteSummary(item.Result, output, item.TaskId, log, item.At, item.Elapsed));
            return parallelExit;
        }
        var exit = 0;
        foreach (var task in config.Tasks)
        {
            token.ThrowIfCancellationRequested();
            var started = clock.GetTimestamp();
            var result = await run(task, token);
            exit = Math.Max(exit, WriteSummary(result, output, task.TaskId, log, clock.GetUtcNow(), clock.GetElapsedTime(started)));
        }
        return exit;
    }

    internal static int RunWithState(string stateDirectory, TextWriter output, TextWriter error,
        Func<WorkStore, DownloadCycleResult> run) =>
        WithState(stateDirectory, error, state => WriteSummary(run(state.Store), output));

    private static int WithState(string stateDirectory, TextWriter error, Func<StateSession, int> run)
    {
        // Keep acquisition and release of the process mutex on this thread.
        using var state = StateSession.TryOpen(stateDirectory);
        if (state is null)
        {
            error.WriteLine("Another FactoryFileRelay worker is running.");
            return 3;
        }

        return run(state);
    }

    private static int WriteSummary(DownloadCycleResult result, TextWriter output, string? taskId = null,
        TransferRollingLog? log = null, DateTimeOffset at = default, TimeSpan elapsed = default)
    {
        var previouslyFinalized = result.Files.Count(file => file.PreviouslyFinalized);
        var delivered = result.Files.Count(file => !file.PreviouslyFinalized && file.Landing?.Status == DownloadLandingStatus.Delivered);
        var skipped = result.Files.Count(file => !file.PreviouslyFinalized && file.Landing?.Status == DownloadLandingStatus.Skipped);
        var incomplete = result.Files.Count - delivered - skipped - previouslyFinalized;
        var reasons = result.Files.Where(file => file.Landing?.Status is not (DownloadLandingStatus.Delivered or DownloadLandingStatus.Skipped))
            .GroupBy(file => file.RemoteFailure?.ToString() ?? file.Failure?.ToString() ??
                file.Landing?.StagingStatus?.ToString() ?? file.Landing?.Status.ToString() ?? "Unknown")
            .ToDictionary(group => group.Key, group => group.Count());
        var summary = new Dictionary<string, object?>
        {
            ["delivered"] = delivered,
            ["deliveredBytes"] = result.Files.Sum(file => (decimal)file.DeliveredBytes),
            ["skipped"] = skipped,
            ["previouslyFinalized"] = previouslyFinalized,
            ["incomplete"] = incomplete,
            ["awaitingCleanup"] = result.AwaitingCleanup.Count,
            ["reconciledCleanup"] = result.ReconciledCleanup,
            ["batchesReadyForCleanup"] = result.BatchesReadyForCleanup,
            ["discoveryFailure"] = result.DiscoveryFailure?.ToString(),
            ["discoveryRemoteFailure"] = result.DiscoveryRemoteFailure?.ToString(),
            ["reasons"] = reasons,
        };
        if (taskId is not null)
            summary["taskId"] = taskId;
        if (result.Cleanup is { } cleanup)
        {
            summary["cleanedFiles"] = cleanup.Completed;
            summary["cleanupNeedsReview"] = cleanup.NeedsReview;
            summary["legacyCleanup"] = cleanup.Legacy;
            summary["finalizedBatches"] = cleanup.FinalizedBatches;
            summary["finalizationNeedsReview"] = cleanup.FinalizationNeedsReview;
            summary["finalizationFailure"] = cleanup.FinalizationFailure?.ToString();
        }
        output.WriteLine(JsonSerializer.Serialize(summary));
        output.Flush();
        log?.Append(summary, at, elapsed);
        return incomplete != 0 || result.DiscoveryFailure is not null || result.Cleanup?.Incomplete == true ? 4 : 0;
    }

    private static bool Contains(string parent, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(parent, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }
}
