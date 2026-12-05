using System.Diagnostics;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class StateTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();

    [Fact]
    public void State_ReopensWithOriginalIntentsAndDistinctOutcomes()
    {
        var upload = new WorkKey(WorkOperation.Upload, "Product-A", "", "photo.jpg");
        var landing = new WorkKey(WorkOperation.Landing, "Product-A", "batch", "photo.jpg");
        var cleanup = landing with { Operation = WorkOperation.Cleanup };
        var uncertain = upload with { RelativePath = "unknown.jpg" };
        using (var session = StateSession.TryOpen(directory.FullName)!)
        {
            Assert.Null(StateSession.TryOpen(directory.FullName));
            var store = session.Store;
            Assert.True(store.TryBegin(upload, "batch-1"));
            Assert.False(store.TryBegin(upload with { TaskId = "product-a" }, "batch-2"));
            Assert.True(store.TrySaveResult(upload, WorkStatus.Completed));
            Assert.False(store.TrySaveResult(upload, WorkStatus.NeedsReview));
            Assert.True(store.TryBegin(uncertain, "batch-1"));
            Assert.True(store.TrySaveResult(uncertain, WorkStatus.NeedsReview));
            Assert.False(store.TryBegin(cleanup, "remote object"));
            Assert.True(store.TryBegin(landing, "selected target"));
            Assert.False(store.TryBegin(cleanup, "remote object"));
            Assert.True(store.TrySaveResult(landing, WorkStatus.Skipped));
            Assert.True(store.TryBegin(cleanup, "remote object"));
        }

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        Assert.Equal(new WorkRecord(upload, "batch-1", WorkStatus.Completed), reopened.Store.Find(upload));
        Assert.Equal(WorkStatus.NeedsReview, reopened.Store.Find(uncertain)!.Status);
        Assert.Equal(WorkStatus.Skipped, reopened.Store.Find(landing)!.Status);
        Assert.Equal(WorkStatus.Pending, reopened.Store.Find(cleanup)!.Status);
        Assert.True(reopened.Store.TrySaveResult(cleanup, WorkStatus.Completed));
    }

    [Fact]
    public async Task Worker_BlocksSecondProcessAndReleasesLockAfterTermination()
    {
        using var holder = Start(directory.FullName, "--hold");
        try
        {
            Assert.Equal("State ready.", await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            var otherDirectory = directory.CreateSubdirectory("other");
            using var contender = Start(otherDirectory.FullName);
            await contender.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(3, contender.ExitCode);
            Assert.Contains("worker is running", await contender.StandardError.ReadToEndAsync());
            Assert.False(File.Exists(Path.Combine(otherDirectory.FullName, "relay.sqlite")));
        }
        finally
        {
            if (!holder.HasExited)
                holder.Kill();
            await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }

        using var restarted = Start(directory.FullName);
        await restarted.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, restarted.ExitCode);
    }

    [Fact]
    public void State_RejectsCorruptDatabaseAndPreservesIt()
    {
        var file = Path.Combine(directory.FullName, "relay.sqlite");
        File.WriteAllText(file, "invalid database");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["state-check", directory.FullName], output, error));
        Assert.Empty(output.ToString());
        Assert.Contains("State unavailable", error.ToString());
        Assert.Equal("invalid database", File.ReadAllText(file));
    }

    [Fact]
    public async Task Publication_RecoversSavedManifestAfterLostResponseAndReopen()
    {
        var hash = new string('a', 64);
        const string batch = "202612060001";
        var relay = new PublicationRelay(batch, hash);
        var reconciler = new PublicationReconciler(relay);

        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            var journal = new PublicationJournal(initial.Store, reconciler, "drive:relay/a");
            Assert.True(journal.TryPrepare("Product-A", batch, "original-id", [new("photo.jpg", 42, hash)]));
            Assert.False(journal.TryPrepare("product-a", batch, "different-id", [new("photo.jpg", 1, hash)]));
        }

        // The rename has taken effect while the application has no saved result.
        using (var restarted = StateSession.TryOpen(directory.FullName)!)
        {
            var wrongScope = new PublicationJournal(restarted.Store, reconciler, "drive:relay/b");
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrongScope.RecoverAsync("product-a", batch, default));
            Assert.Equal(0, relay.Reads);

            var journal = new PublicationJournal(restarted.Store, reconciler, "drive:relay/a");
            relay.FailRead = true;
            await Assert.ThrowsAsync<RcException>(() => journal.RecoverAsync("product-a", batch, default));
            Assert.Equal(WorkStatus.Pending, restarted.Store.Find(new(WorkOperation.Publication, "product-a", batch, ""))!.Status);
            relay.FailRead = false;
            Assert.Equal(PublicationObservation.Published, await journal.RecoverAsync("product-a", batch, default));
        }

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        var recovered = new PublicationJournal(reopened.Store, reconciler, "drive:relay/a");
        var reads = relay.Reads;
        Assert.Equal(PublicationObservation.Published, await recovered.RecoverAsync("Product-A", batch, default));
        Assert.Equal(reads, relay.Reads);
    }

    [Fact]
    public void UploadBatch_RecoversOriginalMembershipAndReservesDistinctIds()
    {
        var root = directory.CreateSubdirectory("photos");
        var nested = root.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(nested.FullName, "first.jpg"), "synthetic");
        var task = new ScanTask { TaskId = "Product-A", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        var clock = new BatchClock();
        string batchId;
        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            var first = Assert.IsType<UploadBatchPlan>(new UploadBatchPlanner(initial.Store, clock).Plan(task));
            batchId = first.BatchId;
            Assert.Equal(new[] { "nested/first.jpg" }, first.Members);
            Assert.Equal(batchId, initial.Store.Find(new(WorkOperation.Upload, task.TaskId, "", "nested/first.jpg"))!.Intent);
        }

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        task.TaskId = "product-a";
        var planner = new UploadBatchPlanner(reopened.Store, clock);
        Assert.Null(planner.Plan(task));
        File.WriteAllText(Path.Combine(root.FullName, "new.jpg"), "synthetic");
        var second = Assert.IsType<UploadBatchPlan>(planner.Plan(task));
        Assert.NotEqual(batchId, second.BatchId);
        Assert.Equal(new[] { "new.jpg" }, second.Members);
        var batches = reopened.Store.PendingUploadBatches(task.TaskId);
        Assert.Equal(new[] { batchId, second.BatchId }, batches.Select(batch => batch.BatchId));
        Assert.Equal(new[] { "nested/first.jpg" }, reopened.Store.FindUploadBatch(task.TaskId, batchId)!.Members);
        Assert.Equal(task.DriveFolder, batches[0].DriveFolder);
        Assert.Equal(root.FullName, batches[0].SourceRoot);
    }

    [Fact]
    public void UploadBatch_RollsBackPartialAssignmentsWhenPlanningFails()
    {
        using var state = StateSession.TryOpen(directory.FullName)!;
        Assert.Throws<ArgumentException>(() => state.Store.PlanUploadBatch("task", "source", "drive:relay/a",
            DateTimeOffset.UnixEpoch, ["eligible.jpg", ""]));
        Assert.Null(state.Store.Find(new(WorkOperation.Upload, "task", "", "eligible.jpg")));
        Assert.Empty(state.Store.PendingUploadBatches("task"));
    }

    private sealed class BatchClock : TimeProvider
    {
        private readonly DateTimeOffset now = DateTimeOffset.UtcNow.AddDays(1);
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class PublicationRelay(string batch, string hash) : IRelayFiles
    {
        public int Reads { get; private set; }
        public bool FailRead { get; set; }

        public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken)
        {
            Reads++;
            if (FailRead)
                throw new RcException("operations/list", RcFailure.Unavailable);
            IReadOnlyList<RcItem> items = recurse
                ? [new("photo.jpg", 42, false, "file-id", new() { ["sha256"] = hash })]
                : [new(batch + "_done", -1, true, "original-id", null)];
            return Task.FromResult(items);
        }

        public Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Process Start(string stateDirectory, params string[] extra)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { typeof(Program).Assembly.Location, "state-check", stateDirectory }.Concat(extra))
            start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    public void Dispose() => directory.Delete(recursive: true);
}
