namespace FactoryFileRelay;

internal enum DownloadCycleFailure { Remote, InvalidData, LocalIo, Unsupported, RetryWaiting, RetryExhausted }

internal sealed record DownloadCycleFile(string BatchId, string RelativePath, DownloadLandingResult? Landing,
    DownloadCycleFailure? Failure = null, RcFailure? RemoteFailure = null, bool PreviouslyFinalized = false,
    long DeliveredBytes = 0);

internal sealed record DownloadCycleResult(IReadOnlyList<DownloadCycleFile> Files,
    IReadOnlyList<RelayCleanupTarget> AwaitingCleanup, DownloadCycleFailure? DiscoveryFailure = null,
    RcFailure? DiscoveryRemoteFailure = null);

internal sealed class DownloadCycle(WorkStore store, IDownloadStagingRelay relay,
    DiscoveryRetryPolicy? discoveryRetry = null, TimeProvider? clock = null)
{
    public async Task<DownloadCycleResult> RunAsync(string taskId, DownloadCollisionPolicy collision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TaskIdentity.IsValid(taskId) || !Enum.IsDefined(collision) || string.IsNullOrWhiteSpace(relay.Scope))
            throw new ArgumentException("Invalid receive task, scope or collision policy.");

        IReadOnlyList<DownloadBatchPlan> batches;
        var budget = discoveryRetry is null ? null : new DiscoveryRetryBudget(store, discoveryRetry,
            clock ?? TimeProvider.System, taskId, relay.Scope);
        if (budget?.TryReserve() is { } decision && decision != DiscoveryRetryDecision.Attempt)
            return new([], PendingCleanup(taskId), decision == DiscoveryRetryDecision.Waiting
                ? DownloadCycleFailure.RetryWaiting : DownloadCycleFailure.RetryExhausted);
        try
        {
            batches = await new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, taskId)).DiscoverAsync(token);
        }
        catch (RcException ex)
        {
            return new([], PendingCleanup(taskId), DownloadCycleFailure.Remote, ex.Failure);
        }
        catch (InvalidDataException)
        {
            return new([], PendingCleanup(taskId), DownloadCycleFailure.InvalidData);
        }
        budget?.Reset();

        var files = new List<DownloadCycleFile>();
        var landing = new DownloadLanding(store, relay);
        foreach (var batch in batches)
        foreach (var file in batch.Files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var previous = store.Find(new WorkKey(WorkOperation.Landing, taskId, batch.BatchId, file.RelativePath));
                var result = await landing.LandAsync(taskId, batch, file, token, collision);
                var previouslyFinalized = (previous?.Status, result.Status) is
                    (WorkStatus.Completed, DownloadLandingStatus.Delivered) or
                    (WorkStatus.Skipped, DownloadLandingStatus.Skipped);
                files.Add(new(batch.BatchId, file.RelativePath, result, PreviouslyFinalized: previouslyFinalized,
                    DeliveredBytes: !previouslyFinalized && result.Status == DownloadLandingStatus.Delivered
                        ? file.Fingerprint?.Size ?? 0 : 0));
            }
            catch (RcException ex)
            {
                files.Add(new(batch.BatchId, file.RelativePath, null, DownloadCycleFailure.Remote, ex.Failure));
            }
            catch (InvalidDataException)
            {
                files.Add(new(batch.BatchId, file.RelativePath, null, DownloadCycleFailure.InvalidData));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                files.Add(new(batch.BatchId, file.RelativePath, null,
                    ex is PlatformNotSupportedException ? DownloadCycleFailure.Unsupported : DownloadCycleFailure.LocalIo));
            }
        }

        return new(files, PendingCleanup(taskId));
    }

    private RelayCleanupTarget[] PendingCleanup(string taskId) => store.LandingsAwaitingCleanup(taskId)
        .Select(DownloadRelayCleanup.ReadTarget).Where(target => target.Scope == relay.Scope).ToArray();
}
