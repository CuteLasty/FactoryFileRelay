namespace FactoryFileRelay;

internal sealed class RcloneDownloadRelay : IDownloadStagingRelay, IBatchCompletionReader, IDisposable
{
    private readonly RcloneRc rc;

    public RcloneDownloadRelay(Uri endpoint, string user, string password, string scope, string localRoot,
        HttpMessageHandler? handler = null)
    {
        if (!Path.IsPathFullyQualified(localRoot))
            throw new ArgumentException("Download root must be an absolute local directory.", nameof(localRoot));
        LocalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localRoot));
        DownloadStaging.VerifyLocalRoot(LocalRoot);
        Scope = scope;
        rc = new RcloneRc(endpoint, user, password, Scope, handler: handler);
    }

    public string Scope { get; }
    public string LocalRoot { get; }
    public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) => rc.ReadCompletionAsync(batch, token);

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

    public void Dispose() => rc.Dispose();
}
