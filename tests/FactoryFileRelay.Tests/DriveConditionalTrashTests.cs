using System.Net;
using System.Text;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class DriveConditionalTrashTests
{
    [Theory]
    [InlineData("parent", "\"version-1\"", 200, "Confirmed", 2)]
    [InlineData("parent", "\"version-1\"", 412, "Conflict", 2)]
    [InlineData("parent", "\"version-1\"", 503, "Unknown", 2)]
    [InlineData("parent", "\"version-1\"", 401, "Unavailable", 2)]
    [InlineData("other", "\"version-1\"", 200, "Conflict", 1)]
    [InlineData("parent", "W/\"version-1\"", 200, "Conflict", 1)]
    public async Task TrashesOnlyExpectedParentAndUsesObservedVersion(string parent, string etag, int writeStatus,
        string expected, int requests)
    {
        using var handler = new Handler(parent, etag, writeStatus);
        using var client = new HttpClient(handler);
        var trash = new DriveConditionalTrash(client, _ => Task.FromResult("fixture-token"));
        Assert.Equal(expected, (await trash.TrashAsync("file", "parent", "photo.jpg", default)).ToString());
        Assert.Equal(requests, handler.Requests);
    }

    [Fact]
    public async Task RefusesCompletionFileWhoseContentChangedBeforeConditionalWrite()
    {
        using var handler = new Handler("parent", "\"version-1\"", 200);
        using var client = new HttpClient(handler);
        var trash = new DriveConditionalTrash(client, _ => Task.FromResult("fixture-token"));
        Assert.Equal(DriveTrashOutcome.Conflict,
            await trash.TrashAsync("file", "parent", "photo.jpg", default, expectedSha256: new string('A', 64)));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task MissingCredentialDoesNotSendDriveRequest()
    {
        using var handler = new Handler("parent", "\"version-1\"", 200);
        using var client = new HttpClient(handler);
        var trash = new DriveConditionalTrash(client, _ => Task.FromException<string>(new FileNotFoundException()));
        Assert.Equal(DriveTrashOutcome.Unavailable, await trash.TrashAsync("file", "parent", "photo.jpg", default));
        Assert.Equal(0, handler.Requests);
    }

    [Theory]
    [InlineData(200, "Confirmed")]
    [InlineData(412, "Conflict")]
    public async Task ExpiryBetweenReadAndWriteRequiresFreshCredentialAndVersionOnNextAttempt(
        int secondWriteStatus, string expected)
    {
        var fixture = Directory.CreateTempSubdirectory("ffr-cleanup-expiry-");
        try
        {
            var path = Path.Combine(fixture.FullName, "token");
            var replacement = Path.Combine(fixture.FullName, "replacement");
            await File.WriteAllTextAsync(path, "first-fixture-token");
            await File.WriteAllTextAsync(replacement, "second-fixture-token");
            using var handler = new ExpiryHandler(path, replacement, secondWriteStatus);
            using var client = new HttpClient(handler);
            var trash = new DriveConditionalTrash(client, DriveAccessTokenSource.Create(null, path));

            Assert.Equal(DriveTrashOutcome.Unavailable, await trash.TrashAsync("file", "parent", "photo.jpg", default));
            Assert.Equal(2, handler.Requests);

            Assert.Equal(expected, (await trash.TrashAsync("file", "parent", "photo.jpg", default)).ToString());
            Assert.Equal(4, handler.Requests);
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    private sealed class ExpiryHandler(string path, string replacement, int secondWriteStatus) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var number = ++Requests;
            Assert.InRange(number, 1, 4);
            var firstAttempt = number <= 2;
            var etag = firstAttempt ? "\"version-1\"" : "\"version-2\"";
            Assert.Equal(firstAttempt ? "first-fixture-token" : "second-fixture-token",
                request.Headers.Authorization?.Parameter);
            if (number is 1 or 3)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                if (number == 1)
                    File.Move(replacement, path, overwrite: true);
                return Task.FromResult(Response(200, false, "parent", etag));
            }

            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal(etag, Assert.Single(request.Headers.IfMatch).ToString());
            return Task.FromResult(Response(firstAttempt ? 401 : secondWriteStatus, true, "parent", etag));
        }
    }

    private sealed class Handler(string parent, string etag, int writeStatus) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Assert.Equal("www.googleapis.com", request.RequestUri!.Host);
            Assert.Equal("/drive/v2/files/file", request.RequestUri.AbsolutePath);
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
                return Response(200, false, parent, etag);
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal(etag, Assert.Single(request.Headers.IfMatch).ToString());
            Assert.Equal("{\"labels\":{\"trashed\":true}}", await request.Content!.ReadAsStringAsync(token));
            return Response(writeStatus, true, parent, etag);
        }
    }

    private static HttpResponseMessage Response(int status, bool trashed, string parent, string etag) => new((HttpStatusCode)status)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "file", etag, title = "photo.jpg", mimeType = "image/jpeg",
            parents = new[] { new { id = parent } }, labels = new { trashed },
        }), Encoding.UTF8, "application/json"),
    };
}
