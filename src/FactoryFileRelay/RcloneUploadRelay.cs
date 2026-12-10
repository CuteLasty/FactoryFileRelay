namespace FactoryFileRelay;

internal sealed class RcloneUploadRelay : IBatchCompletionWriter, IBaseFolderCompletionWriter, IDisposable
{
    private readonly RcloneRc rc;

    public RcloneUploadRelay(Uri endpoint, string user, string password, string scope, string sourceRoot,
        HttpMessageHandler? handler = null)
    {
        if (!Path.IsPathFullyQualified(sourceRoot))
            throw new ArgumentException("Upload root must be an absolute local directory.", nameof(sourceRoot));
        SourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        DownloadStaging.VerifyLocalRoot(SourceRoot);
        Scope = scope;
        rc = new RcloneRc(endpoint, user, password, Scope, handler: handler);
    }

    public string Scope { get; }
    public string SourceRoot { get; }
    public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) => rc.ReadCompletionAsync(batch, token);
    public Task WriteCompletionAsync(string batch, byte[] contents, CancellationToken token) => rc.WriteCompletionAsync(batch, contents, token);
    public Task<byte[]> ReadBaseCompletionAsync(string batch, CancellationToken token) =>
        rc.ReadCompletionAsync(batch, token, atBaseFolder: true);
    public Task WriteBaseCompletionAsync(string batch, byte[] contents, CancellationToken token) =>
        rc.WriteCompletionAsync(batch, contents, token, atBaseFolder: true);

    public Task<RcCapabilities> ProbeAsync(CancellationToken token) => rc.ProbeAsync(token);
    public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken token) => rc.ListAsync(directory, token);
    public Task<RcItem?> StatAsync(string path, CancellationToken token) => rc.StatAsync(path, token);
    public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken token) =>
        rc.ListPublicationAsync(directory, recurse, token);

    public Task CopyAsync(string source, string destination, bool upload, CancellationToken token)
    {
        if (!upload)
            throw new ArgumentException("This RC adapter only uploads.", nameof(upload));
        return rc.UploadFromLocalAsync(source, destination, SourceRoot, token);
    }

    public void Dispose() => rc.Dispose();
}
