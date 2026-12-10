namespace FactoryFileRelay;

internal enum DownloadCycleFailure { Remote, InvalidData, LocalIo, Unsupported, RetryWaiting, RetryExhausted }

internal sealed record DownloadCycleFile(string BatchId, string RelativePath, DownloadLandingResult? Landing,
    DownloadCycleFailure? Failure = null, RcFailure? RemoteFailure = null, bool PreviouslyFinalized = false,
    long DeliveredBytes = 0);

internal sealed record DownloadCycleResult(IReadOnlyList<DownloadCycleFile> Files,
    IReadOnlyList<RelayCleanupTarget> AwaitingCleanup, DownloadCycleFailure? DiscoveryFailure = null,
    RcFailure? DiscoveryRemoteFailure = null)
{
    public int ReconciledCleanup { get; init; }
    public int BatchesReadyForCleanup { get; init; }
    public DownloadCleanupResult? Cleanup { get; init; }
}

internal sealed class DownloadCycle(WorkStore store, IDownloadStagingRelay relay,
    DiscoveryRetryPolicy? discoveryRetry = null, TimeProvider? clock = null, bool baseFolderManifest = false)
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
        var reconciled = 0;
        try
        {
            var cleanup = new DownloadRelayCleanup(store, relay);
            foreach (var finalized in store.LandingsAwaitingCleanup(taskId, onlyStarted: true))
            {
                var target = DownloadRelayCleanup.ReadTarget(finalized);
                if (target.Scope == relay.Scope && (target.BaseFolderMarker is not null) == baseFolderManifest &&
                    await cleanup.ReconcileAsync(taskId, finalized.Key.BatchId, finalized.Key.RelativePath, token)
                        == RelayCleanupStatus.Completed)
                    reconciled++;
            }
            var planner = new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, taskId));
            batches = baseFolderManifest ? await planner.DiscoverBaseFolderAsync(token) : await planner.DiscoverAsync(token);
        }
        catch (RcException ex)
        {
            return new([], PendingCleanup(taskId), DownloadCycleFailure.Remote, ex.Failure) { ReconciledCleanup = reconciled };
        }
        catch (InvalidDataException)
        {
            return new([], PendingCleanup(taskId), DownloadCycleFailure.InvalidData) { ReconciledCleanup = reconciled };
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

        return new(files, PendingCleanup(taskId))
        {
            ReconciledCleanup = reconciled,
            BatchesReadyForCleanup = batches.Count(batch => batch.MarkerReadyForCleanup is not null ||
                batch.BaseFolderMarker is not null && batch.Files.Count == 0),
        };
    }

    private RelayCleanupTarget[] PendingCleanup(string taskId) => PendingCleanup(store, taskId, relay.Scope, baseFolderManifest);

    internal static RelayCleanupTarget[] PendingCleanup(WorkStore store, string taskId, string scope, bool baseFolderManifest = false) =>
        store.LandingsAwaitingCleanup(taskId).Select(DownloadRelayCleanup.ReadTarget)
            .Where(target => target.Scope == scope && (target.BaseFolderMarker is not null) == baseFolderManifest).ToArray();
}
