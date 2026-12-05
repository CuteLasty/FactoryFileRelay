namespace FactoryFileRelay;

internal enum SourceCleanupStatus { AwaitingPublication, Eligible, SourceNotVerified, SourceChangedOrMissing, SourceUnavailable }

internal sealed record SourceCleanupAssessment(string RelativePath, SourceCleanupStatus Status);

internal sealed class UploadSourceCleanupEligibility(WorkStore store)
{
    // An assessment is a snapshot. A later deletion step must revalidate the file at the point of use.
    public async Task<IReadOnlyList<SourceCleanupAssessment>> AssessAsync(ScanTask task, string batchId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var batch = store.FindUploadBatch(task.TaskId, batchId) ?? throw new InvalidOperationException("Upload batch is missing.");
        if (batch.BatchId != batchId || batch.SourceRoot != task.SourceRoot || batch.DriveFolder != task.DriveFolder)
            throw new InvalidOperationException("Cleanup scope differs from the saved batch.");

        var publication = store.Find(new WorkKey(WorkOperation.Publication, task.TaskId, batchId, ""));
        var batchRecord = store.Find(new WorkKey(WorkOperation.UploadBatch, task.TaskId, batchId, ""));
        if (publication?.Status != WorkStatus.Completed || batchRecord?.Status != WorkStatus.Completed)
            return batch.Members.Select(path => new SourceCleanupAssessment(path, SourceCleanupStatus.AwaitingPublication)).ToArray();

        var assessments = new List<SourceCleanupAssessment>();
        foreach (var path in batch.Members)
        {
            token.ThrowIfCancellationRequested();
            var upload = store.Find(new WorkKey(WorkOperation.UploadTransfer, task.TaskId, batchId, path));
            if (upload?.Status != WorkStatus.Completed)
            {
                assessments.Add(new(path, SourceCleanupStatus.SourceNotVerified));
                continue;
            }

            var expected = UploadBatchTransfer.ReadSavedSource(upload.Intent);
            try
            {
                var current = await UploadBatchTransfer.ReadSourceAsync(batch.SourceRoot, path, token);
                assessments.Add(new(path, current == expected
                    ? SourceCleanupStatus.Eligible
                    : SourceCleanupStatus.SourceChangedOrMissing));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                assessments.Add(new(path, SourceCleanupStatus.SourceUnavailable));
            }
        }
        return assessments;
    }
}
