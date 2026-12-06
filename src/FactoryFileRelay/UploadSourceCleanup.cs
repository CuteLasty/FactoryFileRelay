using System.Security.Cryptography;
using System.Text;

namespace FactoryFileRelay;

internal enum SourceDeletionStatus { Completed, NeedsReview, Unavailable }

internal sealed record SourceDeletion(string BatchId, string RelativePath, SourceDeletionStatus Status);

internal sealed class UploadSourceCleanup(WorkStore store)
{
    internal const string HoldingDirectory = ".factoryfilerelay-cleanup";

    public async Task<IReadOnlyList<SourceDeletion>> RunAsync(ScanTask task, CancellationToken token)
    {
        var results = new List<SourceDeletion>();
        if (!task.DeleteSourceAfterPublish)
            return results;

        foreach (var batch in store.UploadBatchesAwaitingSourceCleanup(task.TaskId))
        {
            if (batch.SourceRoot != task.SourceRoot || batch.DriveFolder != task.DriveFolder)
                continue;

            foreach (var relative in batch.Members)
            {
                token.ThrowIfCancellationRequested();
                var key = new WorkKey(WorkOperation.SourceCleanup, task.TaskId, batch.BatchId, relative);
                var saved = store.Find(key);
                if (saved?.Status == WorkStatus.Completed)
                    continue;

                var upload = store.Find(key with { Operation = WorkOperation.UploadTransfer });
                var status = SourceDeletionStatus.NeedsReview;
                if (saved?.Status != WorkStatus.NeedsReview && upload?.Status == WorkStatus.Completed &&
                    (saved is null || saved.Intent == upload.Intent))
                {
                    try
                    {
                        status = await DeleteAsync(batch, key, upload.Intent, saved is not null, token);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        status = SourceDeletionStatus.Unavailable;
                    }
                }
                results.Add(new(batch.BatchId, relative, status));
            }
        }
        return results;
    }

    private async Task<SourceDeletionStatus> DeleteAsync(UploadBatchPlan batch, WorkKey key,
        string intent, bool pending, CancellationToken token)
    {
        var relative = key.RelativePath;
        RcloneRc.ValidatePath(relative);
        if (relative.Split('/').Contains(HoldingDirectory, StringComparer.OrdinalIgnoreCase))
            return SourceDeletionStatus.NeedsReview;

        var source = Path.Combine(batch.SourceRoot, relative);
        var parent = Path.GetDirectoryName(source)!;
        var staged = GetHoldingPath(source, key);
        var holding = Path.GetDirectoryName(staged)!;
        var expected = UploadBatchTransfer.ReadSavedSource(intent);

        DownloadStaging.VerifyLocalRoot(parent);
        if (GetAttributes(holding) is not null)
            DownloadStaging.VerifyLocalRoot(holding);

        if (GetAttributes(staged) is null)
        {
            if (pending && GetAttributes(source) is null)
                return Save(WorkStatus.Completed, SourceDeletionStatus.Completed);
            if (await UploadBatchTransfer.ReadSourceAsync(batch.SourceRoot, relative, token) != expected)
                return pending ? Save(WorkStatus.NeedsReview, SourceDeletionStatus.NeedsReview) : SourceDeletionStatus.NeedsReview;

            Directory.CreateDirectory(holding);
            DownloadStaging.VerifyLocalRoot(holding);
            token.ThrowIfCancellationRequested();
            if (!pending && !store.TryBegin(key, intent))
                throw new InvalidOperationException("Source cleanup intent already exists.");
            File.Move(source, staged);
        }
        else if (!pending)
        {
            return SourceDeletionStatus.NeedsReview;
        }

        if (await UploadBatchTransfer.ReadSourceAsync(holding, Path.GetFileName(staged), token) != expected)
        {
            // Preserve a replacement at the original name and keep the staged file for review.
            if (GetAttributes(source) is null)
                File.Move(staged, source);
            return Save(WorkStatus.NeedsReview, SourceDeletionStatus.NeedsReview);
        }

        token.ThrowIfCancellationRequested();
        File.Delete(staged);
        return Save(WorkStatus.Completed, SourceDeletionStatus.Completed);

        SourceDeletionStatus Save(WorkStatus state, SourceDeletionStatus result)
        {
            if (!store.TrySaveResult(key, state))
                throw new InvalidOperationException("Source cleanup status changed.");
            return result;
        }
    }

    internal static string GetHoldingPath(string source, WorkKey key)
    {
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{key.TaskId.ToUpperInvariant()}/{key.BatchId}/{key.RelativePath}")));
        return Path.Combine(Path.GetDirectoryName(source)!, HoldingDirectory, name);
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
