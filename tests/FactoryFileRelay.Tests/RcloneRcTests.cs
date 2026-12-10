using System.Net;
using System.Text.Json;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class RcloneRcTests
{
    [Fact]
    public async Task CompletionTransfer_UsesOnlyTheBaseFolderManifestPath()
    {
        const string batch = "20261210120000";
        const string remotePath = batch + ".txt";
        var payload = "{}"u8.ToArray();
        var requests = 0;
        using var rc = Create(async (request, token) =>
        {
            Assert.Equal("/operations/copyfile", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var args = body.RootElement;
            var reading = ++requests == 2;
            Assert.Equal("drive:relay/a", args.GetProperty(reading ? "srcFs" : "dstFs").GetString());
            Assert.Equal(remotePath, args.GetProperty(reading ? "srcRemote" : "dstRemote").GetString());
            var local = args.GetProperty(reading ? "dstFs" : "srcFs");
            Assert.Equal("local", local.GetProperty("type").GetString());
            var name = args.GetProperty(reading ? "dstRemote" : "srcRemote").GetString();
            var localPath = Path.Combine(local.GetProperty("_root").GetString()!, name!);
            if (reading)
                await File.WriteAllBytesAsync(localPath, payload, token);
            else
                Assert.Equal(payload, await File.ReadAllBytesAsync(localPath, token));
            return Reply("{}");
        });

        await rc.WriteCompletionAsync(batch, payload, default);
        Assert.Equal(payload, await rc.ReadCompletionAsync(batch, default));
        await Assert.ThrowsAsync<ArgumentException>(() => rc.WriteCompletionAsync("../outside", payload, default));
        await Assert.ThrowsAsync<ArgumentException>(() => rc.ReadCompletionAsync("../outside", default));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Probe_ReportsBackendCapabilitiesUsingAuthenticatedPost()
    {
        using var rc = Create(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/operations/fsinfo", request.RequestUri!.AbsolutePath);
            Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("drive:relay/a", body.RootElement.GetProperty("fs").GetString());
            return Reply("""{"Features":{"DirMove":true},"Hashes":["md5","sha256"]}""");
        });

        var capabilities = await rc.ProbeAsync(default);
        Assert.True(capabilities.DirMove);
        Assert.Equal(["md5", "sha256"], capabilities.Hashes);
    }

    [Fact]
    public async Task Reads_ExposeNestedPathsAndHashAndDistinguishMissingObject()
    {
        using var rc = Create(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/operations/list")
                return Reply("""{"list":[{"Path":"batch/nested/a.jpg","Size":42,"IsDir":false}]}""");
            var body = await request.Content!.ReadAsStringAsync(token);
            return Reply(body.Contains("missing") ? """{"item":null}""" :
                """{"item":{"Path":"a.jpg","Size":42,"IsDir":false,"ID":"id","Hashes":{"MD5":"abc"}}}""");
        });
        Assert.Equal("nested/a.jpg", Assert.Single(await rc.ListAsync("batch", default)).Path);
        var item = Assert.IsType<RcItem>(await rc.StatAsync("batch/nested/a.jpg", default));
        Assert.Equal(42, item.Size);
        Assert.Equal("abc", item.Hashes!["MD5"]);
        Assert.Null(await rc.StatAsync("batch/missing.jpg", default));
    }

    [Theory]
    [InlineData(true, "staging:photos", "drive:relay/a")]
    [InlineData(false, "drive:relay/a", "staging:photos")]
    public async Task Copy_UsesConfiguredRoots(bool upload, string sourceRoot, string destinationRoot)
    {
        using var rc = Create(async (request, token) =>
        {
            Assert.Equal("/operations/copyfile", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal(sourceRoot, body.RootElement.GetProperty("srcFs").GetString());
            Assert.Equal(destinationRoot, body.RootElement.GetProperty("dstFs").GetString());
            Assert.Equal("nested/a.jpg", body.RootElement.GetProperty("srcRemote").GetString());
            Assert.Equal("work/a.tmp", body.RootElement.GetProperty("dstRemote").GetString());
            return Reply("{}");
        });
        await rc.CopyAsync("nested/a.jpg", "work/a.tmp", upload, default);
    }

    [Theory]
    [InlineData(401, "Rejected")]
    [InlineData(500, "OutcomeUnknown")]
    [InlineData(202, "OutcomeUnknown")]
    [InlineData(200, "OutcomeUnknown")]
    public async Task Copy_DoesNotReportAmbiguousResponseAsSuccess(int status, string expected)
    {
        using var rc = Create((_, _) => Task.FromResult(Reply("""{"error":"private/path"}""", (HttpStatusCode)status)));
        var error = await Assert.ThrowsAsync<RcException>(() => rc.CopyAsync("a.jpg", "b.jpg", true, default));
        Assert.Equal(expected, error.Failure.ToString());
        Assert.DoesNotContain("private/path", error.Message);
    }

    [Fact]
    public async Task TransportFailure_CanReconcileUsingASeparateReadWithoutRetryingCopy()
    {
        var calls = 0;
        using var rc = Create((request, _) =>
        {
            calls++;
            if (request.RequestUri!.AbsolutePath == "/operations/copyfile")
                throw new HttpRequestException("connection reset");
            return Task.FromResult(Reply("""{"item":{"Path":"b.jpg","Size":42,"IsDir":false}}"""));
        });
        var error = await Assert.ThrowsAsync<RcException>(() => rc.CopyAsync("a.jpg", "b.jpg", true, default));
        Assert.Equal(RcFailure.OutcomeUnknown, error.Failure);
        Assert.Equal(42, (await rc.StatAsync("b.jpg", default))!.Size);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ReadTimeoutReportsUnavailable()
    {
        using var rc = Create(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Reply("{}");
        }, TimeSpan.FromMilliseconds(50));
        var error = await Assert.ThrowsAsync<RcException>(() => rc.ProbeAsync(default));
        Assert.Equal(RcFailure.Unavailable, error.Failure);
    }

    [Theory]
    [InlineData("../a.jpg")]
    [InlineData("/a.jpg")]
    [InlineData("other:a.jpg")]
    [InlineData("nested\\a.jpg")]
    public async Task RejectsUnsafePathsBeforeMakingRequests(string path)
    {
        using var rc = Create((_, _) => throw new InvalidOperationException("Unexpected request."));
        await Assert.ThrowsAsync<ArgumentException>(() => rc.StatAsync(path, default));
    }

    [Fact]
    public async Task RejectsAmbiguousDirectoryListing()
    {
        using var rc = Create((_, _) => Task.FromResult(Reply("""
            {"list":[{"Path":"a.jpg","Size":42,"IsDir":false},{"Path":"a.jpg","Size":21,"IsDir":false}]}
            """)));
        var error = await Assert.ThrowsAsync<RcException>(() => rc.ListAsync("", default));
        Assert.Equal(RcFailure.InvalidResponse, error.Failure);
    }

    [Fact]
    public void RejectsNonLoopbackEndpoint()
    {
        Assert.Throws<ArgumentException>(() => new RcloneRc(new Uri("http://192.0.2.1:5572/"), "user", "password", "drive:relay/a"));
    }

    [Theory]
    [InlineData("CON.jpg")]
    [InlineData("../outside")]
    public void DownloadDestinationRejectsUnsafePaths(string path) =>
        Assert.Throws<InvalidDataException>(() => DownloadBatchPlanner.ValidateDestinationPath(path));

    private static HttpResponseMessage ListReply(RcItem[] items) =>
        Reply(JsonSerializer.Serialize(new { list = items }));

    private static RcloneRc Create(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        TimeSpan? timeout = null) =>
        new(new Uri("http://127.0.0.1:5572/"), "user", "password", "drive:relay/a", "staging:photos", new Stub(send), timeout);

    private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
