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
    public async Task LostManifestResponseRecoversFromSqlite()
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
        var published = batch + ".txt";
        const string file = "synthetic.bin";
        const string member = "nested/" + file;
        var payload = Encoding.UTF8.GetBytes("FactoryFileRelay isolated recovery fixture");
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var initialRoots = await rc.ListPublicationAsync("", false, default);
        Assert.DoesNotContain(initialRoots, entry => entry.Path == batch || entry.Path == published);
        output.WriteLine($"Isolated test batch: {batch}");

        var fixture = Directory.CreateTempSubdirectory("ffr-drive-");
        using var writer = new RcloneUploadRelay(endpoint, user, password, root, fixture.FullName);
        var reconciler = new PublicationReconciler(writer);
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

            await Assert.ThrowsAsync<IOException>(async () =>
            {
                await writer.WriteBaseCompletionAsync(batch, BatchCompletion.Encode(batch, original.ID!, [new(member, payload.Length, hash)]), default);
                throw new IOException("Injected lost response after RC wrote the completion manifest.");
            });

            Assert.Equal(PublicationObservation.Published, Recover(fixture.FullName, root, batch, reconciler));
            using (var state = StateSession.TryOpen(fixture.FullName)!)
                Assert.Equal(WorkStatus.Completed,
                    state.Store.Find(new(WorkOperation.Publication, "drive-test", batch, ""))!.Status);

            await Call("operations/deletefile", new { fs = root, remote = $"{batch}/{member}" });
            await Call("operations/rmdir", new { fs = root, remote = $"{batch}/nested" });
            await Call("operations/rmdir", new { fs = root, remote = batch });
            await Call("operations/deletefile", new { fs = root, remote = published });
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
        const string remotePath = "123/" + path;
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
            var listed = Assert.Single(await relay.ListPublicationAsync("", false, default));
            using var publisher = new RcloneUploadRelay(endpoint, user, password, scope, fixture.FullName);
            await publisher.WriteBaseCompletionAsync("123", BatchCompletion.Encode("123", listed.ID!,
                [new(path, payload.Length, Convert.ToHexString(SHA256.HashData(payload)))]), default);
            var batch = Assert.Single(await new DownloadBatchPlanner(relay).DiscoverBaseFolderAsync(default));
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
            Assert.Equal(candidate.ObjectId, Assert.Single((await new DownloadBatchPlanner(relay).DiscoverBaseFolderAsync(default)).Single().Files).ObjectId);

            await Call("operations/deletefile", new { fs = root, remote = $"{container}/{remotePath}" });
            await Call("operations/deletefile", new { fs = root, remote = $"{container}/123.txt" });
            foreach (var directory in new[] { $"{container}/123/nested", $"{container}/123", container })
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

    [IsolatedDriveFact]
    public async Task MultipleReceiveTasksKeepMatchingNamesIsolatedAcrossReruns()
    {
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        var container = "ffr-multi-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        const string batch = "123";
        const string member = "nested/photo.bin";
        using var validation = new RcloneRc(endpoint, user, password, root);
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(60),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

        var fixture = Directory.CreateTempSubdirectory("ffr-multi-");
        output.WriteLine($"Isolated multi-receive directory: {container}");
        try
        {
            fixture.CreateSubdirectory("state");
            var tasks = new[] { ("receive-a", "alpha"), ("receive-b", "bravo") };
            foreach (var (task, payload) in tasks)
            {
                fixture.CreateSubdirectory(task);
                await File.WriteAllTextAsync(Path.Combine(fixture.FullName, "fixture.bin"), payload);
                await Call("operations/copyfile", new
                {
                    srcFs = fixture.FullName, srcRemote = "fixture.bin", dstFs = root,
                    dstRemote = $"{container}/{task}/{batch}/{member}",
                });
                using var taskRelay = new RcloneDownloadRelay(endpoint, user, password, $"{scope}/{task}",
                    Path.Combine(fixture.FullName, task));
                var directory = Assert.Single(await taskRelay.ListPublicationAsync("", false, default));
                var bytes = Encoding.UTF8.GetBytes(payload);
                var manifest = BatchCompletion.Encode(batch, directory.ID!,
                    [new(member, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)))]);
                await File.WriteAllBytesAsync(Path.Combine(fixture.FullName, "manifest.txt"), manifest);
                await Call("operations/copyfile", new { srcFs = fixture.FullName, srcRemote = "manifest.txt", dstFs = root,
                    dstRemote = $"{container}/{task}/{batch}.txt" });
            }

            var yamlPath = Path.Combine(fixture.FullName, "receive.yaml");
            await File.WriteAllTextAsync(yamlPath, $"""
                rcEndpoint: {endpoint.AbsoluteUri}
                stateDirectory: state
                maxParallel: 2
                tasks:
                  - taskId: receive-a
                    destinationRoot: receive-a
                    driveFolder: {scope}/receive-a
                  - taskId: receive-b
                    destinationRoot: receive-b
                    driveFolder: {scope}/receive-b
                """);

            VerifyRound(1, 0);
            foreach (var (task, payload) in tasks)
            {
                var landed = Path.Combine(fixture.FullName, task, member);
                Assert.Equal(payload, await File.ReadAllTextAsync(landed));
                File.SetLastWriteTimeUtc(landed, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            }
            VerifyRound(0, 1);
            using (var readiness = new StringWriter())
            {
                Assert.Equal(0, CliApplication.Run(["service-check", "receive", yamlPath], readiness, TextWriter.Null));
                Assert.Contains("\"check\":\"remoteList\",\"taskId\":\"receive-b\",\"failure\":null", readiness.ToString());
            }
            foreach (var (task, payload) in tasks)
            {
                var target = Path.Combine(fixture.FullName, task);
                var landed = Assert.Single(Directory.GetFiles(target, "*", SearchOption.AllDirectories));
                Assert.Equal(Path.GetFullPath(Path.Combine(target, member)), landed);
                Assert.Equal(payload, await File.ReadAllTextAsync(landed));
                Assert.Equal(2020, File.GetLastWriteTimeUtc(landed).Year);

                await Call("operations/deletefile", new { fs = root, remote = $"{container}/{task}/{batch}/{member}" });
                await Call("operations/deletefile", new { fs = root, remote = $"{container}/{task}/{batch}.txt" });
                foreach (var folder in new[] { $"{container}/{task}/{batch}/nested", $"{container}/{task}/{batch}", $"{container}/{task}" })
                    await Call("operations/rmdir", new { fs = root, remote = folder });
            }
            await Call("operations/rmdir", new { fs = root, remote = container });
            Assert.DoesNotContain(await validation.ListPublicationAsync("", false, default), item => item.Path == container);

            void VerifyRound(int delivered, int previouslyFinalized)
            {
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["download-once", yamlPath], stdout, stderr));
                Assert.Empty(stderr.ToString());
                var lines = stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(tasks.Length, lines.Length);
                for (var index = 0; index < lines.Length; index++)
                {
                    using var summary = System.Text.Json.JsonDocument.Parse(lines[index]);
                    var result = summary.RootElement;
                    Assert.Equal(tasks[index].Item1, result.GetProperty("taskId").GetString());
                    Assert.Equal(delivered, result.GetProperty("delivered").GetInt32());
                    Assert.Equal(previouslyFinalized, result.GetProperty("previouslyFinalized").GetInt32());
                    Assert.Equal(1, result.GetProperty("awaitingCleanup").GetInt32());
                }
            }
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
    public async Task CompletionManifestPublishesAndDownloadsWithoutRenaming()
    {
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        var container = "ffr-upload-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        const string member = "nested/synthetic.bin";
        var payload = Encoding.UTF8.GetBytes("FactoryFileRelay isolated source mapping");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(60),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

        var fixture = Directory.CreateTempSubdirectory("ffr-upload-");
        output.WriteLine($"Isolated upload directory: {container}");
        try
        {
            var source = fixture.CreateSubdirectory("source");
            var nested = source.CreateSubdirectory("nested");
            var path = Path.Combine(nested.FullName, "synthetic.bin");
            await File.WriteAllBytesAsync(path, payload);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
            using var relay = new RcloneUploadRelay(endpoint, user, password, scope, source.FullName);
            await Call("operations/mkdir", new { fs = root, remote = container });
            var stateDirectory = fixture.CreateSubdirectory("state").FullName;
            var yaml = Path.Combine(fixture.FullName, "scan.yaml");
            await File.WriteAllTextAsync(yaml, $"""
                tasks:
                  - taskId: drive-upload-test
                    sourceRoot: source
                    driveFolder: {scope}
                    waitMinutes: 0
                    deleteSourceAfterPublish: true
                """);
            var batch = RunStaging();
            Assert.Equal(batch, RunStaging());
            using (var state = StateSession.TryOpen(stateDirectory)!)
                Assert.Null(state.Store.Find(new(WorkOperation.Publication, "drive-upload-test", batch, "")));

            var directory = Assert.Single(await relay.ListPublicationAsync("", false, default));
            Assert.True(directory.IsDir);
            Assert.Equal(batch, directory.Path);
            var remote = Assert.Single(await relay.ListPublicationAsync(batch, true, default), item => !item.IsDir);
            Assert.Equal(member, remote.Path);
            Assert.Equal(IntegrityResult.Match, TransferIntegrity.Compare(new FileFingerprint(payload.Length, expectedHash), remote.Size, remote.Hashes));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));

            var incoming = fixture.CreateSubdirectory("incoming");
            var receivingState = fixture.CreateSubdirectory("receiving-state");
            using var receiver = new RcloneDownloadRelay(endpoint, user, password, scope, incoming.FullName);
            Assert.Empty(await new DownloadBatchPlanner(receiver).DiscoverBaseFolderAsync(default));
            using var publishOutput = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["upload-once", endpoint.AbsoluteUri, yaml, stateDirectory, "drive-upload-test"],
                publishOutput, TextWriter.Null));
            using (var published = System.Text.Json.JsonDocument.Parse(publishOutput.ToString()))
            {
                Assert.Equal(1, published.RootElement.GetProperty("publishedFiles").GetInt32());
                Assert.Equal("Completed", Assert.Single(published.RootElement.GetProperty("sourceCleanup").EnumerateArray())
                    .GetProperty("status").GetString());
            }
            Assert.False(File.Exists(path));
            Assert.Equal(directory.ID, Assert.Single(await relay.ListPublicationAsync("", false, default), item => item.IsDir).ID);
            var received = Assert.Single(await new DownloadBatchPlanner(receiver).DiscoverBaseFolderAsync(default));
            Assert.True(received.CompletionMarker);
            Assert.Equal(member, Assert.Single(received.Files).RelativePath);
            Assert.Equal(0, CliApplication.Run(["download-once", endpoint.AbsoluteUri, scope, "drive-receive-test",
                incoming.FullName, receivingState.FullName], TextWriter.Null, TextWriter.Null));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(incoming.FullName, member)));
            Assert.False(File.Exists(Path.Combine(incoming.FullName, batch + ".txt")));

            var useCleanupCli = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN")) ||
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN_FILE"));
            var useAutoCleanup = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN_FILE"));
            var receiveYaml = Path.Combine(fixture.FullName, "receive.yaml");
            if (useCleanupCli)
            {
                using var parentRelay = new RcloneRc(endpoint, user, password, root);
                var parent = Assert.Single(await parentRelay.ListPublicationAsync("", false, default), item => item.Path == container);
                await File.WriteAllTextAsync(receiveYaml, $"""
                    rcEndpoint: {endpoint.AbsoluteUri}
                    stateDirectory: receiving-state
                    cleanupAfterReceive: {(useAutoCleanup ? "true" : "false")}
                    tasks:
                      - taskId: drive-receive-test
                        destinationRoot: incoming
                        driveFolder: {scope}
                        baseFolderId: "{parent.ID}"
                    """);
                using var cleanupOutput = new StringWriter();
                using var credentialCheck = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["service-check", "receive", receiveYaml, "--cleanup"],
                    credentialCheck, TextWriter.Null));
                Assert.Contains("\"check\":\"cleanupCredential\",\"taskId\":null,\"failure\":null",
                    credentialCheck.ToString());
                var cleanupArgs = useAutoCleanup ? new[] { "download-once", receiveYaml }
                    : new[] { "download-cleanup", receiveYaml, "drive-receive-test" };
                Assert.Equal(0, CliApplication.Run(cleanupArgs, cleanupOutput, TextWriter.Null));
                using var cleanup = System.Text.Json.JsonDocument.Parse(cleanupOutput.ToString());
                Assert.Equal(1, cleanup.RootElement.GetProperty(useAutoCleanup ? "cleanedFiles" : "completed").GetInt32());
                if (useAutoCleanup)
                {
                    Assert.Equal(1, cleanup.RootElement.GetProperty("finalizedBatches").GetInt32());
                    Assert.Equal(0, cleanup.RootElement.GetProperty("awaitingCleanup").GetInt32());
                    using var autoRetry = new StringWriter();
                    Assert.Equal(0, CliApplication.Run(cleanupArgs, autoRetry, TextWriter.Null));
                    using var repeatedAuto = System.Text.Json.JsonDocument.Parse(autoRetry.ToString());
                    Assert.Equal(0, repeatedAuto.RootElement.GetProperty("cleanedFiles").GetInt32());
                    Assert.Equal(0, repeatedAuto.RootElement.GetProperty("finalizedBatches").GetInt32());
                }
            }
            else
            {
                using (var state = StateSession.TryOpen(receivingState.FullName)!)
                {
                    var key = new WorkKey(WorkOperation.Landing, "drive-receive-test", batch, member);
                    var target = DownloadRelayCleanup.ReadTarget(state.Store.Find(key)!);
                    Assert.True(state.Store.TryBegin(key with { Operation = WorkOperation.Cleanup },
                        System.Text.Json.JsonSerializer.Serialize(target)));
                }
                await Call("operations/deletefile", new { fs = root, remote = $"{container}/{batch}/{member}" });
            }
            using var recoveryOutput = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["download-once", endpoint.AbsoluteUri, scope, "drive-receive-test",
                incoming.FullName, receivingState.FullName], recoveryOutput, TextWriter.Null));
            using (var recovered = System.Text.Json.JsonDocument.Parse(recoveryOutput.ToString()))
            {
                Assert.Equal(useCleanupCli ? 0 : 1, recovered.RootElement.GetProperty("reconciledCleanup").GetInt32());
                Assert.Equal(0, recovered.RootElement.GetProperty("awaitingCleanup").GetInt32());
                Assert.Equal(0, recovered.RootElement.GetProperty("delivered").GetInt32());
                Assert.Equal(useAutoCleanup ? 0 : 1, recovered.RootElement.GetProperty("batchesReadyForCleanup").GetInt32());
            }
            if (useCleanupCli)
            {
                using var finalized = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["download-cleanup", receiveYaml, "drive-receive-test", "--finalize"],
                    finalized, TextWriter.Null));
                using var finalization = System.Text.Json.JsonDocument.Parse(finalized.ToString());
                Assert.Equal(useAutoCleanup ? 0 : 1, finalization.RootElement.GetProperty("finalizedBatches").GetInt32());
                using var repeated = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["download-cleanup", receiveYaml, "drive-receive-test", "--finalize"],
                    repeated, TextWriter.Null));
                using var repeat = System.Text.Json.JsonDocument.Parse(repeated.ToString());
                Assert.Equal(0, repeat.RootElement.GetProperty("finalizedBatches").GetInt32());
            }
            else
            {
                await Call("operations/deletefile", new { fs = root, remote = $"{container}/{batch}.txt" });
            }
            foreach (var folder in new[] { $"{container}/{batch}/nested", $"{container}/{batch}", container })
                await Call("operations/rmdir", new { fs = root, remote = folder });
            using var rootRelay = new RcloneRc(endpoint, user, password, root);
            Assert.DoesNotContain(await rootRelay.ListPublicationAsync("", false, default), item => item.Path == container);

            string RunStaging()
            {
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["upload-stage-once", endpoint.AbsoluteUri, yaml, stateDirectory,
                    "drive-upload-test"], stdout, stderr));
                Assert.Empty(stderr.ToString());
                using var result = System.Text.Json.JsonDocument.Parse(stdout.ToString());
                Assert.Equal("Verified", result.RootElement.GetProperty("status").GetString());
                return result.RootElement.GetProperty("batchId").GetString()!;
            }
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
