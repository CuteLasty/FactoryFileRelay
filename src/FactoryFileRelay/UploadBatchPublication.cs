namespace FactoryFileRelay;

internal interface IUploadPublicationRelay : IUploadTransferRelay
{
    // Implementations must rename the whole directory, without a per-file move fallback.
    Task RenameBatchAsync(string batchId, string directoryId, CancellationToken token);
}

internal enum BatchPublicationStatus { Published, BlockedByTransfer, NeedsReview }

internal sealed record BatchPublicationResult(BatchPublicationStatus Status, UploadTransferResult? Transfer = null,
    decimal PublishedBytes = 0);

internal sealed class UploadBatchPublication(WorkStore store, IUploadTransferRelay relay, bool baseFolderMarker = false)
{
    public async Task<BatchPublicationResult> PublishAsync(ScanTask task, string batchId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batchKey = new WorkKey(WorkOperation.UploadBatch, task.TaskId, batchId, "");
        var batch = store.FindUploadBatch(task.TaskId, batchId) ?? throw new InvalidOperationException("Upload batch is missing.");
        if (batch.BatchId != batchId || task.SourceRoot != batch.SourceRoot ||
            task.DriveFolder != batch.DriveFolder || relay.Scope != batch.DriveFolder)
            throw new InvalidOperationException("Publication scope differs from the saved batch.");

        var reconciler = new PublicationReconciler(relay);
        var journal = new PublicationJournal(store, reconciler, relay.Scope);
        if (!journal.Exists(task.TaskId, batchId))
        {
            var transfer = await new UploadBatchTransfer(store, relay).VerifyAsync(task, batchId, token);
            if (transfer.Status != UploadTransferStatus.Verified)
                return new BatchPublicationResult(BatchPublicationStatus.BlockedByTransfer, transfer);
            var directoryId = await reconciler.VerifyOriginalAsync(batchId, transfer.Members, token, baseFolderMarker);
            if (directoryId is null)
                return new BatchPublicationResult(BatchPublicationStatus.NeedsReview);

            var marker = relay as IBatchCompletionWriter;
            var baseMarker = baseFolderMarker ? relay as IBaseFolderCompletionWriter
                ?? throw new InvalidOperationException("The relay does not support Base Folder publication.") : null;
            var contents = marker is null && baseMarker is null ? null : BatchCompletion.Encode(batchId, directoryId, transfer.Members);
            if (marker is null && baseMarker is null && relay is not IUploadPublicationRelay)
                throw new InvalidOperationException("The relay does not support batch publication.");
            token.ThrowIfCancellationRequested();
            if (journal.TryPrepare(task.TaskId, batchId, directoryId, transfer.Members,
                completionMarker: baseMarker is null && marker is not null, baseFolderMarker: baseMarker is not null))
            {
                try
                {
                    if (baseMarker is not null)
                        await baseMarker.WriteBaseCompletionAsync(batchId, contents!, token);
                    else if (marker is not null)
                        await marker.WriteCompletionAsync(batchId, contents!, token);
                    else
                        await ((IUploadPublicationRelay)relay).RenameBatchAsync(batchId, directoryId, token);
                }
                catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
                {
                    return new BatchPublicationResult(BatchPublicationStatus.NeedsReview);
                }
            }
        }

        var observed = await journal.RecoverAsync(task.TaskId, batchId, token, requireBaseFolder: baseFolderMarker);
        if (observed != PublicationObservation.Published)
            return new BatchPublicationResult(BatchPublicationStatus.NeedsReview);

        // The journal is authoritative. If interrupted between updates, recovery repairs this status.
        if (store.Find(batchKey)?.Status != WorkStatus.Completed &&
            !store.TrySaveResult(batchKey, WorkStatus.Completed))
            throw new InvalidOperationException("Upload batch status changed during publication.");
        return new BatchPublicationResult(BatchPublicationStatus.Published, PublishedBytes: journal.PublishedBytes(task.TaskId, batchId));
    }
}
