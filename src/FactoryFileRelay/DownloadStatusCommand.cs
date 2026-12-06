using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadStatusCommand
{
    private enum LandingPhase { StagingPending, RenamePending, ReplacementPending, ScopeChanged, NeedsReview }

    private sealed record MemberStatus(string BatchId, string Phase, bool CanRequestRetry, string? RelativePath);

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not (["download-status", _, _] or ["download-status", _, _, "--show-paths"]) ||
            !TaskIdentity.IsValid(args[2]))
        {
            error.WriteLine("Usage: FactoryFileRelay download-status <receive.yaml> <task-id> [--show-paths]");
            return 2;
        }

        try
        {
            var config = ReceiveConfiguration.Load(args[1]);
            var task = config.Tasks.Find(item => item.TaskId.Equals(args[2], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("Receive task is not configured.");
            DownloadStaging.VerifyLocalRoot(config.StateDirectory);
            using var state = StateSession.TryOpen(config.StateDirectory, readOnly: true);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            var members = state.Store.PendingDownloadLandings(task.TaskId)
                .Select(record => Inspect(state.Store, task, record, args.Length == 4)).ToArray();
            output.WriteLine(JsonSerializer.Serialize(new { taskId = task.TaskId, members },
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                }));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or SqliteException or JsonException)
        {
            error.WriteLine($"Download status unavailable ({ex.GetType().Name}).");
            return 2;
        }
    }

    private static MemberStatus Inspect(WorkStore store, ReceiveTask task, WorkRecord record, bool showPaths)
    {
        var key = record.Key;
        string? path = null;
        var phase = InspectPhase();
        return new(key.BatchId, phase.ToString(), phase == LandingPhase.StagingPending, path);

        LandingPhase InspectPhase()
        {
            LandingIntent? intent;
            try
            {
                intent = JsonSerializer.Deserialize<LandingIntent>(record.Intent);
                if (intent is null || string.IsNullOrWhiteSpace(intent.Scope) || string.IsNullOrWhiteSpace(intent.LocalRoot))
                    return LandingPhase.NeedsReview;
                if (intent.Scope != task.DriveFolder || intent.LocalRoot != task.DestinationRoot)
                    return LandingPhase.ScopeChanged;
                if (!BatchCompletion.IsBatchId(key.BatchId) || intent.RequestedPath != key.RelativePath ||
                    string.IsNullOrWhiteSpace(intent.DirectoryId) || string.IsNullOrWhiteSpace(intent.ObjectId) ||
                    intent.Fingerprint is not { Size: >= 0 } || !TransferIntegrity.IsSha256(intent.Fingerprint.Sha256))
                    return LandingPhase.NeedsReview;

                DownloadBatchPlanner.ValidateDestinationPath(key.RelativePath);
                DownloadStaging.ValidateTemporaryLocation(intent);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
            {
                return LandingPhase.NeedsReview;
            }

            if (showPaths)
                path = key.RelativePath;
            var rename = store.Find(key with { Operation = WorkOperation.LandingRename });
            var replacement = store.Find(key with { Operation = WorkOperation.LandingReplace });
            if (record.Status == WorkStatus.NeedsReview || rename is not null && replacement is not null ||
                store.Find(key with { Operation = WorkOperation.Cleanup }) is not null ||
                DownloadStaging.SiblingPath(intent.RequestedPath, intent.TemporaryName) != intent.TemporaryLocation)
                return LandingPhase.NeedsReview;

            if (rename is not null)
                return rename.Status == WorkStatus.Pending ? LandingPhase.RenamePending : LandingPhase.NeedsReview;
            if (replacement is not null)
                return replacement.Status == WorkStatus.Pending ? LandingPhase.ReplacementPending : LandingPhase.NeedsReview;
            return LandingPhase.StagingPending;
        }
    }
}
