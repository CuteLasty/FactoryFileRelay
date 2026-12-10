using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal interface IRelayFiles
{
    Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken);
    Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken);
    Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken);
    Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken);
}

internal sealed record RcCapabilities(bool DirMove, string[] Hashes);
internal sealed record RcItem(string Path, long Size, bool IsDir, string? ID, Dictionary<string, string>? Hashes);

internal enum RcFailure { Rejected, Unavailable, InvalidResponse, OutcomeUnknown }

internal sealed class RcException(string operation, RcFailure failure, HttpStatusCode? status = null)
    : IOException($"RC {operation}: {failure}{(status is null ? "" : $" (HTTP {(int)status})")}.")
{
    public RcFailure Failure { get; } = failure;
}

internal sealed class RcloneRc : IRelayFiles, IDisposable
{
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly AuthenticationHeaderValue authorization;
    private readonly string remoteRoot;
    private readonly string? localRoot;

    public RcloneRc(Uri endpoint, string user, string password, string remoteRoot, string? localRoot = null,
        HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        ValidateEndpoint(endpoint);
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password) || user.Contains(':'))
            throw new ArgumentException("RC requires Basic authentication credentials.");
        ValidateRoot(remoteRoot);
        if (localRoot is not null)
            ValidateRoot(localRoot);
        this.endpoint = endpoint;
        this.remoteRoot = remoteRoot;
        this.localRoot = localRoot;
        authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
    }

    public async Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken)
    {
        const string operation = "operations/fsinfo";
        var body = await CallAsync(operation, new { fs = remoteRoot }, false, cancellationToken);
        try
        {
            var hashes = body.GetProperty("Hashes").Deserialize<string[]>() ?? throw new JsonException();
            if (hashes.Any(string.IsNullOrWhiteSpace))
                throw new JsonException();
            return new RcCapabilities(body.GetProperty("Features").GetProperty("DirMove").GetBoolean(), hashes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new RcException(operation, RcFailure.InvalidResponse);
        }
    }

    public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken) =>
        ListCoreAsync(directory, true, false, cancellationToken);

    public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken) =>
        ListCoreAsync(directory, recurse, recurse, cancellationToken);

    private async Task<IReadOnlyList<RcItem>> ListCoreAsync(string directory, bool recurse, bool showHash,
        CancellationToken cancellationToken)
    {
        ValidatePath(directory, allowEmpty: true);
        const string operation = "operations/list";
        var body = await CallAsync(operation, new { fs = remoteRoot, remote = directory, opt = new { recurse, showHash } },
            false, cancellationToken);
        try
        {
            var items = body.GetProperty("list").EnumerateArray().Select(ParseItem).ToArray();
            if (directory.Length != 0)
            {
                var prefix = directory + "/";
                items = items.Select(item =>
                {
                    if (!item.Path.StartsWith(prefix, StringComparison.Ordinal))
                        throw new JsonException();
                    return item with { Path = item.Path[prefix.Length..] };
                }).ToArray();
            }
            if (items.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
                throw new JsonException();
            return items;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new RcException(operation, RcFailure.InvalidResponse);
        }
    }

    public async Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken)
    {
        ValidatePath(path);
        const string operation = "operations/stat";
        var body = await CallAsync(operation, new { fs = remoteRoot, remote = path, opt = new { showHash = true } },
            false, cancellationToken);
        try
        {
            var item = body.GetProperty("item");
            return item.ValueKind == JsonValueKind.Null ? null : ParseItem(item);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new RcException(operation, RcFailure.InvalidResponse);
        }
    }

    public async Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken)
    {
        ValidatePath(source);
        ValidatePath(destination);
        if (localRoot is null)
            throw new InvalidOperationException("Copy requires a configured local rclone root.");
        await CallAsync("operations/copyfile", new
        {
            srcFs = upload ? localRoot : remoteRoot,
            srcRemote = source,
            dstFs = upload ? remoteRoot : localRoot,
            dstRemote = destination,
        }, true, cancellationToken);
    }

    internal async Task DownloadToLocalAsync(string source, string destination, string localDirectory,
        CancellationToken cancellationToken)
    {
        ValidatePath(source);
        DownloadBatchPlanner.ValidateDestinationPath(destination);
        if (!Regex.IsMatch(source, @"\A[0-9]+(?:_done)?/") ||
            !Regex.IsMatch(destination.Split('/')[^1], @"\A\.ffr-[0-9a-f]{32}\.tmp\z"))
            throw new ArgumentException("RC download must use a published member and a reserved staging path.");

        DownloadStaging.VerifyLocalRoot(Path.GetDirectoryName(Path.Combine(localDirectory, destination))!);
        await CallAsync("operations/copyfile", new
        {
            srcFs = remoteRoot,
            srcRemote = source,
            dstFs = new { type = "local", _root = localDirectory },
            dstRemote = destination,
        }, true, cancellationToken);
    }

    internal async Task UploadFromLocalAsync(string source, string destination, string localDirectory,
        CancellationToken cancellationToken)
    {
        ValidatePath(source);
        ValidatePath(destination);
        var separator = destination.IndexOf('/');
        if (separator <= 0 || !Regex.IsMatch(destination[..separator], @"\A[0-9]+\z") ||
            destination[(separator + 1)..] != source)
            throw new ArgumentException("RC upload requires a numeric original batch and the unchanged member path.");

        await UploadLocalFileAsync(source, destination, localDirectory, cancellationToken);
    }

    private async Task UploadLocalFileAsync(string source, string destination, string localDirectory,
        CancellationToken cancellationToken)
    {
        var sourcePath = Path.Combine(localDirectory, source);
        DownloadStaging.VerifyLocalRoot(Path.GetDirectoryName(sourcePath)!);
        if ((File.GetAttributes(sourcePath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("RC upload source must be an ordinary file.");
        await CallAsync("operations/copyfile", new
        {
            srcFs = new { type = "local", _root = localDirectory },
            srcRemote = source,
            dstFs = remoteRoot,
            dstRemote = destination,
        }, true, cancellationToken);
    }

    internal Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token, bool atBaseFolder = false) =>
        ReadCompletionFileAsync(CompletionPath(batch, atBaseFolder), token);

    private async Task<byte[]> ReadCompletionFileAsync(string remotePath, CancellationToken token)
    {
        var temporary = Directory.CreateTempSubdirectory("ffr-marker-");
        var path = Path.Combine(temporary.FullName, BatchCompletion.Name);
        try
        {
            await CallAsync("operations/copyfile", new
            {
                srcFs = remoteRoot, srcRemote = remotePath,
                dstFs = new { type = "local", _root = temporary.FullName }, dstRemote = BatchCompletion.Name,
            }, false, token);
            await using var file = File.OpenRead(path);
            if (file.Length is 0 or > BatchCompletion.MaxBytes)
                throw new InvalidDataException("Invalid completion manifest size.");
            var contents = new byte[(int)file.Length];
            await file.ReadExactlyAsync(contents, token);
            return contents;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    internal async Task WriteCompletionAsync(string batch, byte[] contents, CancellationToken token, bool atBaseFolder = false)
    {
        var remotePath = CompletionPath(batch, atBaseFolder);
        if (contents.Length is 0 or > BatchCompletion.MaxBytes)
            throw new ArgumentException("Invalid completion manifest.");
        var temporary = Directory.CreateTempSubdirectory("ffr-marker-");
        var path = Path.Combine(temporary.FullName, BatchCompletion.Name);
        try
        {
            await File.WriteAllBytesAsync(path, contents, token);
            await UploadLocalFileAsync(BatchCompletion.Name, remotePath, temporary.FullName, token);
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static string CompletionPath(string batch, bool atBaseFolder)
    {
        if (!BatchCompletion.IsBatchId(batch))
            throw new ArgumentException("Invalid completion batch.", nameof(batch));
        return atBaseFolder ? $"{batch}.txt" : $"{batch}/{BatchCompletion.Name}";
    }

    private async Task<JsonElement> CallAsync(string operation, object payload, bool writes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, operation));
        request.Headers.Authorization = authorization;
        request.Content = JsonContent.Create(payload);
        try
        {
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var rejected = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound;
                throw new RcException(operation, rejected ? RcFailure.Rejected
                    : writes ? RcFailure.OutcomeUnknown
                    : (int)response.StatusCode >= 500 ? RcFailure.Unavailable : RcFailure.Rejected, response.StatusCode);
            }
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (body.RootElement.ValueKind != JsonValueKind.Object || body.RootElement.TryGetProperty("error", out _) ||
                (writes && body.RootElement.EnumerateObject().Any()))
                throw new JsonException();
            return body.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new RcException(operation, writes ? RcFailure.OutcomeUnknown : RcFailure.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            ex is OperationCanceledException && (writes || !token.IsCancellationRequested))
        {
            throw new RcException(operation, writes ? RcFailure.OutcomeUnknown : RcFailure.Unavailable);
        }
    }

    private static RcItem ParseItem(JsonElement item)
    {
        var path = item.GetProperty("Path").GetString() ?? throw new JsonException();
        ValidatePath(path);
        return new RcItem(path, item.GetProperty("Size").GetInt64(), item.GetProperty("IsDir").GetBoolean(),
            item.TryGetProperty("ID", out var id) ? id.GetString() : null,
            item.TryGetProperty("Hashes", out var hashes) ? hashes.Deserialize<Dictionary<string, string>>() : null);
    }

    internal static void ValidateEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            !IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var address) ||
            !IPAddress.IsLoopback(address) || endpoint.AbsolutePath != "/" ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw new ArgumentException("RC endpoint must be a loopback IP URL without a path or credentials.");
    }

    internal static void ValidateRoot(string root)
    {
        var colon = root.IndexOf(':');
        if (colon <= 0 || !Regex.IsMatch(root[..colon], @"\A[A-Za-z0-9_-]+\z"))
            throw new ArgumentException("RC filesystem must use a configured remote name.");
        ValidatePath(root[(colon + 1)..], allowEmpty: true);
    }

    internal static void ValidatePath(string path, bool allowEmpty = false)
    {
        if (allowEmpty && path.Length == 0)
            return;
        if (path.Any(char.IsControl) || path.IndexOfAny(['\\', ':']) >= 0 ||
            path.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".." ||
                part.EndsWith('.') || part.EndsWith(' ')))
            throw new ArgumentException("RC paths must be unambiguous relative paths.");
    }

    public void Dispose() => client.Dispose();
}
