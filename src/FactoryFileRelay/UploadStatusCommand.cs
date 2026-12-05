using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal enum UploadPendingPhase { ScopeChanged, Planned, TransferUnconfirmed, ReadyForPublication,
    PublicationUnconfirmed, PublicationNeedsReview, BatchCompletionPending }

internal sealed record UploadPendingStatus(string BatchId, string Phase, int Members, int Verified, int Unconfirmed,
    int NotStarted);

internal static class UploadStatusCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not ["upload-status", var yaml, var directory, var taskId] || !TaskIdentity.IsValid(taskId))
        {
            error.WriteLine("Usage: FactoryFileRelay upload-status <scan.yaml> <state-directory> <task-id>");
            return 2;
        }

        try
        {
            var task = ScanConfiguration.Load(yaml).Tasks.Find(candidate =>
                candidate.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
            if (task is null)
            {
                error.WriteLine("Upload task is not configured.");
                return 2;
            }

            DownloadStaging.VerifyLocalRoot(Path.GetFullPath(directory));
            using var state = StateSession.TryOpen(directory, readOnly: true);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            var batches = state.Store.PendingUploadBatches(task.TaskId)
                .Select(batch => Inspect(state.Store, task, batch)).ToArray();
            output.WriteLine(JsonSerializer.Serialize(new { taskId = task.TaskId, batches },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SqliteException or JsonException)
        {
            error.WriteLine($"Upload status unavailable ({ex.GetType().Name}).");
            return 2;
        }
    }

    private static UploadPendingStatus Inspect(WorkStore store, ScanTask task, UploadBatchPlan batch)
    {
        var statuses = batch.Members.Select(path =>
            store.Find(new WorkKey(WorkOperation.UploadTransfer, task.TaskId, batch.BatchId, path))?.Status).ToArray();
        var verified = statuses.Count(status => status == WorkStatus.Completed);
        var notStarted = statuses.Count(status => status is null);
        var unconfirmed = statuses.Length - verified - notStarted;
        var publication = store.Find(new WorkKey(WorkOperation.Publication, task.TaskId, batch.BatchId, ""))?.Status;
        var phase = batch.SourceRoot != task.SourceRoot || batch.DriveFolder != task.DriveFolder
            ? UploadPendingPhase.ScopeChanged
            : publication switch
            {
                WorkStatus.Completed => UploadPendingPhase.BatchCompletionPending,
                WorkStatus.NeedsReview => UploadPendingPhase.PublicationNeedsReview,
                not null => UploadPendingPhase.PublicationUnconfirmed,
                null when verified == statuses.Length => UploadPendingPhase.ReadyForPublication,
                null when verified == 0 && unconfirmed == 0 => UploadPendingPhase.Planned,
                _ => UploadPendingPhase.TransferUnconfirmed,
            };
        return new(batch.BatchId, phase.ToString(), statuses.Length, verified, unconfirmed, notStarted);
    }
}
