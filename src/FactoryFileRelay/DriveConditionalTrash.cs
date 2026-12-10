using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal enum DriveTrashOutcome { Confirmed, Conflict, Unavailable, Unknown }

internal sealed class DriveConditionalTrash(HttpClient client, Func<CancellationToken, Task<string>> accessToken)
{
    public static HttpClient CreateClient() =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<DriveTrashOutcome> TrashAsync(string objectId, string parentId, string name,
        CancellationToken token, string? expectedSha256 = null)
    {
        if (!IsDriveId(objectId) || !IsDriveId(parentId) || objectId == parentId || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Invalid Drive cleanup identity.");

        var uri = new Uri($"https://www.googleapis.com/drive/v2/files/{objectId}" +
            "?supportsAllDrives=true&fields=id,etag,title,mimeType,parents(id),labels(trashed),sha256Checksum");
        var writeStarted = false;
        try
        {
            var authorization = new AuthenticationHeaderValue("Bearer", await accessToken(token));
            using var read = new HttpRequestMessage(HttpMethod.Get, uri);
            read.Headers.Authorization = authorization;
            using var observed = await client.SendAsync(read, token);
            if (observed.StatusCode == HttpStatusCode.NotFound)
                return DriveTrashOutcome.Conflict;
            if (!observed.IsSuccessStatusCode)
                return DriveTrashOutcome.Unavailable;

            var before = await observed.Content.ReadFromJsonAsync<Metadata>(cancellationToken: token);
            if (!Matches(before, objectId, parentId, name, trashed: false) ||
                (expectedSha256 is not null && !expectedSha256.Equals(before!.Sha256Checksum, StringComparison.OrdinalIgnoreCase)) ||
                !EntityTagHeaderValue.TryParse(before!.ETag, out var etag) || etag.IsWeak || etag.Tag == "*")
                return DriveTrashOutcome.Conflict;

            using var write = new HttpRequestMessage(HttpMethod.Patch, uri);
            write.Headers.Authorization = authorization;
            write.Headers.IfMatch.Add(etag);
            write.Content = JsonContent.Create(new { labels = new { trashed = true } });
            token.ThrowIfCancellationRequested();
            writeStarted = true;
            using var response = await client.SendAsync(write, token);
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
                return DriveTrashOutcome.Conflict;
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return DriveTrashOutcome.Unavailable;
            if (!response.IsSuccessStatusCode)
                return DriveTrashOutcome.Unknown;

            var after = await response.Content.ReadFromJsonAsync<Metadata>(cancellationToken: token);
            return Matches(after, objectId, parentId, name, trashed: true)
                ? DriveTrashOutcome.Confirmed : DriveTrashOutcome.Unknown;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
                or UnauthorizedAccessException ||
            (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return writeStarted ? DriveTrashOutcome.Unknown : DriveTrashOutcome.Unavailable;
        }
    }

    internal async Task<bool> VerifyDirectoryParentAsync(string id, string parentId, string name, CancellationToken token)
    {
        if (!IsDriveId(id) || !IsDriveId(parentId) || id == parentId)
            return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://www.googleapis.com/drive/v2/files/{id}?supportsAllDrives=true&fields=id,title,mimeType,parents(id),labels(trashed)");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(token));
            using var response = await client.SendAsync(request, token);
            return response.IsSuccessStatusCode &&
                await response.Content.ReadFromJsonAsync<Metadata>(cancellationToken: token) is
                    { MimeType: "application/vnd.google-apps.folder", Parents: [{ Id: var parent }], Labels.Trashed: false } folder &&
                folder.Id == id && folder.Title == name && parent == parentId;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException or
            UnauthorizedAccessException || ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool IsDriveId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z");

    private static bool Matches(Metadata? file, string id, string parentId, string name, bool trashed) =>
        file is { MimeType: { Length: > 0 }, Parents: [{ Id: var parent }], Labels.Trashed: var actual } &&
        file.Id == id && file.Title == name && parent == parentId && actual == trashed &&
        !file.MimeType.StartsWith("application/vnd.google-apps.", StringComparison.Ordinal);

    private sealed record Metadata(string? Id, string? ETag, string? Title, string? MimeType, Parent[]? Parents,
        Labels? Labels, string? Sha256Checksum);
    private sealed record Parent(string? Id);
    private sealed record Labels(bool? Trashed);
}
