using System.Text.Json;

namespace FactoryFileRelay;

internal sealed record CompletionCleanupMarker(string ObjectId, string Sha256);

internal sealed record CompletionCleanupIntent(string Scope, string LocalRoot, string BatchId, string DirectoryId,
    CompletionCleanupMarker Marker, string? BaseFolderId = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public RelayCleanupTarget Target => new(Scope, BatchId, DirectoryId,
        BaseFolderId is null ? BatchCompletion.Name : BatchId + ".txt", Marker.ObjectId, true,
        BaseFolderId is null ? null : Marker);
}

internal interface ICompletionCleanupRelay : IDownloadStagingRelay, IBatchCompletionReader
{
    Task DeleteCompletionAsync(CompletionCleanupIntent intent, CancellationToken token);
}

internal interface IBaseFolderCleanupRelay
{
    Task<bool> VerifyBatchParentAsync(CompletionCleanupIntent intent, CancellationToken token);
}

internal sealed class DownloadCompletionCleanup(WorkStore store, ICompletionCleanupRelay relay, string? baseFolderId = null)
{
    public async Task<(int Completed, int NeedsReview)> RunAsync(string taskId, CancellationToken token)
    {
        var journal = new ReceiveManifestJournal(store, relay, taskId);
        var completed = 0;
        var needsReview = 0;
        foreach (var record in store.PendingCompletionCleanups(taskId))
        {
            token.ThrowIfCancellationRequested();
            var intent = JsonSerializer.Deserialize<CompletionCleanupIntent>(record.Intent)
                ?? throw new InvalidDataException("Saved completion cleanup is invalid.");
            if (intent.Scope != relay.Scope || intent.LocalRoot != relay.LocalRoot || intent.BaseFolderId != baseFolderId)
                continue;
            if (intent.BatchId != record.Key.BatchId || !journal.HasIdentity(intent))
                throw new InvalidDataException("Saved completion cleanup differs from the received manifest.");
            await ReconcileAsync(record.Key, intent);
        }

        var planner = new DownloadBatchPlanner(relay, journal);
        var batches = baseFolderId is null ? await planner.DiscoverAsync(token) : await planner.DiscoverBaseFolderAsync(token);
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            var marker = baseFolderId is null ? batch.MarkerReadyForCleanup : batch.Files.Count == 0 ? batch.BaseFolderMarker : null;
            if (marker is null)
                continue;
            var key = new WorkKey(WorkOperation.CompletionCleanup, taskId, batch.BatchId, "");
            if (store.Find(key) is not null)
                continue;

            var intent = new CompletionCleanupIntent(relay.Scope, relay.LocalRoot, batch.BatchId, batch.DirectoryId, marker, baseFolderId);
            if (!store.TryBegin(key, JsonSerializer.Serialize(intent)))
                throw new InvalidOperationException("Completion cleanup intent already exists.");
            try
            {
                await relay.DeleteCompletionAsync(intent, token);
            }
            catch (CleanupWriteRejectedException)
            {
                if (!store.TryDiscardUnsentCleanup(key))
                    throw new InvalidOperationException("Rejected completion cleanup intent could not be removed.");
                needsReview++;
                continue;
            }
            catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
            {
                needsReview++;
                continue;
            }
            await ReconcileAsync(key, intent);
        }
        return (completed, needsReview);

        async Task ReconcileAsync(WorkKey key, CompletionCleanupIntent intent)
        {
            try
            {
                var target = intent.Target;
                var roots = await relay.ListPublicationAsync("", false, token);
                if (!MatchesRoots(roots, intent))
                {
                    needsReview++;
                    return;
                }
                var entries = await relay.ListPublicationAsync(intent.BatchId, true, token);
                if (entries.Any(item => !item.IsDir || item.ID == target.ObjectId ||
                        BatchCompletion.IsReservedPath(item.Path)) ||
                    !MatchesRoots(await relay.ListPublicationAsync("", false, token), intent) ||
                    (intent.BaseFolderId is not null && (relay is not IBaseFolderCleanupRelay baseRelay ||
                        !await baseRelay.VerifyBatchParentAsync(intent, token))))
                {
                    needsReview++;
                    return;
                }
                if (!store.TrySaveResult(key, WorkStatus.Completed))
                    throw new InvalidOperationException("Completion cleanup status changed during verification.");
                completed++;
            }
            catch (RcException)
            {
                needsReview++;
            }
        }
    }

    private static bool MatchesRoots(IReadOnlyList<RcItem> roots, CompletionCleanupIntent intent) =>
        DownloadRelayCleanup.IsSameBatch(roots, intent.Target, intent.BatchId) &&
        (intent.BaseFolderId is null || !roots.Any(item => item.ID == intent.Marker.ObjectId ||
            item.Path.Equals(intent.Target.RelativePath, StringComparison.OrdinalIgnoreCase)));
}
