namespace FactoryFileRelay;

internal enum UploadPlanningStatus { NoCandidates, Created, Deferred, Failed }
internal enum UploadCycleFailure { Remote, InvalidData, LocalIo }

internal sealed record UploadCycleBatch(string BatchId, int Members, bool Resumed, BatchPublicationResult? Publication,
    UploadCycleFailure? Failure = null, RcFailure? RemoteFailure = null);

internal sealed record UploadCycleResult(IReadOnlyList<UploadCycleBatch> Batches, UploadPlanningStatus Planning,
    UploadCycleFailure? PlanningFailure = null)
{
    public IReadOnlyList<SourceDeletion> SourceCleanup { get; init; } = [];
    public int PublishedFiles => Batches.Where(batch => batch.Publication?.Status == BatchPublicationStatus.Published)
        .Sum(batch => batch.Members);
    public decimal PublishedBytes => Batches.Sum(batch => batch.Publication?.PublishedBytes ?? 0);
}

internal sealed class UploadCycle(WorkStore store, IUploadTransferRelay relay, TimeProvider clock)
{
    public async Task<UploadCycleResult> RunAsync(ScanTask task, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!TaskIdentity.IsValid(task.TaskId) || string.IsNullOrWhiteSpace(relay.Scope) || task.DriveFolder != relay.Scope ||
            task.SourceRoot != relay.SourceRoot)
            throw new ArgumentException("Invalid upload task or relay scope.");

        var pending = store.PendingUploadBatches(task.TaskId);
        if (pending.Any(batch => batch.SourceRoot != task.SourceRoot || batch.DriveFolder != task.DriveFolder))
            throw new InvalidOperationException("Pending upload batch differs from the configured task scope.");

        var results = new List<UploadCycleBatch>();
        var publication = new UploadBatchPublication(store, relay, relay is IBaseFolderCompletionWriter);
        foreach (var batch in pending)
        {
            var result = await PublishAsync(batch, resumed: true);
            results.Add(result);
            if (result.Publication?.Status != BatchPublicationStatus.Published)
                return await FinishAsync(UploadPlanningStatus.Deferred);
        }

        token.ThrowIfCancellationRequested();
        UploadBatchPlan? next;
        try
        {
            next = new UploadBatchPlanner(store, clock).Plan(task);
        }
        catch (InvalidDataException)
        {
            return await FinishAsync(UploadPlanningStatus.Failed, UploadCycleFailure.InvalidData);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await FinishAsync(UploadPlanningStatus.Failed, UploadCycleFailure.LocalIo);
        }

        if (next is null)
            return await FinishAsync(UploadPlanningStatus.NoCandidates);
        results.Add(await PublishAsync(next, resumed: false));
        return await FinishAsync(UploadPlanningStatus.Created);

        async Task<UploadCycleResult> FinishAsync(UploadPlanningStatus status, UploadCycleFailure? failure = null) =>
            new(results, status, failure)
            {
                SourceCleanup = await new UploadSourceCleanup(store).RunAsync(task, token),
            };

        async Task<UploadCycleBatch> PublishAsync(UploadBatchPlan batch, bool resumed)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new(batch.BatchId, batch.Members.Length, resumed,
                    await publication.PublishAsync(task, batch.BatchId, token));
            }
            catch (RcException ex)
            {
                return new(batch.BatchId, batch.Members.Length, resumed, null, UploadCycleFailure.Remote, ex.Failure);
            }
            catch (InvalidDataException)
            {
                return new(batch.BatchId, batch.Members.Length, resumed, null, UploadCycleFailure.InvalidData);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(batch.BatchId, batch.Members.Length, resumed, null, UploadCycleFailure.LocalIo);
            }
        }
    }
}
