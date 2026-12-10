using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace FactoryFileRelay.Tests;

public sealed class IsolatedDriveTheoryAttribute : TheoryAttribute
{
    public IsolatedDriveTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT")))
            Skip = "Requires an explicitly configured isolated rclone Drive root.";
    }
}

public sealed class IsolatedRcloneProcessFactAttribute : FactAttribute
{
    public IsolatedRcloneProcessFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_RCLONE_EXE")))
            Skip = "Requires an isolated Drive root and an explicit rclone binary.";
    }
}

[Collection("Isolated Drive")]
public sealed class DriveInterruptionTests(ITestOutputHelper output)
{
    private const string Member = "synthetic.bin";

    [IsolatedRcloneProcessFact]
    public async Task StoppingDedicatedRcloneDuringDownloadPreservesUnverifiedStaging()
    {
        const int size = 8 * 1024 * 1024;
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var container = "ffr-rc-download-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        var fixture = Directory.CreateTempSubdirectory("ffr-rc-download-");
        var source = fixture.CreateSubdirectory("source").FullName;
        var incoming = fixture.CreateSubdirectory("incoming").FullName;
        var uploadState = fixture.CreateSubdirectory("upload-state").FullName;
        var receiveState = fixture.CreateSubdirectory("receive-state").FullName;
        const string receiveTask = "interrupted-receive";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var server = new DedicatedRc(Required("FFR_DRIVE_TEST_RCLONE_EXE"));
        using var remote = new RcloneRc(server.Endpoint, server.User, server.Password, scope);
        var created = false;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(source, Member), RandomBytes(size), token);
            await server.StartAsync("off", token);
            await server.CallAsync("operations/mkdir", new { fs = root, remote = container }, token);
            created = true;
            var task = new ScanTask { TaskId = "fixture-upload", SourceRoot = source, DriveFolder = scope, WaitMinutes = 0 };
            string batchId;
            using (var upload = new RcloneUploadRelay(server.Endpoint, server.User, server.Password, scope, source))
            using (var state = StateSession.TryOpen(uploadState)!)
            {
                var seeded = RunUpload(state.Store, upload, task, token);
                Assert.Equal(1, seeded.PublishedFiles);
                batchId = Assert.Single(seeded.Batches).BatchId;
            }
            await server.CallAsync("core/bwlimit", new { rate = "256k" }, token);

            using (var relay = new RcloneDownloadRelay(server.Endpoint, server.User, server.Password, scope, incoming))
            {
                var active = Task.Run(() => RunReceive(receiveState, relay, receiveTask, token), token);
                try
                {
                    var transferred = await server.WaitForPartialTransferAsync(size, active, token);
                    output.WriteLine($"Stopped rclone during download after RC reported {transferred} of {size} bytes.");
                    await server.StopAsync();
                }
                catch (InvalidOperationException ex) when (active.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("Download did not reach active transfer: " +
                        JsonSerializer.Serialize(await active), ex);
                }
                finally
                {
                    if (!active.IsCompleted)
                        await server.StopAsync();
                }
                var interrupted = await active.WaitAsync(token);
                Assert.Equal(DownloadStagingStatus.OutcomeUnknown, Assert.Single(interrupted.Files).Landing!.StagingStatus);
            }

