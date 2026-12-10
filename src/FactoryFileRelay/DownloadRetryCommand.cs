using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadRetryCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not ["download-retry", var path, var taskId, var batchId, var member] ||
            !TaskIdentity.IsValid(taskId) || !BatchCompletion.IsBatchId(batchId))
        {
            error.WriteLine("Usage: FactoryFileRelay download-retry <receive.yaml> <task-id> <batch-id> <relative-path>");
            return 2;
        }

        try
        {
            DownloadBatchPlanner.ValidateDestinationPath(member);
            var config = ReceiveConfiguration.Load(path);
            var task = config.Tasks.Find(item => item.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("Receive task is not configured.");
            using var state = StateSession.TryOpen(config.StateDirectory, createIfMissing: false);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            using var relay = new RcloneDownloadRelay(new Uri(config.RcEndpoint),
                Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "", Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "",
                task.DriveFolder, task.DestinationRoot);
            var result = RetryAsync(state.Store, relay, task, batchId, member, CancellationToken.None).GetAwaiter().GetResult();
            output.WriteLine(JsonSerializer.Serialize(new
            {
                taskId = task.TaskId, batchId, status = result.Status.ToString(), stagingStatus = result.StagingStatus?.ToString(),
            }));
            return result.Status == DownloadLandingStatus.Delivered ? 0 : 4;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or UriFormatException or InvalidOperationException or NotSupportedException or SqliteException or JsonException)
        {
            error.WriteLine($"Download retry stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    internal static async Task<DownloadLandingResult> RetryAsync(WorkStore store, IDownloadStagingRelay relay, ReceiveTask task,
        string batchId, string member, CancellationToken token)
    {
        var key = new WorkKey(WorkOperation.Landing, task.TaskId, batchId, member);
        if (store.Find(key)?.Status != WorkStatus.Pending)
            return new(DownloadLandingStatus.NeedsReview);

        var planner = new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, task.TaskId));
        var batches = relay is IBaseFolderCompletionReader
            ? await planner.DiscoverBaseFolderAsync(token) : await planner.DiscoverAsync(token);
        var batch = batches.SingleOrDefault(item => item.BatchId == batchId);
        var candidate = batch?.Files.SingleOrDefault(item => item.RelativePath == member);
        return candidate is null
            ? new(DownloadLandingStatus.StagingBlocked, StagingStatus: DownloadStagingStatus.RemoteChanged)
            : await new DownloadLanding(store, relay).LandAsync(task.TaskId, batch!, candidate, token,
                task.CollisionPolicy, retryUnverified: true);
    }
}
