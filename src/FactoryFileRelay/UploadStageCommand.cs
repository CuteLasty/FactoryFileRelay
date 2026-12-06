using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class UploadStageCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (args is not ["upload-stage-once", var endpoint, var yaml, var directory, var taskId] ||
            !TaskIdentity.IsValid(taskId))
        {
            error.WriteLine("Usage: FactoryFileRelay upload-stage-once <loopback-url> <scan.yaml> <state-directory> <task-id>");
            return 2;
        }

        try
        {
            var config = ScanConfiguration.Load(yaml);
            var task = config.Tasks.Find(item => item.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
            if (task is null)
                throw new InvalidDataException("Upload task is not configured.");

            var stateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (config.Tasks.Any(item => ScanConfiguration.Overlaps(item.SourceRoot, stateDirectory,
                    Path.DirectorySeparatorChar, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new InvalidDataException("Upload sources and state directory must be disjoint.");
            DownloadStaging.VerifyLocalRoot(stateDirectory);
            using var state = StateSession.TryOpen(stateDirectory);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            using var relay = new RcloneUploadRelay(new Uri(endpoint),
                Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
                Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", task.DriveFolder, task.SourceRoot);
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
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or UriFormatException or NotSupportedException or InvalidOperationException or SqliteException or JsonException)
        {
            error.WriteLine($"Upload staging stopped ({ex.GetType().Name}).");
            return 2;
        }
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