            await server.StartAsync("off", token);
            var landingKey = new WorkKey(WorkOperation.Landing, receiveTask, batchId, Member);
            var before = ReadPendingLanding(receiveState, landingKey);
            var partials = Directory.EnumerateFiles(incoming).ToArray();
            using var observer = new WriteObserver(scope, observeDownloads: true);
            using var recovery = new RcloneDownloadRelay(server.Endpoint, server.User, server.Password, scope, incoming,
                handler: observer);
            var recovered = RunReceive(receiveState, recovery, receiveTask, token);
            var recoveredFile = Assert.Single(recovered.Files);
            Assert.Equal(batchId, recoveredFile.BatchId);
            Assert.Equal(DownloadLandingStatus.StagingBlocked, recoveredFile.Landing!.Status);
            Assert.Contains(recoveredFile.Landing.StagingStatus,
                new DownloadStagingStatus?[] { DownloadStagingStatus.OutcomeUnknown, DownloadStagingStatus.IntegrityFailed });
            Assert.Equal(before, ReadPendingLanding(receiveState, landingKey));
            Assert.Empty(observer.Writes);
            Assert.Empty(recovered.AwaitingCleanup);
            Assert.False(File.Exists(Path.Combine(incoming, Member)));
            Assert.Equal(partials.Order(StringComparer.Ordinal), Directory.EnumerateFiles(incoming).Order(StringComparer.Ordinal));
            var remoteEntries = await remote.ListPublicationAsync(batchId, true, token);
            Assert.Single(remoteEntries, item => item.Path == Member && item.Size == size);
            Assert.Contains(await remote.ListPublicationAsync("", false, token),
                item => !item.IsDir && item.Path == batchId + ".txt");
            output.WriteLine($"Local temporary artifacts preserved: {partials.Length}.");

