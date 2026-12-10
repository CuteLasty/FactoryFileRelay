namespace FactoryFileRelay;

internal sealed class RcloneDownloadRelay : IDownloadStagingRelay, IDownloadCleanupRelay, IBatchCompletionReader,
    IBaseFolderCompletionReader, ICompletionCleanupRelay, IBaseFolderCleanupRelay, IDisposable
{
    private readonly RcloneRc rc;
    private readonly DriveConditionalTrash? trash;

    public RcloneDownloadRelay(Uri endpoint, string user, string password, string scope, string localRoot,
        HttpMessageHandler? handler = null, DriveConditionalTrash? trash = null)
    {
        if (!Path.IsPathFullyQualified(localRoot))
            throw new ArgumentException("Download root must be an absolute local directory.", nameof(localRoot));
        LocalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localRoot));
        DownloadStaging.VerifyLocalRoot(LocalRoot);
        Scope = scope;
        this.trash = trash;
        rc = new RcloneRc(endpoint, user, password, Scope, handler: handler);
    }

    public string Scope { get; }
    public string LocalRoot { get; }
    public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) => rc.ReadCompletionAsync(batch, token);
    public Task<byte[]> ReadBaseCompletionAsync(string batch, CancellationToken token) =>
        rc.ReadCompletionAsync(batch, token, atBaseFolder: true);

    public Task<RcCapabilities> ProbeAsync(CancellationToken token) => rc.ProbeAsync(token);
    public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken token) => rc.ListAsync(directory, token);
    public Task<RcItem?> StatAsync(string path, CancellationToken token) => rc.StatAsync(path, token);
    public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken token) =>
        rc.ListPublicationAsync(directory, recurse, token);

    public Task CopyAsync(string source, string destination, bool upload, CancellationToken token)
    {
        if (upload)
            throw new ArgumentException("This RC adapter only downloads.", nameof(upload));
        return rc.DownloadToLocalAsync(source, destination, LocalRoot, token);
    }

    public async Task DeleteFileAsync(RelayCleanupTarget target, CancellationToken token)
    {
        if (trash is null || target.Scope != Scope || !target.CompletionMarker ||
            !BatchCompletion.IsBatchId(target.BatchId) || BatchCompletion.IsReservedPath(target.RelativePath))
            throw new CleanupWriteRejectedException();
        DownloadBatchPlanner.ValidateDestinationPath(target.RelativePath);
        var segments = target.RelativePath.Split('/');
        string parentId;
        try
        {
            var entries = await ListPublicationAsync(target.BatchId, true, token);
            var matches = entries.Where(item => item.ID == target.ObjectId ||
                item.Path.Equals(target.RelativePath, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches is not [{ IsDir: false } file] || file.ID != target.ObjectId || file.Path != target.RelativePath)
                throw new CleanupWriteRejectedException();

            parentId = target.DirectoryId;
            var ancestors = new HashSet<string>(StringComparer.Ordinal) { parentId };
            for (var depth = 1; depth < segments.Length; depth++)
            {
                var path = string.Join('/', segments, 0, depth);
                var directories = entries.Where(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (directories is not [{ IsDir: true, ID: { Length: > 0 } id } directory] ||
                    directory.Path != path || !ancestors.Add(id) || entries.Count(item => item.ID == id) != 1)
                    throw new CleanupWriteRejectedException();
                parentId = id;
            }

            var roots = await ListPublicationAsync("", false, token);
            if (!DownloadRelayCleanup.IsSameBatch(roots, target, target.BatchId) ||
                (target.BaseFolderMarker is not null && DownloadRelayCleanup.FindBaseMarker(roots, target) is null))
                throw new CleanupWriteRejectedException();
        }
        catch (RcException)
        {
            throw new CleanupWriteRejectedException();
        }

        await TrashAsync(target.ObjectId, parentId, segments[^1], token);
    }

    public async Task DeleteCompletionAsync(CompletionCleanupIntent intent, CancellationToken token)
    {
        if (trash is null || intent.Scope != Scope || intent.LocalRoot != LocalRoot ||
            !BatchCompletion.IsBatchId(intent.BatchId) || !TransferIntegrity.IsSha256(intent.Marker.Sha256))
            throw new CleanupWriteRejectedException();

        var target = intent.Target;
        try
        {
            var entries = await ListPublicationAsync(intent.BatchId, true, token);
            if (intent.BaseFolderId is { } baseFolderId)
            {
                var roots = await ListPublicationAsync("", false, token);
                if (entries.Any(item => !item.IsDir || item.ID == target.ObjectId || BatchCompletion.IsReservedPath(item.Path)) ||
                    DownloadRelayCleanup.FindBaseMarker(roots, target) is null ||
                    !DownloadRelayCleanup.IsSameBatch(roots, target, target.BatchId) ||
                    !await VerifyBatchParentAsync(intent, token))
                    throw new CleanupWriteRejectedException();
                await TrashAsync(target.ObjectId, baseFolderId, target.RelativePath, token, intent.Marker.Sha256);
                return;
            }
            if (entries.Count(item => !item.IsDir) != 1 ||
                BatchCompletion.FindMarker(entries)?.ID != target.ObjectId ||
                entries.Count(item => item.ID == target.ObjectId) != 1 ||
                !DownloadRelayCleanup.IsSameBatch(await ListPublicationAsync("", false, token), target, target.BatchId))
                throw new CleanupWriteRejectedException();
        }
        catch (RcException ex) when (ex.Failure != RcFailure.OutcomeUnknown)
        {
            throw new CleanupWriteRejectedException();
        }
        await TrashAsync(target.ObjectId, target.DirectoryId, BatchCompletion.Name, token, intent.Marker.Sha256);
    }

    public Task<bool> VerifyBatchParentAsync(CompletionCleanupIntent intent, CancellationToken token) =>
        intent.BaseFolderId is { } parent && trash is not null
            ? trash.VerifyDirectoryParentAsync(intent.DirectoryId, parent, intent.BatchId, token)
            : Task.FromResult(false);

    private async Task TrashAsync(string objectId, string parentId, string name, CancellationToken token,
        string? expectedSha256 = null)
    {
        switch (await trash!.TrashAsync(objectId, parentId, name, token, expectedSha256))
        {
            case DriveTrashOutcome.Confirmed:
                return;
            case DriveTrashOutcome.Conflict:
            case DriveTrashOutcome.Unavailable:
                throw new CleanupWriteRejectedException();
            default:
                throw new RcException("drive/trash", RcFailure.OutcomeUnknown);
        }
    }

    public void Dispose() => rc.Dispose();
}
