namespace FactoryFileRelay;

internal sealed record DownloadCleanupResult(int Completed, int NeedsReview, int Legacy,
    int FinalizedBatches, int FinalizationNeedsReview, RcFailure? FinalizationFailure = null)
{
    public bool Incomplete => NeedsReview != 0 || FinalizationNeedsReview != 0 || FinalizationFailure is not null;
}

internal sealed class DownloadCleanupCycle(WorkStore store, ICompletionCleanupRelay relay, string? baseFolderId = null)
{
    public async Task<DownloadCleanupResult> RunAsync(string taskId, bool finalize, CancellationToken token)
    {
        var cleanup = new DownloadRelayCleanup(store, relay);
        var completed = 0;
        var needsReview = 0;
        var legacy = 0;
        foreach (var landing in store.LandingsAwaitingCleanup(taskId))
        {
            token.ThrowIfCancellationRequested();
            var target = DownloadRelayCleanup.ReadTarget(landing);
            if (target.Scope != relay.Scope || (target.BaseFolderMarker is not null) != (baseFolderId is not null))
                continue;
            if (!target.CompletionMarker)
            {
                legacy++;
                continue;
            }
            try
            {
                if (await cleanup.CleanAsync(taskId, target.BatchId, target.RelativePath, token) == RelayCleanupStatus.Completed)
                    completed++;
                else
                    needsReview++;
            }
            catch (RcException)
            {
                needsReview++;
            }
        }

        if (!finalize)
            return new(completed, needsReview, legacy, 0, 0);

        try
        {
            var finalized = await new DownloadCompletionCleanup(store, relay, baseFolderId).RunAsync(taskId, token);
            return new(completed, needsReview, legacy, finalized.Completed, finalized.NeedsReview);
        }
        catch (RcException ex)
        {
            return new(completed, needsReview, legacy, 0, 0, ex.Failure);
        }
    }
}
