using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class IsolatedDriveTheoryAttribute : TheoryAttribute
{
    public IsolatedDriveTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT")))
            Skip = "Requires an explicitly configured isolated rclone Drive root.";
    }
}

[Collection("Isolated Drive")]
public sealed class DriveInterruptionTests
{
    private const string Member = "synthetic.bin";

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
                Assert.Equal(batchId, Assert.Single(roots).Path);

            using var recoveryHandler = new WriteObserver(scope);
            using var recoveryRelay = new RcloneUploadRelay(endpoint, user, password, scope, source.FullName, recoveryHandler);
            var result = RecoverCycle(task, recoveryRelay, statePath, batchId, applyWrite);
            Assert.DoesNotContain(recoveryHandler.Writes, path => path.EndsWith("/" + interruptedFile, StringComparison.Ordinal));
            Assert.Equal(applyWrite ? 1 : 0, result.PublishedFiles);
            Assert.Equal(applyWrite && interruptedFile == Member ? 1 : 0, recoveryHandler.Writes.Count);
            if (applyWrite)
            {
                var current = Assert.Single(await remote.ListPublicationAsync("", false, default));
                Assert.Equal(roots[0].ID, current.ID);
                var entries = await remote.ListPublicationAsync(batchId, true, default);
                Assert.Single(entries, item => item.Path == Member && !item.IsDir);
                Assert.Single(entries, item => item.Path == BatchCompletion.Name && !item.IsDir);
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

    private sealed class WriteObserver(string scope, string? interruptedFile = null, bool applyWrite = true,
        CancellationTokenSource? interrupt = null)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        public List<string> Writes { get; } = [];
        public int Interruptions { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath != "/operations/copyfile" || request.Content is null)
                return await base.SendAsync(request, token);
            using var payload = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var destination = payload.RootElement.GetProperty("dstFs");
            if (destination.ValueKind != JsonValueKind.String || destination.GetString() != scope)
                return await base.SendAsync(request, token);

            var path = payload.RootElement.GetProperty("dstRemote").GetString()!;
            Writes.Add(path);
            if (interrupt is null || !path.EndsWith("/" + interruptedFile, StringComparison.Ordinal))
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