            var yaml = Path.Combine(fixture.FullName, "receive.yaml");
            await File.WriteAllTextAsync(yaml, $"""
                rcEndpoint: {server.Endpoint.AbsoluteUri}
                stateDirectory: receive-state
                tasks:
                  - taskId: {receiveTask}
                    destinationRoot: incoming
                    driveFolder: "{scope}"
                """, token);
            using var status = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["download-status", yaml, receiveTask, "--show-paths"], status, TextWriter.Null));
            using (var snapshot = JsonDocument.Parse(status.ToString()))
            {
                var member = Assert.Single(snapshot.RootElement.GetProperty("members").EnumerateArray());
                Assert.Equal(batchId, member.GetProperty("batchId").GetString());
                Assert.Equal(Member, member.GetProperty("relativePath").GetString());
                Assert.True(member.GetProperty("canRequestRetry").GetBoolean());
            }
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["FFR_RC_USER"] = server.User;
            start.Environment["FFR_RC_PASSWORD"] = server.Password;
            foreach (var argument in new[] { typeof(Program).Assembly.Location, "download-retry", yaml, receiveTask, batchId, Member })
                start.ArgumentList.Add(argument);
            using (var retry = Process.Start(start)!)
            {
                try
                {
                    var stdout = retry.StandardOutput.ReadToEndAsync(token);
                    var stderr = retry.StandardError.ReadToEndAsync(token);
                    await retry.WaitForExitAsync(token);
                    var text = await stdout;
                    Assert.True(retry.ExitCode == 0, $"Download retry exited with {retry.ExitCode}: {await stderr} {text}");
                    using var summary = JsonDocument.Parse(text);
                    Assert.Equal("Delivered", summary.RootElement.GetProperty("status").GetString());
                }
                finally
                {
                    if (!retry.HasExited)
                    {
                        retry.Kill();
                        await retry.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }

            Assert.All(partials, path => Assert.True(File.Exists(path)));
            await using var original = File.OpenRead(Path.Combine(source, Member));
            await using var final = File.OpenRead(Path.Combine(incoming, Member));
            Assert.Equal(await System.Security.Cryptography.SHA256.HashDataAsync(original, token),
                await System.Security.Cryptography.SHA256.HashDataAsync(final, token));
            status.GetStringBuilder().Clear();
            Assert.Equal(0, CliApplication.Run(["download-status", yaml, receiveTask], status, TextWriter.Null));
            using (var snapshot = JsonDocument.Parse(status.ToString()))
                Assert.Empty(snapshot.RootElement.GetProperty("members").EnumerateArray());
            using var completed = StateSession.TryOpen(receiveState)!;
            var record = completed.Store.Find(landingKey)!;
            Assert.Equal(WorkStatus.Completed, record.Status);
            Assert.NotEqual(before.Intent, record.Intent);
            Assert.Null(completed.Store.Find(landingKey with { Operation = WorkOperation.Cleanup }));
        }
        finally
        {
            try
            {
                if (created)
                    await RemoveFixtureAsync(server, remote, root, container);
            }
            finally
            {
                fixture.Delete(recursive: true);
            }
        }
    }

    [IsolatedRcloneProcessFact]
    public async Task StoppingDedicatedRcloneDuringUploadLeavesUnconfirmedBatchForReadOnlyRecovery()
    {
        const int size = 8 * 1024 * 1024;
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var container = "ffr-rc-restart-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        var fixture = Directory.CreateTempSubdirectory("ffr-rc-restart-");
        var source = fixture.CreateSubdirectory("source");
        var statePath = fixture.CreateSubdirectory("state").FullName;
        var filePath = Path.Combine(source.FullName, Member);
        var task = new ScanTask { TaskId = "rc-restart", SourceRoot = source.FullName, DriveFolder = scope, WaitMinutes = 0 };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var server = new DedicatedRc(Required("FFR_DRIVE_TEST_RCLONE_EXE"));
        using var remote = new RcloneRc(server.Endpoint, server.User, server.Password, scope);
        var created = false;
        try
        {
            await File.WriteAllBytesAsync(filePath, RandomBytes(size), token);
            await server.StartAsync("256k", token);
            await CallAsync("operations/mkdir", container, token);
            created = true;
            using (var relay = new RcloneUploadRelay(server.Endpoint, server.User, server.Password, scope, source.FullName))
            {
                // StateSession stays on its owning thread while this test polls the separate RC process.
                var active = Task.Run(() =>
                {
                    using var state = StateSession.TryOpen(statePath)!;
                    return new UploadCycle(state.Store, relay, TimeProvider.System).RunAsync(task, token).GetAwaiter().GetResult();
                }, token);
                try
                {
                    var transferred = await server.WaitForPartialTransferAsync(size, active, token);
                    output.WriteLine($"Stopped rclone after RC reported {transferred} of {size} bytes.");
                    await server.StopAsync();
                }
                finally
                {
                    if (!active.IsCompleted)
                        await server.StopAsync();
                    var interrupted = await active.WaitAsync(token);
                    Assert.Equal(UploadTransferStatus.OutcomeUnknown, Assert.Single(interrupted.Batches).Publication!.Transfer!.Status);
                }
            }

            await server.StartAsync("off", token);
            using var observer = new WriteObserver(scope);
            using var recoveredRelay = new RcloneUploadRelay(server.Endpoint, server.User, server.Password, scope,
                source.FullName, observer);
            using (var state = StateSession.TryOpen(statePath)!)
            {
                var pending = Assert.Single(state.Store.PendingUploadBatches(task.TaskId));
                var key = new WorkKey(WorkOperation.UploadTransfer, task.TaskId, pending.BatchId, Member);
                Assert.Equal(WorkStatus.Pending, state.Store.Find(key)?.Status);
                var recovered = new UploadCycle(state.Store, recoveredRelay, TimeProvider.System)
                    .RunAsync(task, token).GetAwaiter().GetResult();
                var batch = Assert.Single(recovered.Batches);
                Assert.Equal(pending.BatchId, batch.BatchId);
                Assert.True(batch.Resumed);
                Assert.Contains(batch.Publication!.Transfer!.Status,
                    new[] { UploadTransferStatus.OutcomeUnknown, UploadTransferStatus.IntegrityFailed });
                Assert.Null(state.Store.Find(key with { Operation = WorkOperation.Publication, RelativePath = "" }));
            }
            Assert.Empty(observer.Writes);
            Assert.True(File.Exists(filePath));
            var finalEntries = await remote.ListPublicationAsync("", true, token);
            Assert.DoesNotContain(finalEntries, item => item.Path.EndsWith(".txt", StringComparison.Ordinal));
            output.WriteLine($"Visible remote payload files: {finalEntries.Count(item => !item.IsDir)}.");
        }
        finally
        {
            try
            {
                if (created)
                    await RemoveFixtureAsync(server, remote, root, container);
            }
            finally
            {
                fixture.Delete(recursive: true);
            }
        }

        async Task CallAsync(string operation, string path, CancellationToken cancellationToken)
        {
            using var response = await server.Client.PostAsJsonAsync(operation, new { fs = root, remote = path }, cancellationToken);
            Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
        }
    }

    private static byte[] RandomBytes(int length) =>
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);

    private static UploadCycleResult RunUpload(WorkStore store, RcloneUploadRelay relay, ScanTask task, CancellationToken token) =>
        new UploadCycle(store, relay, TimeProvider.System).RunAsync(task, token).GetAwaiter().GetResult();

    private static DownloadCycleResult RunReceive(string statePath, RcloneDownloadRelay relay, string taskId, CancellationToken token)
    {
        using var state = StateSession.TryOpen(statePath)!;
        return new DownloadCycle(state.Store, relay, baseFolderManifest: true).RunAsync(taskId, DownloadCollisionPolicy.Rename, token)
            .GetAwaiter().GetResult();
    }

    private static WorkRecord ReadPendingLanding(string statePath, WorkKey key)
    {
        using var state = StateSession.TryOpen(statePath)!;
        var record = state.Store.Find(key);
        Assert.NotNull(record);
        Assert.Equal(WorkStatus.Pending, record.Status);
        Assert.Null(state.Store.Find(key with { Operation = WorkOperation.LandingRename }));
        Assert.Null(state.Store.Find(key with { Operation = WorkOperation.Cleanup }));
        return record;
    }

    private static async Task RemoveFixtureAsync(DedicatedRc server, RcloneRc remote, string root, string container)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        if (!server.Running)
            await server.StartAsync("off", token);
        var entries = await remote.ListPublicationAsync("", true, token);
        foreach (var file in entries.Where(item => !item.IsDir))
            await server.CallAsync("operations/deletefile", new { fs = root, remote = $"{container}/{file.Path}" }, token);
        foreach (var folder in entries.Where(item => item.IsDir).OrderByDescending(item => item.Path.Length))
            await server.CallAsync("operations/rmdir", new { fs = root, remote = $"{container}/{folder.Path}" }, token);
        await server.CallAsync("operations/rmdir", new { fs = root, remote = container }, token);
    }

    private sealed class DedicatedRc : IAsyncDisposable
    {
        private readonly string executable;
        private Process? process;

        public DedicatedRc(string executable)
        {
            if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
                throw new ArgumentException("Specify an absolute rclone executable path.", nameof(executable));
            this.executable = executable;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                BaseAddress = Endpoint,
                Timeout = TimeSpan.FromSeconds(15),
            };
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}")));
        }

        public Uri Endpoint { get; }
        public string User { get; } = "isolated-process-stop";
        public string Password { get; } = Guid.NewGuid().ToString("N");
        public HttpClient Client { get; }
        public bool Running => process is not null && !process.HasExited;

        public async Task CallAsync(string operation, object payload, CancellationToken token)
        {
            using var response = await Client.PostAsJsonAsync(operation, payload, token);
            Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
        }

        public async Task StartAsync(string limit, CancellationToken token)
        {
            if (process is not null)
                throw new InvalidOperationException("Stop the dedicated rclone process before starting it.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "rcd", "--rc-addr", Endpoint.Authority, "--bwlimit", limit })
                start.ArgumentList.Add(arg);
            start.Environment["RCLONE_RC_USER"] = User;
            start.Environment["RCLONE_RC_PASS"] = Password;
            process = Process.Start(start)!;
            while (Running)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var response = await Client.PostAsJsonAsync("core/pid", new { }, token);
                    if (response.IsSuccessStatusCode)
                    {
                        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                        Assert.Equal(process.Id, body.RootElement.GetProperty("pid").GetInt32());
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                    // Listener is still starting.
                }
                await Task.Delay(100, token);
            }
            throw new InvalidOperationException("Dedicated rclone process exited before becoming ready.");
        }

        public async Task<long> WaitForPartialTransferAsync(int size, Task upload, CancellationToken token)
        {
            while (!upload.IsCompleted)
            {
                using var response = await Client.PostAsJsonAsync("core/stats", new { }, token);
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (body.RootElement.TryGetProperty("transferring", out var transfers))
                {
                    foreach (var transfer in transfers.EnumerateArray())
                    {
                        if (transfer.TryGetProperty("bytes", out var count) && count.TryGetInt64(out var bytes) &&
                            bytes > 0 && bytes < size && transfer.TryGetProperty("size", out var total) &&
                            total.TryGetInt32(out var reportedSize) && reportedSize == size)
                            return bytes;
                    }
                }
                await Task.Delay(100, token);
            }
            throw new InvalidOperationException("Upload ended before partial progress could be observed.");
        }

        public async Task StopAsync()
        {
            if (process is null)
                return;
            using (process)
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            process = null;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Client.Dispose();
        }
    }

    [IsolatedDriveTheory]
    [InlineData(Member, true)]
    [InlineData(BatchCompletion.Name, true)]
    [InlineData(Member, false)]
    public async Task InterruptedRcWriteUsesSavedIntentAcrossRestart(string interruptedFile, bool applyWrite)
    {
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        var container = "ffr-interruption-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        var fixture = Directory.CreateTempSubdirectory("ffr-interruption-");
        var source = fixture.CreateSubdirectory("source");
        var statePath = fixture.CreateSubdirectory("state").FullName;
        var filename = Path.Combine(source.FullName, Member);
        var task = new ScanTask { TaskId = "interrupted-upload", SourceRoot = source.FullName, DriveFolder = scope, WaitMinutes = 0 };
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        using var remote = new RcloneRc(endpoint, user, password, scope);
        var created = false;
        try
        {
            await File.WriteAllTextAsync(filename, "isolated interruption fixture");
            await CallAsync("operations/mkdir", container);
            created = true;
            using var interrupted = new CancellationTokenSource();
            using var firstHandler = new WriteObserver(scope, interruptedFile, applyWrite, interrupted);
            using var firstRelay = new RcloneUploadRelay(endpoint, user, password, scope, source.FullName, firstHandler);
            var batchId = InterruptCycle(task, firstRelay, statePath, interrupted.Token, interruptedFile);
            Assert.Equal(1, firstHandler.Interruptions);
            Assert.True(File.Exists(filename));

            var roots = await remote.ListPublicationAsync("", false, default);
            if (!applyWrite)
                Assert.Empty(roots);
            else
                Assert.Equal(batchId, Assert.Single(roots, item => item.IsDir).Path);

            using var recoveryHandler = new WriteObserver(scope);
            using var recoveryRelay = new RcloneUploadRelay(endpoint, user, password, scope, source.FullName, recoveryHandler);
            var result = RecoverCycle(task, recoveryRelay, statePath, batchId, applyWrite);
            Assert.DoesNotContain(recoveryHandler.Writes, path => IsInterruptedPath(path, interruptedFile));
            Assert.Equal(applyWrite ? 1 : 0, result.PublishedFiles);
            Assert.Equal(applyWrite && interruptedFile == Member ? 1 : 0, recoveryHandler.Writes.Count);
            if (applyWrite)
            {
                var current = await remote.ListPublicationAsync("", false, default);
                Assert.Equal(Assert.Single(roots, item => item.IsDir).ID, Assert.Single(current, item => item.IsDir).ID);
                Assert.Single(current, item => item.Path == batchId + ".txt" && !item.IsDir);
                var entries = await remote.ListPublicationAsync(batchId, true, default);
                Assert.Single(entries, item => item.Path == Member && !item.IsDir);
            }
            Assert.True(File.Exists(filename));
        }
        finally
        {
            try
            {
                if (created)
                {
                    var entries = await remote.ListPublicationAsync("", true, default);
                    foreach (var file in entries.Where(item => !item.IsDir))
                        await CallAsync("operations/deletefile", $"{container}/{file.Path}");
                    foreach (var folder in entries.Where(item => item.IsDir).OrderByDescending(item => item.Path.Length))
                        await CallAsync("operations/rmdir", $"{container}/{folder.Path}");
                    await CallAsync("operations/rmdir", container);
                }
            }
            finally
            {
                fixture.Delete(recursive: true);
            }
        }

        async Task CallAsync(string operation, string path)
        {
            using var response = await http.PostAsJsonAsync(operation, new { fs = root, remote = path });
            Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
        }
    }

    private static string InterruptCycle(ScanTask task, RcloneUploadRelay relay, string statePath, CancellationToken stop,
        string interruptedFile)
    {
        using var state = StateSession.TryOpen(statePath)!;
        var result = new UploadCycle(state.Store, relay, TimeProvider.System).RunAsync(task, stop).GetAwaiter().GetResult();
        Assert.True(stop.IsCancellationRequested);
        var publication = Assert.Single(result.Batches).Publication!;
        if (interruptedFile == Member)
        {
            Assert.Equal(BatchPublicationStatus.BlockedByTransfer, publication.Status);
            Assert.Equal(UploadTransferStatus.OutcomeUnknown, publication.Transfer!.Status);
        }
        else
        {
            Assert.Equal(BatchPublicationStatus.NeedsReview, publication.Status);
        }
        var batch = Assert.Single(state.Store.PendingUploadBatches(task.TaskId));
        var operation = interruptedFile == Member ? WorkOperation.UploadTransfer : WorkOperation.Publication;
        var path = interruptedFile == Member ? Member : "";
        Assert.Equal(WorkStatus.Pending, state.Store.Find(new(operation, task.TaskId, batch.BatchId, path))?.Status);
        return batch.BatchId;
    }

    private static UploadCycleResult RecoverCycle(ScanTask task, RcloneUploadRelay relay, string statePath, string batchId,
        bool published)
    {
        using var state = StateSession.TryOpen(statePath)!;
        var result = new UploadCycle(state.Store, relay, TimeProvider.System).RunAsync(task, default).GetAwaiter().GetResult();
        var batch = Assert.Single(result.Batches);
        Assert.Equal(batchId, batch.BatchId);
        Assert.True(batch.Resumed);
        Assert.Equal(published ? WorkStatus.Completed : WorkStatus.Pending,
            state.Store.Find(new(WorkOperation.UploadBatch, task.TaskId, batchId, ""))?.Status);
        return result;
    }

    private static bool IsInterruptedPath(string path, string? member) => member == BatchCompletion.Name
        ? path.EndsWith(".txt", StringComparison.Ordinal) && !path.Contains('/')
        : path.EndsWith("/" + member, StringComparison.Ordinal);

    private sealed class WriteObserver(string scope, string? interruptedFile = null, bool applyWrite = true,
        CancellationTokenSource? interrupt = null, bool observeDownloads = false)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        public List<string> Writes { get; } = [];
        public int Interruptions { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath != "/operations/copyfile" || request.Content is null)
                return await base.SendAsync(request, token);
            using var payload = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var scopedRemote = payload.RootElement.GetProperty(observeDownloads ? "srcFs" : "dstFs");
            if (scopedRemote.ValueKind != JsonValueKind.String || scopedRemote.GetString() != scope)
                return await base.SendAsync(request, token);
            if (observeDownloads && !payload.RootElement.GetProperty("srcRemote").GetString()!
                    .EndsWith("/" + Member, StringComparison.Ordinal))
                return await base.SendAsync(request, token);

            var path = payload.RootElement.GetProperty("dstRemote").GetString()!;
            Writes.Add(path);
            if (interrupt is null || !IsInterruptedPath(path, interruptedFile))
                return await base.SendAsync(request, token);

            if (applyWrite)
            {
                using var response = await base.SendAsync(request, token);
                response.EnsureSuccessStatusCode();
            }
            Interruptions++;
            // The real upstream can apply the write while the caller loses its acknowledgement.
            interrupt.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Expected the caller's token to be cancelled.");
        }
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Missing test setting {name}.");
}
