using System.Text.Json;

namespace FactoryFileRelay;

internal interface IUploadTransferRelay : IRelayFiles
{
    string Scope { get; }
    string SourceRoot { get; }
}

internal enum UploadTransferStatus { Verified, SourceChanged, RemoteConflict, OutcomeUnknown, IntegrityFailed }

internal sealed record UploadTransferResult(UploadTransferStatus Status,
    IReadOnlyList<PublicationMember> Members, IntegrityResult? Integrity = null);

internal sealed class UploadBatchTransfer(WorkStore store, IUploadTransferRelay relay)
{
    public async Task<UploadTransferResult> VerifyAsync(ScanTask task, string batchId, CancellationToken token)
    {
        var batch = store.FindUploadBatch(task.TaskId, batchId) ?? throw new InvalidOperationException("Upload batch is missing.");
        if (batch.BatchId != batchId || !string.Equals(task.SourceRoot, batch.SourceRoot, StringComparison.Ordinal) ||
            !string.Equals(task.DriveFolder, batch.DriveFolder, StringComparison.Ordinal) ||
            relay.Scope != batch.DriveFolder || relay.SourceRoot != batch.SourceRoot)
            throw new InvalidOperationException("Upload batch no longer matches the task directories.");
        if (batch.Members.Any(BatchCompletion.IsReservedPath))
            throw new InvalidDataException("Saved upload batch uses the reserved root completion filename.");

        var roots = await relay.ListPublicationAsync("", false, token);
        var relevant = roots.Where(item => item.Path.Equals(batchId, StringComparison.OrdinalIgnoreCase) ||
            item.Path.Equals(batchId + "_done", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (relevant.Length > 1 || relevant.Any(item => !item.IsDir || item.Path != batchId))
            return Failed(UploadTransferStatus.RemoteConflict);
        var originalExists = relevant.Length == 1;
        if (originalExists && !batch.Members.Any(relative =>
            store.Find(new WorkKey(WorkOperation.UploadTransfer, task.TaskId, batchId, relative)) is not null))
            return Failed(UploadTransferStatus.RemoteConflict);
        var verified = new List<PublicationMember>();
        foreach (var relative in batch.Members)
        {
            token.ThrowIfCancellationRequested();
            var key = new WorkKey(WorkOperation.UploadTransfer, task.TaskId, batchId, relative);
            var previous = store.Find(key);
            var current = await ReadSourceAsync(batch.SourceRoot, relative, token);
            if (current is null)
                return Failed(UploadTransferStatus.SourceChanged);

            var remotePath = $"{batchId}/{relative}";
            var remote = originalExists ? await FindRemoteAsync(batchId, relative, token) : null;
            if (previous is null)
            {
                if (remote is not null)
                    return Failed(UploadTransferStatus.RemoteConflict);
                token.ThrowIfCancellationRequested();
                if (!store.TryBegin(key, JsonSerializer.Serialize(current)))
                    throw new InvalidOperationException("Upload attempt already exists.");
                try
                {
                    await relay.CopyAsync(relative, remotePath, upload: true, token);
                }
                catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
                {
                    return Failed(UploadTransferStatus.OutcomeUnknown);
                }
                originalExists = true;
                remote = await FindRemoteAsync(batchId, relative, token);
            }
            else
            {
                var expected = ReadSavedSource(previous.Intent);
                if (expected != current)
                    return Failed(UploadTransferStatus.SourceChanged);
            }

            if (remote is null)
                return Failed(UploadTransferStatus.OutcomeUnknown);
            if (remote.IsDir)
                return Failed(UploadTransferStatus.RemoteConflict);

            var integrity = TransferIntegrity.Compare(current.Fingerprint, remote.Size, remote.Hashes);
            if (integrity != IntegrityResult.Match)
                return new UploadTransferResult(UploadTransferStatus.IntegrityFailed, [], integrity);
            if (await ReadSourceAsync(batch.SourceRoot, relative, token) != current)
                return Failed(UploadTransferStatus.SourceChanged);

            if (previous?.Status != WorkStatus.Completed && !store.TrySaveResult(key, WorkStatus.Completed))
                throw new InvalidOperationException("Upload attempt status changed during verification.");
            verified.Add(new PublicationMember(relative, current.Fingerprint.Size, current.Fingerprint.Sha256));
        }
        return new UploadTransferResult(UploadTransferStatus.Verified, verified);
    }

    private async Task<RcItem?> FindRemoteAsync(string batch, string relative, CancellationToken token)
    {
        var items = await relay.ListPublicationAsync(batch, true, token);
        var matches = items.Where(item => item.Path.Equals(relative, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 1 || (matches is [var match] && match.Path != relative))
            throw new InvalidDataException("Remote member identity is ambiguous.");
        return matches.SingleOrDefault();
    }

    private static UploadTransferResult Failed(UploadTransferStatus status) => new(status, []);

    internal static SourceSnapshot ReadSavedSource(string intent) =>
        JsonSerializer.Deserialize<SourceSnapshot>(intent) ?? throw new InvalidDataException("Saved upload fingerprint is invalid.");

    internal static async Task<SourceSnapshot?> ReadSourceAsync(string root, string relative, CancellationToken token)
    {
        RcloneRc.ValidatePath(relative);
        var path = Path.Combine(root, relative);
        try
        {
            for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
            {
                if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return null;

            var modified = File.GetLastWriteTimeUtc(path);
            await using var stream = File.OpenRead(path);
            var fingerprint = await TransferIntegrity.ReadAsync(stream, token);
            return File.GetLastWriteTimeUtc(path) == modified ? new SourceSnapshot(fingerprint, modified) : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal sealed record SourceSnapshot(FileFingerprint Fingerprint, DateTime Modified);
}
