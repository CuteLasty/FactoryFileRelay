using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace FactoryFileRelay.Tests;

public sealed class IsolatedDriveFactAttribute : FactAttribute
{
    public IsolatedDriveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT") is null)
            Skip = "Requires an explicitly configured isolated rclone Drive root.";
    }
}

[Collection("Isolated Drive")]
public sealed class DrivePublicationTests(ITestOutputHelper output)
{
    [IsolatedDriveFact]
    public async Task LostRenameResponseRecoversFromSqlite()
    {
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        using var rc = new RcloneRc(endpoint, user, password, root);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(60),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        var batch = $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}{RandomNumberGenerator.GetInt32(100000, 1000000)}";
        var published = batch + "_done";
        const string file = "synthetic.bin";
        const string member = "nested/" + file;
        var payload = Encoding.UTF8.GetBytes("FactoryFileRelay isolated recovery fixture");
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var reconciler = new PublicationReconciler(rc);
        var initialRoots = await rc.ListPublicationAsync("", false, default);
        Assert.DoesNotContain(initialRoots, entry => entry.Path == batch || entry.Path == published);
        output.WriteLine($"Isolated test batch: {batch}");

        var fixture = Directory.CreateTempSubdirectory("ffr-drive-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(fixture.FullName, file), payload);
            await Call("operations/copyfile", new { srcFs = fixture.FullName, srcRemote = file, dstFs = root, dstRemote = $"{batch}/{member}" });
            var roots = await rc.ListPublicationAsync("", false, default);
            var original = Assert.Single(roots, entry => entry.Path == batch && entry.IsDir);
            Assert.False(string.IsNullOrWhiteSpace(original.ID));
            using (var state = StateSession.TryOpen(fixture.FullName)!)
            {
                var journal = new PublicationJournal(state.Store, reconciler, root);
                Assert.True(journal.TryPrepare("drive-test", batch, original.ID!, [new(member, payload.Length, hash)]));
            }

            var separator = root.EndsWith(':') ? "" : "/";
            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await Call("sync/move", new { srcFs = $"{root}{separator}{batch}", dstFs = $"{root}{separator}{published}" });
                throw new IOException("Injected lost response after RC completed the rename.");
            });

            Assert.Equal(PublicationObservation.Published, Recover(fixture.FullName, root, batch, reconciler));
            using (var state = StateSession.TryOpen(fixture.FullName)!)
                Assert.Equal(WorkStatus.Completed,
                    state.Store.Find(new(WorkOperation.Publication, "drive-test", batch, ""))!.Status);

            await Call("operations/deletefile", new { fs = root, remote = $"{published}/{member}" });
            await Call("operations/rmdir", new { fs = root, remote = $"{published}/nested" });
            await Call("operations/rmdir", new { fs = root, remote = published });
            var after = await rc.ListPublicationAsync("", false, default);
            Assert.DoesNotContain(after, entry => entry.Path == batch || entry.Path == published);
        }
        finally
        {
            fixture.Delete(recursive: true);
        }

        async Task Call(string operation, object arguments)
        {
            using var response = await http.PostAsJsonAsync(operation, arguments);
            Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
        }
    }

    [IsolatedDriveFact]
    public async Task VerifiedDownloadLandsInTheBoundLocalDirectory()
    {
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        var container = "ffr-download-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        const string path = "nested/synthetic.bin";
        const string remotePath = "123_done/" + path;
        var payload = Encoding.UTF8.GetBytes("FactoryFileRelay synthetic download validation");
        var fixture = Directory.CreateTempSubdirectory("ffr-download-");
        try
        {
            var incoming = fixture.CreateSubdirectory("incoming");
            var stateDirectory = fixture.CreateSubdirectory("state");
            using var relay = new RcloneDownloadRelay(endpoint, user, password, scope, incoming.FullName);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                BaseAddress = endpoint,
                Timeout = TimeSpan.FromSeconds(60),
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

            await File.WriteAllBytesAsync(Path.Combine(fixture.FullName, "fixture.bin"), payload);
            output.WriteLine($"Isolated download directory: {container}");
            await Call("operations/copyfile", new
            {
                srcFs = fixture.FullName, srcRemote = "fixture.bin", dstFs = root, dstRemote = $"{container}/{remotePath}",
            });
            var batch = Assert.Single(await new DownloadBatchPlanner(relay).DiscoverAsync(default));
            var candidate = Assert.Single(batch.Files);
            Assert.Equal(path, candidate.RelativePath);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["download-once", endpoint.AbsoluteUri, scope, "drive-test",
                incoming.FullName, stateDirectory.FullName], stdout, stderr));
            Assert.Empty(stderr.ToString());
            using (var summary = System.Text.Json.JsonDocument.Parse(stdout.ToString()))
            {
                Assert.Equal(1, summary.RootElement.GetProperty("delivered").GetInt32());
                Assert.Equal(1, summary.RootElement.GetProperty("awaitingCleanup").GetInt32());
            }
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(incoming.FullName, path)));
            Assert.Empty(Directory.GetFiles(incoming.FullName, "*.tmp", SearchOption.AllDirectories));
            using (var state = StateSession.TryOpen(stateDirectory.FullName)!)
                Assert.Equal(WorkStatus.Completed, state.Store.Find(new(WorkOperation.Landing, "drive-test", batch.BatchId, path))!.Status);
            Assert.Equal(candidate.ObjectId, Assert.Single((await new DownloadBatchPlanner(relay).DiscoverAsync(default)).Single().Files).ObjectId);

            await Call("operations/deletefile", new { fs = root, remote = $"{container}/{remotePath}" });
            foreach (var directory in new[] { $"{container}/123_done/nested", $"{container}/123_done", container })
                await Call("operations/rmdir", new { fs = root, remote = directory });

            async Task Call(string operation, object arguments)
            {
                using var response = await http.PostAsJsonAsync(operation, arguments);
                Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
            }
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    // The named mutex must be released by the thread that acquired it.
    private static PublicationObservation Recover(string directory, string root, string batch, PublicationReconciler reconciler)
    {
        using var state = StateSession.TryOpen(directory)!;
        return new PublicationJournal(state.Store, reconciler, root)
            .RecoverAsync("drive-test", batch, default).GetAwaiter().GetResult();
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Missing test setting {name}.");
}

[CollectionDefinition("Isolated Drive", DisableParallelization = true)]
public sealed class IsolatedDriveCollection;
