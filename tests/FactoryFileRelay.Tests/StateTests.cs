using System.Diagnostics;
using System.Text.Json;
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

    [Theory]
    [InlineData("success", "Verified", 2)]
    [InlineData("changed", "SourceChanged", 2)]
    [InlineData("missing-hash", "IntegrityFailed", 2)]
    [InlineData("lost-copied", "OutcomeUnknown", 2)]
    [InlineData("lost-missing", "OutcomeUnknown", 2)]
    public void UploadTransfer_PreservesBatchAndRecoversWithoutRecopy(string scenario, string expected, int copies)
    {
        var root = directory.CreateSubdirectory("photos");
        var nested = root.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(root.FullName, "first.jpg"), "first");
        var second = Path.Combine(nested.FullName, "second.jpg");
        File.WriteAllText(second, "second");
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        var relay = new UploadRelay(root.FullName, scenario);
        string batchId;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var batch = new UploadBatchPlanner(state.Store, new BatchClock()).Plan(task)!;
            batchId = batch.BatchId;
            var result = VerifyUpload(state.Store, relay, task, batchId);
            Assert.Equal(expected, result.Status.ToString());
            Assert.Equal(scenario == "success" ? 2 : 0, result.Members.Count);
            Assert.Equal(copies, relay.Copies.Count);
            Assert.All(relay.Copies, path => Assert.StartsWith(batchId + "/", path));
            Assert.Equal(WorkStatus.Completed, state.Store.Find(new(WorkOperation.UploadTransfer, task.TaskId, batchId, "first.jpg"))!.Status);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        var resumed = VerifyUpload(restarted.Store, relay, task, batchId);
        Assert.Equal(scenario == "lost-copied" ? "Verified" : expected, resumed.Status.ToString());
        Assert.Equal(copies, relay.Copies.Count);
        Assert.True(File.Exists(second));
    }

    // Keep acquisition and release of the named mutex on the test thread.
    [Fact]
    public void UploadTransfer_RejectsRelayBoundToDifferentLocalRoot()
    {
        var source = directory.CreateSubdirectory("expected");
        var other = directory.CreateSubdirectory("other");
        File.WriteAllText(Path.Combine(source.FullName, "photo.jpg"), "fixture");
        var task = new ScanTask { TaskId = "product", SourceRoot = source.FullName, DriveFolder = "drive:relay/a" };
        var relay = new UploadRelay(other.FullName, "success");
        using var state = StateSession.TryOpen(directory.FullName)!;
        var batch = new UploadBatchPlanner(state.Store, new BatchClock()).Plan(task)!;
        Assert.Throws<InvalidOperationException>(() => VerifyUpload(state.Store, relay, task, batch.BatchId));
        Assert.Empty(relay.Copies);
        Assert.Null(state.Store.Find(new(WorkOperation.UploadTransfer, task.TaskId, batch.BatchId, "photo.jpg")));
    }

    private static UploadTransferResult VerifyUpload(WorkStore store, IUploadTransferRelay relay, ScanTask task, string batchId) =>
        new UploadBatchTransfer(store, relay).VerifyAsync(task, batchId, default).GetAwaiter().GetResult();

    [Theory]
    [InlineData("success", "Published", "Published", 1)]
    [InlineData("missing-hash", "BlockedByTransfer", "BlockedByTransfer", 0)]
    [InlineData("extra-file", "NeedsReview", "NeedsReview", 0)]
    [InlineData("rename-lost", "NeedsReview", "Published", 1)]
    [InlineData("rename-pending", "NeedsReview", "NeedsReview", 1)]
    public void UploadPublication_GatesRenameAndRecoversWithoutResending(string scenario, string first, string resumed, int renames)
    {
        var root = directory.CreateSubdirectory("publish");
        var nested = root.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(root.FullName, "first.jpg"), "first");
        var second = Path.Combine(nested.FullName, "second.jpg");
        File.WriteAllText(second, "second");
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        var relay = new UploadRelay(root.FullName, scenario);
        string batchId;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            batchId = new UploadBatchPlanner(state.Store, new BatchClock()).Plan(task)!.BatchId;
            relay.BeforeRename = () => Assert.Equal(WorkStatus.Pending,
                state.Store.Find(new(WorkOperation.Publication, task.TaskId, batchId, ""))!.Status);
            Assert.Equal(first, Publish(state.Store, relay, task, batchId).Status.ToString());
            Assert.Equal(renames, relay.Renames);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        Assert.Equal(resumed, Publish(restarted.Store, relay, task, batchId).Status.ToString());
        Assert.Equal(renames, relay.Renames);
        Assert.Equal(2, relay.Copies.Count);
        Assert.Equal(resumed == "Published" ? 0 : 1, restarted.Store.PendingUploadBatches(task.TaskId).Count);
        Assert.Equal("second", File.ReadAllText(second));
    }

    [Theory]
    [InlineData("unchanged", "Eligible")]
    [InlineData("changed", "SourceChangedOrMissing")]
    [InlineData("missing", "SourceChangedOrMissing")]
    [InlineData("rename-pending", "AwaitingPublication")]
    public void CleanupAssessment_RequiresPublicationAndUnchangedSource(string scenario, string expected)
    {
        var root = directory.CreateSubdirectory("cleanup-photos");
        var path = Path.Combine(root.FullName, "photo.jpg");
        File.WriteAllText(path, "original");
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        string batchId;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            batchId = new UploadBatchPlanner(state.Store, new BatchClock()).Plan(task)!.BatchId;
            var relay = new UploadRelay(root.FullName, scenario);
            Assert.Equal(scenario == "rename-pending" ? BatchPublicationStatus.NeedsReview : BatchPublicationStatus.Published,
                Publish(state.Store, relay, task, batchId).Status);
        }

        if (scenario == "changed")
        {
            var modified = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "modified");
            File.SetLastWriteTimeUtc(path, modified);
        }
        if (scenario == "missing")
            File.Delete(path);

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        var result = Assert.Single(AssessCleanup(reopened.Store, task, batchId));
        Assert.Equal("photo.jpg", result.RelativePath);
        Assert.Equal(expected, result.Status.ToString());
        Assert.Equal(scenario != "missing", File.Exists(path));
        task.DriveFolder = "drive:relay/other";
        Assert.Throws<InvalidOperationException>(() => AssessCleanup(reopened.Store, task, batchId));
    }

    private static IReadOnlyList<SourceCleanupAssessment> AssessCleanup(WorkStore store, ScanTask task, string batchId) =>
        new UploadSourceCleanupEligibility(store).AssessAsync(task, batchId, default).GetAwaiter().GetResult();

    [Theory]
    [InlineData("valid", "Verified", "Verified", 1)]
    [InlineData("bad-hash", "IntegrityFailed", "IntegrityFailed", 1)]
    [InlineData("remote-changed", "RemoteChanged", "RemoteChanged", 1)]
    [InlineData("lost-complete", "OutcomeUnknown", "Verified", 1)]
    [InlineData("lost-missing", "OutcomeUnknown", "OutcomeUnknown", 1)]
    [InlineData("missing-checksum", "UnverifiableSource", "UnverifiableSource", 0)]
    public void DownloadStaging_VerifiesTemporaryDataAndNeverMarksDelivered(string scenario, string first, string resumed, int copies)
    {
        var root = directory.CreateSubdirectory("incoming");
        var relay = new DownloadRelay(root.FullName, scenario);
        var fingerprint = new FileFingerprint(3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD");
        var candidate = new DownloadCandidate("nested/photo.jpg", "file-id",
            scenario == "missing-checksum" ? null : fingerprint,
            scenario == "missing-checksum" ? IntegrityResult.Sha256Unavailable : IntegrityResult.Match);
        var batch = new DownloadBatchPlan("123", "batch-id", [candidate]);
        var key = new WorkKey(WorkOperation.Landing, "receive", batch.BatchId, candidate.RelativePath);
        string? saved;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            relay.BeforeCopy = () => Assert.Equal(WorkStatus.Pending, state.Store.Find(key)!.Status);
            Assert.Equal(first, Stage(state.Store, relay, batch, candidate).Status.ToString());
            saved = state.Store.Find(key)?.Intent;
            Assert.Equal(copies, relay.Copies);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        var result = Stage(restarted.Store, relay, batch, candidate);
        Assert.Equal(resumed, result.Status.ToString());
        Assert.Equal(copies, relay.Copies);
        Assert.Equal(saved, restarted.Store.Find(key)?.Intent);
        Assert.Equal(copies == 0 ? (WorkStatus?)null : WorkStatus.Pending, restarted.Store.Find(key)?.Status);
        Assert.False(File.Exists(Path.Combine(root.FullName, "nested", "photo.jpg")));
        if (result.Status == DownloadStagingStatus.Verified)
        {
            Assert.EndsWith(".tmp", result.TemporaryPath);
            Assert.Equal("abc", File.ReadAllText(result.TemporaryPath!));
        }
        Assert.False(restarted.Store.TryBegin(key with { Operation = WorkOperation.Cleanup }, "remote object"));
    }

    [Theory]
    [InlineData("valid", false, false, "Delivered", 0)]
    [InlineData("bad-hash", false, false, "Delivered", 1)]
    [InlineData("lost-missing", false, false, "Delivered", 1)]
    [InlineData("bad-hash", true, false, "StagingBlocked", 0)]
    [InlineData("bad-hash", false, true, "NeedsReview", 0)]
    public void ExplicitDownloadRetryUsesFreshStagingOnlyWhenSafe(string initialScenario, bool remoteChanged,
        bool finalizationStarted, string expected, int retryCopies)
    {
        var root = directory.CreateSubdirectory("retry-incoming");
        var relay = new DownloadRelay(root.FullName, initialScenario);
        var candidate = new DownloadCandidate("nested/photo.jpg", "file-id",
            new FileFingerprint(3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"), IntegrityResult.Match);
        var batch = new DownloadBatchPlan("123", "batch-id", [candidate]);
        var key = new WorkKey(WorkOperation.Landing, "receive", batch.BatchId, candidate.RelativePath);
        string previous;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var staged = Stage(state.Store, relay, batch, candidate);
            Assert.Contains(staged.Status,
                new[] { DownloadStagingStatus.Verified, DownloadStagingStatus.OutcomeUnknown, DownloadStagingStatus.IntegrityFailed });
            previous = state.Store.Find(key)!.Intent;
            if (finalizationStarted)
                Assert.True(state.Store.TryBegin(key with { Operation = WorkOperation.LandingRename }, candidate.RelativePath));
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        var retryRelay = new DownloadRelay(root.FullName, remoteChanged ? "remote-replaced" : "valid");
        var task = new ReceiveTask { TaskId = key.TaskId, DestinationRoot = root.FullName, DriveFolder = relay.Scope };
        var result = RetryDownload(restarted.Store, retryRelay, task, key);
        Assert.Equal(expected, result.Status.ToString());
        Assert.Equal(retryCopies, retryRelay.Copies);
        var record = restarted.Store.Find(key)!;
        Assert.Equal(expected == "Delivered" ? WorkStatus.Completed : WorkStatus.Pending, record.Status);
        Assert.Equal(retryCopies == 0, previous == record.Intent);
        if (initialScenario == "bad-hash")
        {
            var old = System.Text.Json.JsonSerializer.Deserialize<LandingIntent>(previous)!;
            Assert.Equal("xyz", File.ReadAllText(Path.Combine(root.FullName, old.TemporaryLocation)));
        }
    }

    private static DownloadLandingResult RetryDownload(WorkStore store, IDownloadStagingRelay relay, ReceiveTask task, WorkKey key) =>
        DownloadRetryCommand.RetryAsync(store, relay, task, key.BatchId, key.RelativePath, default).GetAwaiter().GetResult();

    [Theory]
    [InlineData("new", "Delivered", "nested/photo.jpg")]
    [InlineData("collision", "Delivered", "nested/photo (1).jpg")]
    [InlineData("moved-before-result", "Delivered", "nested/photo.jpg")]
    [InlineData("occupied-after-intent", "NeedsReview", null)]
    [InlineData("bad-hash", "StagingBlocked", null)]
    public void DownloadLanding_PreservesExistingFilesAndRecoversSavedDestination(string scenario, string expected,
        string? expectedPath)
    {
        var root = directory.CreateSubdirectory("landing");
        var nested = root.CreateSubdirectory("nested");
        var requested = Path.Combine(nested.FullName, "photo.jpg");
        var relay = new DownloadRelay(root.FullName, scenario);
        var candidate = new DownloadCandidate("nested/photo.jpg", "file-id",
            new FileFingerprint(3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"), IntegrityResult.Match);
        var batch = new DownloadBatchPlan("123", "batch-id", [candidate]);
        var key = new WorkKey(WorkOperation.Landing, "receive", batch.BatchId, candidate.RelativePath);

        if (scenario is "moved-before-result" or "occupied-after-intent")
        {
            using var initial = StateSession.TryOpen(directory.FullName)!;
            var staged = Stage(initial.Store, relay, batch, candidate);
            Assert.Equal(DownloadStagingStatus.Verified, staged.Status);
            Assert.Equal(nested.FullName, Path.GetDirectoryName(staged.TemporaryPath));
            Assert.True(initial.Store.TryBegin(key with { Operation = WorkOperation.LandingRename }, candidate.RelativePath));
            if (scenario == "moved-before-result")
                File.Move(staged.TemporaryPath!, requested);
        }
        if (scenario is "collision" or "occupied-after-intent")
            File.WriteAllText(requested, "existing");

        using var state = StateSession.TryOpen(directory.FullName)!;
        var result = Land(state.Store, relay, batch, candidate);
        Assert.Equal(expected, result.Status.ToString());
        Assert.Equal(expectedPath, result.FinalRelativePath);
        Assert.Equal(1, relay.Copies);
        if (expectedPath is not null)
        {
            Assert.Equal("abc", File.ReadAllText(Path.Combine(root.FullName, expectedPath)));
            Assert.Equal(WorkStatus.Completed, state.Store.Find(key)!.Status);
            Assert.Equal(expectedPath, Land(state.Store, relay, batch, candidate).FinalRelativePath);
            Assert.True(state.Store.TryBegin(key with { Operation = WorkOperation.Cleanup }, "remote"));
        }
        else
        {
            Assert.Equal(WorkStatus.Pending, state.Store.Find(key)!.Status);
            Assert.False(state.Store.TryBegin(key with { Operation = WorkOperation.Cleanup }, "remote"));
        }
        if (scenario is "collision" or "occupied-after-intent")
            Assert.Equal("existing", File.ReadAllText(requested));
        if (scenario == "bad-hash")
            Assert.False(File.Exists(requested));
    }

    [Theory]
    [InlineData("no-hash", "Skipped", 0)]
    [InlineData("remote-replaced", "NeedsReview", 0)]
    [InlineData("directory-conflict", "NeedsReview", 0)]
    [InlineData("no-collision", "Delivered", 1)]
    public void DownloadSkip_PreservesExistingFileAndRequiresRemoteIdentity(string scenario, string expected, int copies)
    {
        var root = directory.CreateSubdirectory("skip");
        var nested = root.CreateSubdirectory("nested");
        var existing = Path.Combine(nested.FullName, "photo.jpg");
        if (scenario == "directory-conflict")
            Directory.CreateDirectory(existing);
        else if (scenario != "no-collision")
            File.WriteAllText(existing, "existing");

        var relay = new DownloadRelay(root.FullName, scenario);
        var fingerprint = scenario == "no-hash" ? null :
            new FileFingerprint(3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD");
        var candidate = new DownloadCandidate("nested/photo.jpg", "file-id", fingerprint,
            fingerprint is null ? IntegrityResult.Sha256Unavailable : IntegrityResult.Match);
        var batch = new DownloadBatchPlan("123", "batch-id", [candidate]);
        var key = new WorkKey(WorkOperation.Landing, "receive", batch.BatchId, candidate.RelativePath);
        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            Assert.Equal(expected, Land(initial.Store, relay, batch, candidate, DownloadCollisionPolicy.Skip).Status.ToString());
            Assert.Equal(copies, relay.Copies);
            if (scenario == "no-hash")
                Assert.Equal(WorkStatus.Skipped, initial.Store.Find(key)!.Status);
        }

        if (scenario is "remote-replaced" or "no-hash")
            Assert.Equal("existing", File.ReadAllText(existing));
        using var reopened = StateSession.TryOpen(directory.FullName)!;
        if (scenario == "no-hash")
        {
            File.Delete(existing);
            Assert.Equal(DownloadLandingStatus.Skipped, Land(reopened.Store, relay, batch, candidate).Status);
            Assert.False(File.Exists(existing));
        }
        Assert.Equal(copies, relay.Copies);
        Assert.Equal(expected is "Skipped" or "Delivered",
            reopened.Store.TryBegin(key with { Operation = WorkOperation.Cleanup }, "remote"));
    }

    [Theory]
    [InlineData("pending", "AwaitingLanding", "AwaitingLanding", 0)]
    [InlineData("delivered", "Completed", "Completed", 1)]
    [InlineData("skipped", "Completed", "Completed", 1)]
    [InlineData("lost-deleted", "NeedsReview", "Completed", 1)]
    [InlineData("lost-present", "NeedsReview", "NeedsReview", 1)]
    [InlineData("replaced", "NeedsReview", "NeedsReview", 0)]
    [InlineData("moved", "NeedsReview", "NeedsReview", 0)]
    [InlineData("replaced-after-delete", "NeedsReview", "NeedsReview", 1)]
    [InlineData("wrong-batch", "NeedsReview", "NeedsReview", 0)]
    public void RelayCleanup_UsesSavedIdentityAndDoesNotResendAfterRestart(string scenario, string first, string resumed, int deletes)
    {
        var landing = new WorkKey(WorkOperation.Landing, "receive", "123", "nested/photo.jpg");
        var cleanup = landing with { Operation = WorkOperation.Cleanup };
        var relay = new CleanupRelay(scenario);
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            if (scenario == "skipped")
            {
                var skip = new LandingSkipIntent(relay.Scope, directory.FullName, "batch-id", "file-id", landing.RelativePath);
                Assert.True(state.Store.TryRecordLandingSkip(landing, System.Text.Json.JsonSerializer.Serialize(skip)));
            }
            else
            {
                var intent = new LandingIntent(relay.Scope, directory.FullName, "batch-id", "file-id", landing.RelativePath,
                    "unused.tmp", new(3, new string('a', 64)));
                Assert.True(state.Store.TryBegin(landing, System.Text.Json.JsonSerializer.Serialize(intent)));
                if (scenario != "pending")
                    Assert.True(state.Store.TrySaveResult(landing, WorkStatus.Completed));
            }
            relay.BeforeDelete = () => Assert.Equal(WorkStatus.Pending, state.Store.Find(cleanup)!.Status);
            Assert.Equal(first, Clean(state.Store, relay, landing).ToString());
            Assert.Equal(deletes, relay.Deletes);
        }

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        Assert.Equal(resumed, Clean(reopened.Store, relay, landing).ToString());
        Assert.Equal(deletes, relay.Deletes);
        Assert.Equal(deletes == 0 ? (WorkStatus?)null : resumed == "Completed" ? WorkStatus.Completed : WorkStatus.Pending,
            reopened.Store.Find(cleanup)?.Status);
    }

    [Fact]
    public void RelayCleanupCanRetryAfterWriteWasDefinitivelyRejected()
    {
        var landing = new WorkKey(WorkOperation.Landing, "receive", "123", "nested/photo.jpg");
        var cleanup = landing with { Operation = WorkOperation.Cleanup };
        var relay = new CleanupRelay("skipped") { RejectWrite = true };
        using var state = StateSession.TryOpen(directory.FullName)!;
        var skip = new LandingSkipIntent(relay.Scope, directory.FullName, "batch-id", "file-id", landing.RelativePath);
        Assert.True(state.Store.TryRecordLandingSkip(landing, System.Text.Json.JsonSerializer.Serialize(skip)));
        Assert.Equal(RelayCleanupStatus.NeedsReview, Clean(state.Store, relay, landing));
        Assert.Null(state.Store.Find(cleanup));
        relay.RejectWrite = false;
        Assert.Equal(RelayCleanupStatus.Completed, Clean(state.Store, relay, landing));
        Assert.Equal(1, relay.Deletes);
    }

    [Fact]
    public void DownloadCycle_ContinuesAfterOneFileFailsAndRecoversPendingCleanupWithoutDiscovery()
    {
        var root = directory.CreateSubdirectory("cycle");
        var relay = new CycleRelay(root.FullName);
        var failed = new WorkKey(WorkOperation.Landing, "receive", "123", "first.jpg");
        var delivered = failed with { RelativePath = "second.jpg" };

        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var result = RunCycle(state.Store, relay);
            Assert.Null(result.DiscoveryFailure);
            Assert.Collection(result.Files,
                file =>
                {
                    Assert.Equal("first.jpg", file.RelativePath);
                    Assert.Equal(DownloadCycleFailure.Remote, file.Failure);
                    Assert.Equal(RcFailure.Unavailable, file.RemoteFailure);
                },
                file =>
                {
                    Assert.Equal("second.jpg", file.RelativePath);
                    Assert.Equal(DownloadLandingStatus.Delivered, file.Landing!.Status);
                });
            Assert.Equal("second-id", Assert.Single(result.AwaitingCleanup).ObjectId);
            Assert.Equal("abc", File.ReadAllText(Path.Combine(root.FullName, "second.jpg")));
            Assert.False(File.Exists(Path.Combine(root.FullName, "first.jpg")));
            Assert.Equal(WorkStatus.Pending, state.Store.Find(failed)!.Status);
            Assert.Equal(2, relay.Copies);
            Assert.Null(state.Store.Find(delivered with { Operation = WorkOperation.Cleanup }));
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        relay.FailDiscovery = true;
        var duringOutage = RunCycle(restarted.Store, relay);
        Assert.Empty(duringOutage.Files);
        Assert.Equal(DownloadCycleFailure.Remote, duringOutage.DiscoveryFailure);
        Assert.Equal(RcFailure.Unavailable, duringOutage.DiscoveryRemoteFailure);
        Assert.Equal("second-id", Assert.Single(duringOutage.AwaitingCleanup).ObjectId);
        Assert.Equal(2, relay.Copies);

        var cleanup = delivered with { Operation = WorkOperation.Cleanup };
        Assert.True(restarted.Store.TryBegin(cleanup, System.Text.Json.JsonSerializer.Serialize(Assert.Single(duringOutage.AwaitingCleanup))));
        Assert.Single(RunCycle(restarted.Store, relay).AwaitingCleanup);
        Assert.True(restarted.Store.TrySaveResult(cleanup, WorkStatus.Completed));
        Assert.Empty(RunCycle(restarted.Store, relay).AwaitingCleanup);
    }

    [Fact]
    public void DownloadOnce_ReportsPartialFailureWithoutLoggingPathsAndRespectsLock()
    {
        var incoming = directory.CreateSubdirectory("incoming");
        var stateDirectory = directory.CreateSubdirectory("state");
        var relay = new CycleRelay(incoming.FullName);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(4, DownloadOnceCommand.RunWithState(stateDirectory.FullName, output, error, store => RunCycle(store, relay)));
        Assert.Empty(error.ToString());
        using var document = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.Equal(1, document.RootElement.GetProperty("delivered").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("incomplete").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("awaitingCleanup").GetInt32());
        Assert.Equal(1, document.RootElement.GetProperty("reasons").GetProperty("Unavailable").GetInt32());
        Assert.DoesNotContain(".jpg", output.ToString());
        Assert.DoesNotContain(directory.FullName, output.ToString());

        using var locked = StateSession.TryOpen(stateDirectory.FullName)!;
        Assert.Equal(3, CliApplication.Run(["download-once", "http://127.0.0.1:5572", "drive:relay/a", "receive",
            incoming.FullName, stateDirectory.FullName], TextWriter.Null, error));
        Assert.Contains("worker is running", error.ToString());
        Assert.Equal(2, CliApplication.Run(["download-once", "http://127.0.0.1:5572", "drive:relay/a", "receive",
            directory.FullName, stateDirectory.FullName], TextWriter.Null, TextWriter.Null));
    }

    [Fact]
    public void ReceiveConfiguration_RunsIsolatedTasksWithOneLockAndSeparateSummaries()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "skip");
        var config = ReceiveConfiguration.Load(yaml);
        Assert.Equal(directory.CreateSubdirectory("incoming-b").FullName, config.Tasks[1].DestinationRoot);
        Assert.Equal(DownloadCollisionPolicy.Skip, config.Tasks[1].CollisionPolicy);
        using var output = new StringWriter();
        using var error = new StringWriter();
        WorkStore? shared = null;
        var order = new List<string>();
        Assert.Equal(4, DownloadOnceCommand.RunTasksWithState(config, output, error, (store, task) =>
        {
            shared ??= store;
            Assert.Same(shared, store);
            Assert.Null(StateSession.TryOpen(config.StateDirectory));
            order.Add(task.TaskId);
            return task.TaskId == "receive-a" ? new DownloadCycleResult([], [], DownloadCycleFailure.Remote) : new([], []);
        }));
        Assert.Equal(new[] { "receive-a", "receive-b" }, order);
        Assert.Contains("\"taskId\":\"receive-a\"", output.ToString());
        Assert.Contains("\"taskId\":\"receive-b\"", output.ToString());
        Assert.DoesNotContain(directory.FullName, output.ToString());
        Assert.Empty(error.ToString());
        using var owner = StateSession.TryOpen(config.StateDirectory)!;
        Assert.Equal(3, CliApplication.Run(["download-once", yaml], TextWriter.Null, error));
    }

    [Theory]
    [InlineData("RECEIVE-A", "incoming-b", "drive:relay/b", "rename")]
    [InlineData("receive-b", "incoming-a/nested", "drive:relay/b", "rename")]
    [InlineData("receive-b", "state/nested", "drive:relay/b", "rename")]
    [InlineData("receive-b", "incoming-b", "DRIVE:relay/a/nested", "rename")]
    [InlineData("receive-b", "incoming-b", "drive:", "rename")]
    [InlineData("receive-b", "incoming-b", "drive:relay/b", "invalid")]
    public void ReceiveConfiguration_RejectsUnsafeSettingsBeforeOpeningSqlite(string id, string target, string remote, string collision)
    {
        var yaml = WriteReceiveYaml(id, target, remote, collision);
        using var stderr = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["download-once", yaml], TextWriter.Null, stderr));
        Assert.False(File.Exists(Path.Combine(directory.FullName, "state", "relay.sqlite")));
    }

    [Fact]
    public void CredentialProviderCheckUsesSyntheticFilesAndSuppressesPaths()
    {
        var tokenPath = Path.Combine(directory.FullName, "credential.txt");
        File.WriteAllText(tokenPath, "protected-fixture");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliApplication.Run(["service-check", "credential-provider", tokenPath], output, error));
        using (var row = JsonDocument.Parse(output.ToString()))
        {
            Assert.Equal("credentialProviderReplace", row.RootElement.GetProperty("check").GetString());
            Assert.Equal(JsonValueKind.Null, row.RootElement.GetProperty("failure").ValueKind);
        }
        Assert.Empty(error.ToString());
        Assert.Equal("protected-fixture", File.ReadAllText(tokenPath));
        Assert.Equal(tokenPath, Assert.Single(Directory.GetFiles(directory.FullName)));

        foreach (var invalid in new[] { "relative.txt", Path.Combine(directory.FullName, "missing", "token") })
        {
            output.GetStringBuilder().Clear();
            Assert.Equal(4, CliApplication.Run(["service-check", "credential-provider", invalid], output, error));
            using var row = JsonDocument.Parse(output.ToString());
            Assert.Equal(JsonValueKind.String, row.RootElement.GetProperty("failure").ValueKind);
            Assert.DoesNotContain("token", output.ToString());
        }
    }

    [Fact]
    public void ServiceCheckVerifiesExistingStateAndReportsRemoteFailureWithoutPaths()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename");
        var config = ReceiveConfiguration.Load(yaml);
        string[] args = ["service-check", "receive", yaml];
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, ServiceCheckCommand.Run(args, output, error));
        var database = Path.Combine(config.StateDirectory, "relay.sqlite");
        Assert.False(File.Exists(database));

        using (var owner = StateSession.TryOpen(config.StateDirectory)!)
            Assert.Equal(3, ServiceCheckCommand.Run(args, output, error));

        var original = File.ReadAllBytes(database);
        var scopes = new List<string>();
        Assert.Equal(4, ServiceCheckCommand.Run(args, output, error, (_, scope) =>
        {
            scopes.Add(scope);
            return scope == "drive:relay/b" ? Task.FromException(new RcException("list", RcFailure.Unavailable))
                : Task.CompletedTask;
        }));
        Assert.Equal(new[] { "drive:relay/a", "drive:relay/b" }, scopes);
        Assert.Contains("\"check\":\"stateWrite\"", output.ToString());
        Assert.Contains("\"check\":\"remoteList\",\"taskId\":\"receive-b\",\"failure\":\"Unavailable\"", output.ToString());
        Assert.DoesNotContain("drive:relay", output.ToString());
        Assert.DoesNotContain(directory.FullName, output.ToString());
        Assert.Equal(original, File.ReadAllBytes(database));
        Assert.Empty(Directory.EnumerateFiles(directory.FullName, ".ffr-service-check-*", SearchOption.AllDirectories));
        using var reopened = StateSession.TryOpen(config.StateDirectory);
        Assert.NotNull(reopened);
    }

    [Fact]
    public void UploadServiceCheckProbesSourceWriteOnlyForCleanupAndChecksConfiguredLog()
    {
        var stateDir = directory.CreateSubdirectory("state");
        directory.CreateSubdirectory("keep");
        directory.CreateSubdirectory("clean");
        var yaml = Path.Combine(directory.FullName, "scan.yaml");
        File.WriteAllText(yaml, """
            rollingLog:
              retainedFiles: 2
            tasks:
              - taskId: keep
                sourceRoot: keep
                driveFolder: drive:relay/keep
              - taskId: clean
                sourceRoot: clean
                driveFolder: drive:relay/clean
                deleteSourceAfterPublish: true
            """);
        using (StateSession.TryOpen(stateDir.FullName)!) { }
        var protectedDirectory = stateDir.CreateSubdirectory("upload.log.jsonl");
        using var output = new StringWriter();
        Assert.Equal(4, ServiceCheckCommand.Run(
            ["service-check", "upload", "http://127.0.0.1:5572/", yaml, stateDir.FullName],
            output, TextWriter.Null, (_, _) => Task.CompletedTask));
        Assert.DoesNotContain("\"check\":\"localWrite\",\"taskId\":\"keep\"", output.ToString());
        Assert.Contains("\"check\":\"localWrite\",\"taskId\":\"clean\",\"failure\":null", output.ToString());
        Assert.Contains("\"check\":\"logFiles\",\"taskId\":null,\"failure\":\"IOException\"", output.ToString());
        Assert.True(Directory.Exists(protectedDirectory.FullName));
        Assert.Empty(Directory.EnumerateFiles(directory.FullName, ".ffr-service-check-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ParallelReceiveKeepsRetryStateAndSummariesIsolated()
    {
        var config = ReceiveConfiguration.Load(WriteReceiveYaml(
            "receive-b", "incoming-b", "drive:relay/b", "rename", maxAttempts: 1, maxParallel: 2));
        using var output = new StringWriter();
        var clock = new RetryClock();
        Assert.Equal(4, DownloadOnceCommand.RunTasksWithState(config, output, TextWriter.Null, (store, task) =>
        {
            var budget = new DiscoveryRetryBudget(store, config.DiscoveryRetry!, clock, task.TaskId, task.DriveFolder);
            Assert.Equal(DiscoveryRetryDecision.Attempt, budget.TryReserve());
            if (task.TaskId == "receive-a")
                return new([], [], DownloadCycleFailure.Remote, RcFailure.Unavailable);
            budget.Reset();
            return new([], []);
        }));

        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Collection(rows, first => Assert.Contains("\"taskId\":\"receive-a\"", first),
            second => Assert.Contains("\"taskId\":\"receive-b\"", second));
        using var state = StateSession.TryOpen(config.StateDirectory)!;
        Assert.Equal(DiscoveryRetryDecision.Exhausted, new DiscoveryRetryBudget(state.Store, config.DiscoveryRetry!,
            clock, config.Tasks[0].TaskId, config.Tasks[0].DriveFolder).TryReserve());
        Assert.Equal(DiscoveryRetryDecision.Attempt, new DiscoveryRetryBudget(state.Store, config.DiscoveryRetry!,
            clock, config.Tasks[1].TaskId, config.Tasks[1].DriveFolder).TryReserve());
    }

    private string WriteReceiveYaml(string id, string destination, string remote, string collision, int maxAttempts = 0,
        int maxParallel = 1)
    {
        directory.CreateSubdirectory("state");
        directory.CreateSubdirectory("incoming-a");
        directory.CreateSubdirectory(destination);
        var path = Path.Combine(directory.FullName, "receive.yaml");
        File.WriteAllText(path, $"""
            rcEndpoint: http://127.0.0.1:5572/
            stateDirectory: state
            maxParallel: {maxParallel}
            discoveryMaxAttempts: {maxAttempts}
            tasks:
              - taskId: receive-a
                destinationRoot: incoming-a
                driveFolder: drive:relay/a
              - taskId: {id}
                destinationRoot: {destination}
                driveFolder: "{remote}"
                collision: {collision}
            """);
        return path;
    }

    [Fact]
    public void DownloadStatus_ClassifiesPendingLandingsWithoutChangingState()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename");
        var config = ReceiveConfiguration.Load(yaml);
        var task = config.Tasks.Single(item => item.TaskId == "receive-b");
        var database = Path.Combine(config.StateDirectory, "relay.sqlite");
        using var output = new StringWriter();
        using var error = new StringWriter();

        using (var state = StateSession.TryOpen(config.StateDirectory)!)
        {
            var staging = Add("nested/photo.jpg");
            var rename = Add("rename.jpg");
            Assert.True(state.Store.TryBegin(rename with { Operation = WorkOperation.LandingRename }, "final.jpg"));
            var replace = Add("replace.jpg");
            Assert.True(state.Store.TryBegin(replace with { Operation = WorkOperation.LandingReplace }, "replacement"));
            var review = Add("review.jpg");
            Assert.True(state.Store.TrySaveResult(review, WorkStatus.NeedsReview));
            Add("old-scope.jpg", "drive:old");
            Assert.True(state.Store.TryBegin(staging with { RelativePath = "bad-intent.jpg" }, "{"));
            var completed = Add("completed.jpg");
            Assert.True(state.Store.TrySaveResult(completed, WorkStatus.Completed));
            Assert.True(state.Store.TryBegin(staging with { TaskId = "receive-a" }, "{"));

            Assert.Equal(3, CliApplication.Run(["download-status", yaml, task.TaskId], output, error));
            Assert.Empty(output.ToString());

            WorkKey Add(string member, string? scope = null)
            {
                const string temporary = ".ffr-0123456789abcdef0123456789abcdef.tmp";
                var key = new WorkKey(WorkOperation.Landing, task.TaskId, "20261206120000", member);
                var intent = new LandingIntent(scope ?? task.DriveFolder, task.DestinationRoot, "directory-id", "object-id",
                    member, temporary, new FileFingerprint(1, new string('a', 64)), DownloadStaging.SiblingPath(member, temporary));
                Assert.True(state.Store.TryBegin(key, JsonSerializer.Serialize(intent)));
                return key;
            }
        }

        var before = File.ReadAllBytes(database);
        Assert.Equal(0, CliApplication.Run(["download-status", yaml, "RECEIVE-B"], output, error));
        using var summary = JsonDocument.Parse(output.ToString());
        Assert.Equal("receive-b", summary.RootElement.GetProperty("taskId").GetString());
        var members = summary.RootElement.GetProperty("members").EnumerateArray().ToArray();
        Assert.Equal(new[] { "NeedsReview", "StagingPending", "ScopeChanged", "RenamePending", "ReplacementPending", "NeedsReview" },
            members.Select(member => member.GetProperty("phase").GetString()));
        Assert.All(members, member => Assert.False(member.TryGetProperty("relativePath", out _)));
        Assert.Equal("20261206120000", Assert.Single(members, member => member.GetProperty("canRequestRetry").GetBoolean())
            .GetProperty("batchId").GetString());

        output.GetStringBuilder().Clear();
        Assert.Equal(0, CliApplication.Run(["download-status", yaml, task.TaskId, "--show-paths"], output, error));
        using var withPaths = JsonDocument.Parse(output.ToString());
        Assert.Equal(new[] { "nested/photo.jpg", "rename.jpg", "replace.jpg", "review.jpg" },
            withPaths.RootElement.GetProperty("members").EnumerateArray()
                .Where(member => member.TryGetProperty("relativePath", out _))
                .Select(member => member.GetProperty("relativePath").GetString()));
        Assert.DoesNotContain("object-id", output.ToString());
        Assert.DoesNotContain(".ffr-", output.ToString());
        Assert.Equal(before, File.ReadAllBytes(database));
    }

    [Fact]
    public void DownloadStatus_RequiresExistingState()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["download-status", yaml, "receive-b"], output, error));
        Assert.Empty(output.ToString());
        Assert.False(File.Exists(Path.Combine(directory.FullName, "state", "relay.sqlite")));
    }

    [Fact]
    public void ResetDiscoveryRetry_OnlyChangesTheSelectedTaskAndScope()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename", maxAttempts: 1);
        var stateDirectory = Path.Combine(directory.FullName, "state");
        var policy = new DiscoveryRetryPolicy(1, TimeSpan.FromMinutes(1));
        var clock = new RetryClock();
        var landing = new WorkKey(WorkOperation.Landing, "receive-a", "123", "photo.jpg");
        var transfer = landing with { Operation = WorkOperation.UploadTransfer };
        var publication = landing with { Operation = WorkOperation.Publication, RelativePath = "" };
        var cleanup = landing with { Operation = WorkOperation.Cleanup };
        var writes = new[] { transfer, publication, cleanup };
        using (var initial = StateSession.TryOpen(stateDirectory)!)
        {
            Assert.True(initial.Store.TryRecordLandingSkip(landing, "skip-intent"));
            foreach (var key in writes)
                Assert.True(initial.Store.TryBegin(key, "saved-intent"));
            foreach (var pair in new[] { ("receive-a", "drive:relay/a"), ("receive-a", "drive:relay/old"), ("receive-b", "drive:relay/b") })
                Assert.Equal(DiscoveryRetryDecision.Attempt, new DiscoveryRetryBudget(initial.Store, policy, clock, pair.Item1, pair.Item2).TryReserve());
            Assert.Equal(3, CliApplication.Run(["reset-discovery-retry", yaml, "receive-a"], TextWriter.Null, TextWriter.Null));
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliApplication.Run(["reset-discovery-retry", yaml, "RECEIVE-A"], output, error));
        Assert.Equal(0, CliApplication.Run(["reset-discovery-retry", yaml, "receive-a"], output, error));
        Assert.Empty(error.ToString());
        Assert.Contains("\"status\":\"reset\"", output.ToString());
        Assert.Contains("\"status\":\"unchanged\"", output.ToString());
        Assert.DoesNotContain("drive:relay", output.ToString());

        using var reopened = StateSession.TryOpen(stateDirectory)!;
        Assert.Equal(DiscoveryRetryDecision.Attempt, new DiscoveryRetryBudget(reopened.Store, policy, clock, "receive-a", "drive:relay/a").TryReserve());
        Assert.Equal(DiscoveryRetryDecision.Exhausted, new DiscoveryRetryBudget(reopened.Store, policy, clock, "receive-a", "drive:relay/old").TryReserve());
        Assert.Equal(DiscoveryRetryDecision.Exhausted, new DiscoveryRetryBudget(reopened.Store, policy, clock, "receive-b", "drive:relay/b").TryReserve());
        Assert.Equal(WorkStatus.Skipped, reopened.Store.Find(landing)!.Status);
        foreach (var key in writes)
            Assert.Equal(new WorkRecord(key, "saved-intent", WorkStatus.Pending), reopened.Store.Find(key));
    }

    [Fact]
    public void ResetDiscoveryRetry_DoesNotCreateStateOrAcceptUnknownTask()
    {
        var yaml = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename", maxAttempts: 1);
        Assert.Equal(2, CliApplication.Run(["reset-discovery-retry", yaml, "unknown"], TextWriter.Null, TextWriter.Null));
        Assert.Equal(2, CliApplication.Run(["reset-discovery-retry", yaml, "receive-a"], TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(Path.Combine(directory.FullName, "state", "relay.sqlite")));
    }

    [Fact]
    public void DiscoveryRetryBudget_PersistsBackoffAndExhaustionAcrossReopen()
    {
        var root = directory.CreateSubdirectory("retry");
        var relay = new CycleRelay(root.FullName) { FailDiscovery = true };
        var time = new RetryClock();
        var policy = new DiscoveryRetryPolicy(2, TimeSpan.FromSeconds(30));
        using (var initial = StateSession.TryOpen(directory.FullName)!)
            Assert.Equal(DownloadCycleFailure.Remote, RunBudgetedCycle(initial.Store, relay, policy, time).DiscoveryFailure);

        using (var reopened = StateSession.TryOpen(directory.FullName)!)
        {
            Assert.Equal(DownloadCycleFailure.RetryWaiting, RunBudgetedCycle(reopened.Store, relay, policy, time).DiscoveryFailure);
            Assert.Equal(1, relay.Lists);
            time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(DownloadCycleFailure.Remote, RunBudgetedCycle(reopened.Store, relay, policy, time).DiscoveryFailure);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(DownloadCycleFailure.RetryExhausted, RunBudgetedCycle(restarted.Store, relay, policy, time).DiscoveryFailure);
        Assert.Equal(2, relay.Lists);
        Assert.Equal(0, relay.Copies);
        Assert.Equal(DiscoveryRetryDecision.Attempt,
            new DiscoveryRetryBudget(restarted.Store, policy, time, "receive", "drive:other").TryReserve());
    }

    [Fact]
    public void DiscoveryRetryBudget_SuccessResetsReadBudgetWithoutRetryingCopies()
    {
        var root = directory.CreateSubdirectory("retry-reset");
        var relay = new CycleRelay(root.FullName) { FailDiscovery = true };
        var time = new RetryClock();
        var policy = new DiscoveryRetryPolicy(2, TimeSpan.FromSeconds(5));
        using var state = StateSession.TryOpen(directory.FullName)!;
        Assert.Equal(DownloadCycleFailure.Remote, RunBudgetedCycle(state.Store, relay, policy, time).DiscoveryFailure);
        time.Advance(policy.Delay);
        relay.FailDiscovery = false;
        var recovered = RunBudgetedCycle(state.Store, relay, policy, time);
        Assert.Null(recovered.DiscoveryFailure);
        Assert.Single(recovered.AwaitingCleanup);
        Assert.Equal(2, relay.Copies);

        relay.FailDiscovery = true;
        var failedAgain = RunBudgetedCycle(state.Store, relay, policy, time);
        Assert.Equal(DownloadCycleFailure.Remote, failedAgain.DiscoveryFailure);
        Assert.Single(failedAgain.AwaitingCleanup);
        Assert.Equal(2, relay.Copies);
    }

    private static DownloadCycleResult RunBudgetedCycle(WorkStore store, IDownloadStagingRelay relay,
        DiscoveryRetryPolicy policy, TimeProvider time) =>
        new DownloadCycle(store, relay, policy, time).RunAsync("receive", DownloadCollisionPolicy.Rename, default)
            .GetAwaiter().GetResult();

    private sealed class RetryClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private static DownloadCycleResult RunCycle(WorkStore store, IDownloadStagingRelay relay) =>
        new DownloadCycle(store, relay).RunAsync("receive", DownloadCollisionPolicy.Rename, default).GetAwaiter().GetResult();

    [Fact]
    public void DownloadCycle_ResumesPartialMarkerBatchOnlyAfterCleanupIsReconciled()
    {
        var relay = new CycleRelay(directory.CreateSubdirectory("partial-marker").FullName)
            { UseMarker = true, BlockFirst = false };
        var landed = new WorkKey(WorkOperation.Landing, "receive", "123", "second.jpg");
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var result = LandSecond(state.Store, relay);
            Assert.Equal(DownloadLandingStatus.Delivered, result.Status);
            relay.ReplaceMarker = true;
            Assert.Equal(RelayCleanupStatus.NeedsReview, Clean(state.Store, relay, landed));
            Assert.Equal(0, relay.Deletes);
            Assert.Null(state.Store.Find(landed with { Operation = WorkOperation.Cleanup }));
            relay.ReplaceMarker = false;
            Assert.Equal(RelayCleanupStatus.NeedsReview, Clean(state.Store, relay, landed));
            Assert.Equal(1, relay.Deletes);
        }
        using var reopened = StateSession.TryOpen(directory.FullName)!;
        relay.ReplaceMarker = true;
        var blocked = RunCycle(reopened.Store, relay);
        Assert.Empty(blocked.Files);
        Assert.Equal(0, blocked.ReconciledCleanup);
        Assert.Equal(WorkStatus.Pending, reopened.Store.Find(landed with { Operation = WorkOperation.Cleanup })!.Status);
        relay.ReplaceMarker = false;
        var recovered = RunCycle(reopened.Store, relay);
        Assert.Equal(1, recovered.ReconciledCleanup);
        Assert.Equal("first.jpg", Assert.Single(recovered.Files).RelativePath);
        Assert.Equal("first.jpg", Assert.Single(recovered.AwaitingCleanup).RelativePath);
        Assert.Equal(0, recovered.BatchesReadyForCleanup);
        Assert.Equal(WorkStatus.Completed, reopened.Store.Find(landed with { Operation = WorkOperation.Cleanup })!.Status);
        Assert.Equal(1, relay.Deletes);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(relay.LocalRoot, "first.jpg")));
        Assert.Equal("abc", File.ReadAllText(Path.Combine(relay.LocalRoot, "second.jpg")));
        Assert.Equal(2, relay.Copies);
        relay.ReuseCleanedPath = true;
        Assert.Empty(RunCycle(reopened.Store, relay).Files);
        relay.ReuseCleanedPath = false;
        relay.HideFirst = true;
        Assert.Equal(0, RunCycle(reopened.Store, relay).BatchesReadyForCleanup);

        var first = landed with { RelativePath = "first.jpg" };
        var target = DownloadRelayCleanup.ReadTarget(reopened.Store.Find(first)!);
        Assert.True(reopened.Store.TryBegin(first with { Operation = WorkOperation.Cleanup },
            System.Text.Json.JsonSerializer.Serialize(target)));
        var finished = RunCycle(reopened.Store, relay);
        Assert.Equal(1, finished.ReconciledCleanup);
        Assert.Equal(1, finished.BatchesReadyForCleanup);
        Assert.Empty(finished.AwaitingCleanup);

        relay.ReplaceMarker = true;
        Assert.Equal(0, RunCycle(reopened.Store, relay).BatchesReadyForCleanup);
        Assert.Equal((0, 0), FinalizeBatch(reopened.Store, relay));
        Assert.Equal(0, relay.MarkerDeletes);
        relay.ReplaceMarker = false;
        Assert.Equal((0, 1), FinalizeBatch(reopened.Store, relay));
        Assert.Equal(1, relay.MarkerDeletes);
        var finalization = new WorkKey(WorkOperation.CompletionCleanup, "receive", "123", "");
        Assert.Equal(WorkStatus.Pending, reopened.Store.Find(finalization)!.Status);
        relay.ReplaceMarker = true;
        Assert.Equal((0, 1), FinalizeBatch(reopened.Store, relay));
        relay.ReplaceMarker = false;
        Assert.Equal((1, 0), FinalizeBatch(reopened.Store, relay));
        Assert.Equal(WorkStatus.Completed, reopened.Store.Find(finalization)!.Status);
        Assert.Equal((0, 0), FinalizeBatch(reopened.Store, relay));
        Assert.Equal(1, relay.MarkerDeletes);
    }

    private static (int Completed, int NeedsReview) FinalizeBatch(WorkStore store, CycleRelay relay) =>
        new DownloadCompletionCleanup(store, relay).RunAsync("receive", default).GetAwaiter().GetResult();

    private static DownloadLandingResult LandSecond(WorkStore store, CycleRelay relay)
    {
        // StateSession's mutex must be released by the thread that acquired it.
        return LandAsync().GetAwaiter().GetResult();

        async Task<DownloadLandingResult> LandAsync()
        {
            var planner = new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, "receive"));
            var batch = Assert.Single(await planner.DiscoverAsync(default));
            var second = Assert.Single(batch.Files, file => file.RelativePath == "second.jpg");
            return await new DownloadLanding(store, relay).LandAsync("receive", batch, second, default);
        }
    }

    private sealed class CycleRelay(string root) : ICompletionCleanupRelay, IDownloadCleanupRelay
    {
        private const string Hash = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
        private static readonly byte[] Marker = BatchCompletion.Encode("123", "batch-id",
            [new("first.jpg", 3, Hash), new("second.jpg", 3, Hash)]);
        public string Scope => "drive:relay/a";
        public string LocalRoot => root;
        public bool FailDiscovery { get; set; }
        public bool UseMarker { get; init; }
        public bool BlockFirst { get; init; } = true;
        public bool ReplaceMarker { get; set; }
        public bool ReuseCleanedPath { get; set; }
        public bool HideFirst { get; set; }
        public int Copies { get; private set; }
        public int Lists { get; private set; }
        public int Deletes { get; private set; }
        public int MarkerDeletes { get; private set; }

        public Task CopyAsync(string source, string destination, bool upload, CancellationToken token)
        {
            Assert.False(upload);
            Copies++;
            if (BlockFirst && source.EndsWith("/first.jpg", StringComparison.Ordinal))
                throw new RcException("operations/copyfile", RcFailure.Unavailable);
            File.WriteAllText(Path.Combine(root, destination), "abc");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken token)
        {
            Lists++;
            if (FailDiscovery)
                throw new RcException("operations/list", RcFailure.Unavailable);
            var hashes = new Dictionary<string, string>
            {
                ["sha256"] = Hash,
            };
            if (!recurse)
                return Task.FromResult<IReadOnlyList<RcItem>>([new(UseMarker ? "123" : "123_done", 0, true, "batch-id", null)]);
            var entries = new List<RcItem>();
            if (!HideFirst)
                entries.Add(new("first.jpg", 3, false, "first-id", hashes));
            if (Deletes == 0 || ReuseCleanedPath)
                entries.Add(new("second.jpg", 3, false, ReuseCleanedPath ? "replacement-id" : "second-id", hashes));
            if (UseMarker && (MarkerDeletes == 0 || ReplaceMarker))
                entries.Add(new("done.txt", Marker.Length, false, ReplaceMarker ? "new-marker-id" : "marker-id", null));
            return Task.FromResult<IReadOnlyList<RcItem>>(entries);
        }

        public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) => Task.FromResult(Marker);

        public Task DeleteCompletionAsync(CompletionCleanupIntent intent, CancellationToken token)
        {
            Assert.Equal("marker-id", intent.Marker.ObjectId);
            Assert.Equal("batch-id", intent.DirectoryId);
            MarkerDeletes++;
            throw new RcException("trash", RcFailure.OutcomeUnknown);
        }

        public Task DeleteFileAsync(RelayCleanupTarget target, CancellationToken token)
        {
            Assert.Equal(new RelayCleanupTarget(Scope, "123", "batch-id", "second.jpg", "second-id", true), target);
            Deletes++;
            throw new RcException("delete", RcFailure.OutcomeUnknown);
        }

        public Task<RcCapabilities> ProbeAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken token) => throw new NotSupportedException();
        public Task<RcItem?> StatAsync(string path, CancellationToken token) => throw new NotSupportedException();
    }

    private static RelayCleanupStatus Clean(WorkStore store, IDownloadCleanupRelay relay, WorkKey landing) =>
        new DownloadRelayCleanup(store, relay).CleanAsync(landing.TaskId, landing.BatchId, landing.RelativePath, default)
            .GetAwaiter().GetResult();

    private sealed class CleanupRelay(string scenario) : IDownloadCleanupRelay
    {
        private RcItem? file = new(scenario == "moved" ? "nested/other.jpg" : "nested/photo.jpg",
            3, false, scenario == "replaced" ? "other-id" : "file-id", null);
        public string Scope => "drive:relay/a";
        public int Deletes { get; private set; }
        public Action? BeforeDelete { get; set; }
        public bool RejectWrite { get; set; }

        public Task DeleteFileAsync(RelayCleanupTarget target, CancellationToken token)
        {
            BeforeDelete?.Invoke();
            Assert.Equal(new RelayCleanupTarget(Scope, "123", "batch-id", "nested/photo.jpg", "file-id"), target);
            if (RejectWrite)
                throw new CleanupWriteRejectedException();
            Deletes++;
            if (scenario == "replaced-after-delete")
                file = file! with { ID = "other-id" };
            else if (scenario != "lost-present")
                file = null;
            if (scenario.StartsWith("lost-", StringComparison.Ordinal))
                throw new RcException("delete", RcFailure.OutcomeUnknown);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken)
        {
            IReadOnlyList<RcItem> entries = recurse ? file is null ? [] : [file] :
                [new("123_done", 0, true, scenario == "wrong-batch" ? "other-batch" : "batch-id", null)];
            return Task.FromResult(entries);
        }

        public Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [WindowsOverwriteTheory]
    [InlineData("replace")]
    [InlineData("locked")]
    [InlineData("replaced-before-record")]
    public void DownloadOverwrite_PreservesOriginalAndReconcilesAfterRestart(string scenario)
    {
        var root = directory.CreateSubdirectory("overwrite");
        var nested = root.CreateSubdirectory("nested");
        var destination = Path.Combine(nested.FullName, "photo.jpg");
        File.WriteAllText(destination, "existing");
        var relay = new DownloadRelay(root.FullName, scenario);
        var candidate = new DownloadCandidate("nested/photo.jpg", "file-id",
            new FileFingerprint(3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"), IntegrityResult.Match);
        var batch = new DownloadBatchPlan("123", "batch-id", [candidate]);
        var key = new WorkKey(WorkOperation.Landing, "receive", batch.BatchId, candidate.RelativePath);
        string backup;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            if (scenario == "replaced-before-record")
            {
                var staged = Stage(state.Store, relay, batch, candidate);
                Assert.Equal(DownloadStagingStatus.Verified, staged.Status);
                var hash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(destination));
                var replacement = new LandingReplaceIntent(candidate.RelativePath, $".ffr-{Guid.NewGuid():N}.bak",
                    new FileFingerprint(8, Convert.ToHexString(hash)));
                Assert.True(state.Store.TryBegin(key with { Operation = WorkOperation.LandingReplace },
                    System.Text.Json.JsonSerializer.Serialize(replacement)));
                File.Replace(staged.TemporaryPath!, destination, Path.Combine(nested.FullName, replacement.BackupName));
            }
            else if (scenario == "locked")
            {
                using var locked = File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read);
                Assert.Equal(DownloadLandingStatus.NeedsReview,
                    Land(state.Store, relay, batch, candidate, DownloadCollisionPolicy.Overwrite).Status);
                Assert.Equal("existing", File.ReadAllText(destination));
            }
            else
            {
                Assert.Equal(DownloadLandingStatus.Delivered,
                    Land(state.Store, relay, batch, candidate, DownloadCollisionPolicy.Overwrite).Status);
            }
            var saved = state.Store.Find(key with { Operation = WorkOperation.LandingReplace });
            Assert.NotNull(saved);
            backup = Path.Combine(nested.FullName,
                System.Text.Json.JsonSerializer.Deserialize<LandingReplaceIntent>(saved.Intent)!.BackupName);
        }

        using var reopened = StateSession.TryOpen(directory.FullName)!;
        var result = Land(reopened.Store, relay, batch, candidate, DownloadCollisionPolicy.Overwrite);
        Assert.Equal(scenario == "locked" ? DownloadLandingStatus.NeedsReview : DownloadLandingStatus.Delivered, result.Status);
        Assert.Equal(1, relay.Copies);
        Assert.Equal(scenario == "locked" ? "existing" : "abc", File.ReadAllText(destination));
        if (scenario != "locked")
            Assert.Equal("existing", File.ReadAllText(backup));
        Assert.Equal(scenario != "locked",
            reopened.Store.TryBegin(key with { Operation = WorkOperation.Cleanup }, "remote"));
    }

    private static DownloadLandingResult Land(WorkStore store, IDownloadStagingRelay relay, DownloadBatchPlan batch,
        DownloadCandidate candidate, DownloadCollisionPolicy policy = DownloadCollisionPolicy.Rename) =>
        new DownloadLanding(store, relay).LandAsync("receive", batch, candidate, default, policy).GetAwaiter().GetResult();

    private static DownloadStagingResult Stage(WorkStore store, IDownloadStagingRelay relay, DownloadBatchPlan batch,
        DownloadCandidate candidate) =>
        new DownloadStaging(store, relay).StageAsync("receive", batch, candidate, default).GetAwaiter().GetResult();

    private sealed class DownloadRelay(string root, string scenario) : IDownloadStagingRelay
    {
        public string Scope => "drive:relay/a";
        public string LocalRoot => root;
        public int Copies { get; private set; }
        public Action? BeforeCopy { get; set; }

        public Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken)
        {
            BeforeCopy?.Invoke();
            Assert.False(upload);
            Assert.Equal("123_done/nested/photo.jpg", source);
            Assert.EndsWith(".tmp", destination);
            Copies++;
            if (scenario != "lost-missing")
                File.WriteAllText(Path.Combine(root, destination), scenario == "bad-hash" ? "xyz" : "abc");
            if (scenario is "lost-missing" or "lost-complete")
                throw new RcException("operations/copyfile", RcFailure.OutcomeUnknown);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken)
        {
            IReadOnlyList<RcItem> result = recurse
                ? [new("nested/photo.jpg", 3, false, scenario == "remote-replaced" || (scenario == "remote-changed" && Copies > 0)
                    ? "other-id" : "file-id", scenario == "no-hash" ? null :
                    new() { ["sha256"] = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD" })]
                : [new("123_done", 0, true, "batch-id", null)];
            return Task.FromResult(result);
        }

        public Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public void ParallelUploadRoundBoundsConcurrencyAndIsolatesTaskStateAndFailure()
    {
        using var state = StateSession.TryOpen(directory.FullName)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tasks = Enumerable.Range(0, 4).Select(i => new ScanTask { TaskId = $"task-{i}" }).ToArray();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var results = Run();

        Assert.Equal(0, active);
        Assert.Equal("IOException", results[1].Failure);
        foreach (var task in tasks)
        {
            var key = new WorkKey(WorkOperation.Upload, task.TaskId, "", "same.jpg");
            Assert.Equal(task.TaskId, state.Store.Find(key)!.Intent);
        }
        Assert.Equal(3, results.Count(item => item.Result?.Planning == UploadPlanningStatus.NoCandidates));

        UploadStageCommand.RoundResult[] Run() => UploadStageCommand.RunParallelRoundAsync(
            tasks, 2, async (task, token) =>
            {
                var running = Interlocked.Increment(ref active);
                try
                {
                    Assert.InRange(running, 1, 2);
                    if (running == 2)
                        bothStarted.TrySetResult();
                    using var connection = state.OpenWorkerConnection();
                    await bothStarted.Task.WaitAsync(token);
                    var store = new WorkStore(connection);
                    Assert.True(store.TryBegin(new(WorkOperation.Upload, task.TaskId, "", "same.jpg"), task.TaskId));
                    if (task.TaskId == "task-1")
                        throw new IOException("Synthetic task failure.");
                    return new([], UploadPlanningStatus.NoCandidates);
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            }, timeout.Token).GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData("success", "Published", "NoCandidates", 1)]
    [InlineData("rename-lost", "NeedsReview", "NoCandidates", 1)]
    [InlineData("missing-hash", "BlockedByTransfer", "Deferred", 0)]
    public void UploadCycle_PlansPublishesAndRecoversWithoutDuplicateWrites(string scenario,
        string firstStatus, string resumedPlanning, int renames)
    {
        var root = directory.CreateSubdirectory("upload-cycle");
        var nested = root.CreateSubdirectory("nested");
        File.WriteAllText(Path.Combine(root.FullName, "first.jpg"), "first");
        File.WriteAllText(Path.Combine(nested.FullName, "second.jpg"), "second");
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        var relay = new UploadRelay(root.FullName, scenario);
        var clock = new BatchClock();
        task.DeleteSourceAfterPublish = scenario == "missing-hash";
        string batchId;
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var initial = RunUploadCycle(state.Store, relay, clock, task);
            Assert.Equal(UploadPlanningStatus.Created, initial.Planning);
            var batch = Assert.Single(initial.Batches);
            batchId = batch.BatchId;
            Assert.False(batch.Resumed);
            Assert.Equal(firstStatus, batch.Publication!.Status.ToString());
            Assert.Equal(scenario == "success" ? 2 : 0, initial.PublishedFiles);
            Assert.Empty(initial.SourceCleanup);
        }

        if (scenario == "missing-hash")
            File.WriteAllText(Path.Combine(root.FullName, "new.jpg"), "new");
        using var reopened = StateSession.TryOpen(directory.FullName)!;
        var resumed = RunUploadCycle(reopened.Store, relay, clock, task);
        Assert.Equal(resumedPlanning, resumed.Planning.ToString());
        Assert.Equal(2, relay.Copies.Count);
        Assert.Equal(renames, relay.Renames);
        if (scenario == "success")
            Assert.Empty(resumed.Batches);
        else
        {
            var batch = Assert.Single(resumed.Batches);
            Assert.True(batch.Resumed);
            Assert.Equal(batchId, batch.BatchId);
        }
        if (scenario == "missing-hash")
            Assert.Null(reopened.Store.Find(new(WorkOperation.Upload, task.TaskId, "", "new.jpg")));
        Assert.Equal(scenario == "rename-lost" ? 2 : 0, resumed.PublishedFiles);
        Assert.True(File.Exists(Path.Combine(nested.FullName, "second.jpg")));
    }

    [Fact]
    public void UploadSourceCleanup_RecoversAfterMoveAndDeleteAndPreservesReplacements()
    {
        var root = directory.CreateSubdirectory("source-cleanup");
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = "drive:relay/a" };
        var relay = new MarkerRelay(root.FullName) { LoseWriteResponse = false };
        var clock = new BatchClock();
        string[] members = ["moved.jpg", "already-deleted.jpg", "changed.jpg", "unchanged.jpg"];
        foreach (var member in members)
            File.WriteAllText(Path.Combine(root.FullName, member), member);

        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var result = RunUploadCycle(state.Store, relay, clock, task);
            Assert.Empty(result.SourceCleanup);
            Assert.Equal(members.Length, result.PublishedFiles);
            var batch = Assert.Single(result.Batches).BatchId;
            foreach (var member in members.Take(2))
            {
                var key = new WorkKey(WorkOperation.SourceCleanup, task.TaskId, batch, member);
                var upload = state.Store.Find(key with { Operation = WorkOperation.UploadTransfer })!;
                Assert.True(state.Store.TryBegin(key, upload.Intent));
                var source = Path.Combine(root.FullName, member);
                var holding = UploadSourceCleanup.GetHoldingPath(source, key);
                Directory.CreateDirectory(Path.GetDirectoryName(holding)!);
                File.Move(source, holding);
                if (member == "already-deleted.jpg")
                    File.Delete(holding);
            }
        }

        File.WriteAllText(Path.Combine(root.FullName, "moved.jpg"), "replacement");
        File.WriteAllText(Path.Combine(root.FullName, "changed.jpg"), "changed after publication");
        task.DeleteSourceAfterPublish = true;
        using var reopened = StateSession.TryOpen(directory.FullName)!;
        var resumed = RunUploadCycle(reopened.Store, relay, clock, task);
        Assert.Equal(3, resumed.SourceCleanup.Count(item => item.Status == SourceDeletionStatus.Completed));
        Assert.Equal("changed.jpg", Assert.Single(resumed.SourceCleanup,
            item => item.Status == SourceDeletionStatus.NeedsReview).RelativePath);
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(root.FullName, "moved.jpg")));
        Assert.Equal("changed after publication", File.ReadAllText(Path.Combine(root.FullName, "changed.jpg")));
        Assert.False(File.Exists(Path.Combine(root.FullName, "unchanged.jpg")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root.FullName, UploadSourceCleanup.HoldingDirectory)));
        Assert.Equal("changed.jpg", Assert.Single(RunUploadCycle(reopened.Store, relay, clock, task).SourceCleanup).RelativePath);
        Assert.Equal(members.Length, relay.Copies.Count);
    }

    [Fact]
    public void UploadStatus_ReportsPersistedPhasesWithoutChangingDatabaseOrExposingPaths()
    {
        var yaml = Path.Combine(directory.FullName, "scan.yaml");
        File.WriteAllText(yaml, """
            tasks:
              - taskId: product
                sourceRoot: private-source
                driveFolder: drive:private-relay
            """);
        var task = Assert.Single(ScanConfiguration.Load(yaml).Tasks);
        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            var store = initial.Store;
            var now = DateTimeOffset.UnixEpoch;
            _ = store.PlanUploadBatch(task.TaskId, task.SourceRoot, task.DriveFolder, now, ["planned.jpg"]);
            var transfer = store.PlanUploadBatch(task.TaskId, task.SourceRoot, task.DriveFolder, now, ["valid.jpg", "unknown.jpg"])!;
            var valid = new WorkKey(WorkOperation.UploadTransfer, task.TaskId, transfer.BatchId, "valid.jpg");
            Assert.True(store.TryBegin(valid, "private-fingerprint"));
            Assert.True(store.TrySaveResult(valid, WorkStatus.Completed));
            Assert.True(store.TryBegin(valid with { RelativePath = "unknown.jpg" }, "private-fingerprint"));
            var prepared = store.PlanUploadBatch(task.TaskId, task.SourceRoot, task.DriveFolder, now, ["ready.jpg"])!;
            Assert.True(store.TryBegin(new(WorkOperation.Publication, task.TaskId, prepared.BatchId, ""), "private-remote-id"));
            _ = store.PlanUploadBatch(task.TaskId, task.SourceRoot, "drive:old-scope", now, ["changed.jpg"]);
            _ = store.PlanUploadBatch("other", task.SourceRoot, task.DriveFolder, now, ["other.jpg"]);
            Assert.Equal(3, CliApplication.Run(["upload-status", yaml, directory.FullName, task.TaskId], TextWriter.Null, TextWriter.Null));
        }

        var database = Path.Combine(directory.FullName, "relay.sqlite");
        var before = File.ReadAllBytes(database);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliApplication.Run(["upload-status", yaml, directory.FullName, "PRODUCT"], output, error));
        Assert.Empty(error.ToString());
        Assert.Equal(before, File.ReadAllBytes(database));
        Assert.DoesNotContain("private", output.ToString());
        Assert.DoesNotContain(".jpg", output.ToString());
        using var summary = System.Text.Json.JsonDocument.Parse(output.ToString());
        var batches = summary.RootElement.GetProperty("batches").EnumerateArray().ToArray();
        Assert.Equal(new[] { "Planned", "TransferUnconfirmed", "PublicationUnconfirmed", "ScopeChanged" },
            batches.Select(batch => batch.GetProperty("phase").GetString()));
        Assert.Equal(1, batches[1].GetProperty("verified").GetInt32());
        Assert.Equal(1, batches[1].GetProperty("unconfirmed").GetInt32());
        Assert.Equal(0, batches[1].GetProperty("notStarted").GetInt32());
    }

    [Fact]
    public void UploadStatus_DoesNotInitializeMissingDatabase()
    {
        var yaml = Path.Combine(directory.FullName, "scan.yaml");
        File.WriteAllText(yaml, """
            tasks:
              - taskId: product
                sourceRoot: photos
                driveFolder: drive:relay/product
            """);
        Assert.Equal(2, CliApplication.Run(["upload-status", yaml, directory.FullName, "product"], TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(Path.Combine(directory.FullName, "relay.sqlite")));
    }

    [Fact]
    public void UploadStagingCommand_RejectsOverlappingStateAndRespectsWorkerLock()
    {
        var root = directory.CreateSubdirectory("stage");
        var stateDirectory = directory.CreateSubdirectory("state");
        var yaml = Path.Combine(directory.FullName, "scan.yaml");
        File.WriteAllText(yaml, """
            tasks:
              - taskId: product
                sourceRoot: stage
                driveFolder: drive:relay/product
            """);
        Assert.Equal(2, CliApplication.Run(["upload-stage-once", "http://127.0.0.1:5572/", yaml, root.FullName, "product"],
            TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(Path.Combine(root.FullName, "relay.sqlite")));
        using var state = StateSession.TryOpen(stateDirectory.FullName)!;
        Assert.Equal(3, CliApplication.Run(["upload-stage-once", "http://127.0.0.1:5572/", yaml, stateDirectory.FullName, "product"],
            TextWriter.Null, TextWriter.Null));
    }

    private static UploadCycleResult RunUploadCycle(WorkStore store, IUploadPublicationRelay relay, TimeProvider clock,
        ScanTask task) => new UploadCycle(store, relay, clock).RunAsync(task, default).GetAwaiter().GetResult();

    private static BatchPublicationResult Publish(WorkStore store, IUploadPublicationRelay relay, ScanTask task, string batchId,
        bool baseFolderMarker = false) =>
        new UploadBatchPublication(store, relay, baseFolderMarker).PublishAsync(task, batchId, default).GetAwaiter().GetResult();

    [Fact]
    public async Task CompletionMarker_RecoversLostWriteAndWaitsForCompleteManifest()
    {
        var root = directory.CreateSubdirectory("marker");
        File.WriteAllText(Path.Combine(root.FullName, "photo.jpg"), "synthetic");
        var relay = new MarkerRelay(root.FullName);
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = relay.Scope };
        var clock = new BatchClock();
        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            var result = RunUploadCycle(initial.Store, relay, clock, task);
            Assert.Equal(BatchPublicationStatus.NeedsReview, Assert.Single(result.Batches).Publication!.Status);
            Assert.Equal(1, relay.Writes);
        }

        using (var restarted = StateSession.TryOpen(directory.FullName)!)
        {
            var recovered = RunUploadCycle(restarted.Store, relay, clock, task);
            Assert.Equal(1, recovered.PublishedFiles);
            Assert.Equal(9m, recovered.PublishedBytes);
        }
        Assert.Equal(1, relay.Writes);
        Assert.Equal(0, relay.Renames);
        Assert.Single(relay.Copies);
        var planner = new DownloadBatchPlanner(relay);
        relay.HideMember = true;
        Assert.Empty(await planner.DiscoverAsync(default));
        relay.HideMember = false;
        relay.PartialMarker = true;
        Assert.Empty(await planner.DiscoverAsync(default));
        relay.PartialMarker = false;
        var received = Assert.Single(await planner.DiscoverAsync(default));
        Assert.True(received.CompletionMarker);
        Assert.Equal("photo.jpg", Assert.Single(received.Files).RelativePath);
    }

    [Fact]
    public void BaseFolderPublication_RecoversFromSavedLayoutWithoutRepeatingTheWrite()
    {
        var root = directory.CreateSubdirectory("base-marker");
        File.WriteAllText(Path.Combine(root.FullName, "photo.jpg"), "synthetic");
        var relay = new BaseMarkerRelay(root.FullName);
        var task = new ScanTask { TaskId = "product", SourceRoot = root.FullName, DriveFolder = relay.Scope };
        string batch;
        using (var initial = StateSession.TryOpen(directory.FullName)!)
        {
            batch = new UploadBatchPlanner(initial.Store, new BatchClock()).Plan(task)!.BatchId;
            relay.MarkerName = batch + ".txt";
            relay.Duplicate = true;
            Assert.Equal(BatchPublicationStatus.NeedsReview, Publish(initial.Store, relay, task, batch, baseFolderMarker: true).Status);
            Assert.Equal(0, relay.Writes);
            relay.Duplicate = false;
            Assert.Equal(BatchPublicationStatus.NeedsReview, Publish(initial.Store, relay, task, batch, baseFolderMarker: true).Status);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        relay.Duplicate = true;
        Assert.Equal(BatchPublicationStatus.NeedsReview, Publish(restarted.Store, relay, task, batch).Status);
        relay.Duplicate = false;
        relay.ReplaceDuringRead = true;
        Assert.Equal(BatchPublicationStatus.NeedsReview, Publish(restarted.Store, relay, task, batch).Status);
        relay.ReplaceDuringRead = false;
        Assert.Equal(BatchPublicationStatus.Published, Publish(restarted.Store, relay, task, batch).Status);
        Assert.Equal(1, relay.Writes);
        Assert.Equal(0, relay.Renames);
        Assert.Single(relay.Copies);
    }

    [Fact]
    public async Task BaseFolderDiscovery_OnlyEnumeratesNewBatchesAndWaitsForStableCompleteData()
    {
        const string batch = "20261210120000";
        var root = directory.CreateSubdirectory("base-discovery");
        var payload = "synthetic"u8.ToArray();
        File.WriteAllBytes(Path.Combine(root.FullName, "photo.jpg"), payload);
        var relay = new BaseMarkerRelay(root.FullName) { MarkerName = batch + ".txt", IncludeLegacyRoots = true };
        await relay.CopyAsync("photo.jpg", batch + "/photo.jpg", true, default);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
        var manifest = BatchCompletion.Encode(batch, "batch-id", [new("photo.jpg", payload.Length, hash)]);
        await Assert.ThrowsAsync<RcException>(() => relay.WriteBaseCompletionAsync(batch, manifest, default));
        var planner = new DownloadBatchPlanner(relay);

        relay.RejectRead = true;
        Assert.Empty(await planner.DiscoverBaseFolderAsync(default));
        Assert.All(relay.ListedPaths, path => Assert.Empty(path));
        relay.RejectRead = false;
        relay.HideMembers = true;
        Assert.Empty(await planner.DiscoverBaseFolderAsync(default));
        relay.HideMembers = false;
        relay.Duplicate = true;
        Assert.Empty(await planner.DiscoverBaseFolderAsync(default));
        relay.Duplicate = false;
        relay.ReplaceDuringRead = true;
        Assert.Empty(await planner.DiscoverBaseFolderAsync(default));
        relay.ReplaceDuringRead = false;
        var plan = Assert.Single(await planner.DiscoverBaseFolderAsync(default));
        Assert.Equal(batch, plan.Folder);
        Assert.Equal("batch-id", plan.DirectoryId);
        Assert.Equal("marker-id-replaced", plan.BaseFolderMarker!.ObjectId);
        Assert.Equal("photo.jpg", Assert.Single(plan.Files).RelativePath);
        Assert.All(relay.ListedPaths, path => Assert.True(path == "" || path == batch));
    }

    [Fact]
    public void BaseFolderReceiveIdentity_SurvivesRestartAndRejectsReplacedMarker()
    {
        const string batch = "20261210120000";
        const string task = "receive";
        var root = directory.CreateSubdirectory("base-journal");
        var payload = "synthetic"u8.ToArray();
        File.WriteAllBytes(Path.Combine(root.FullName, "photo.jpg"), payload);
        var relay = new BaseMarkerRelay(root.FullName) { MarkerName = batch + ".txt" };
        SeedBaseFolder(relay, batch, payload);
        DownloadBatchPlan plan;
        using (var state = StateSession.TryOpen(directory.FullName)!)
            plan = Assert.Single(DiscoverBaseFolder(state.Store, relay, task));

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        Assert.Equal(plan.BaseFolderMarker, Assert.Single(DiscoverBaseFolder(restarted.Store, relay, task)).BaseFolderMarker);
        relay.HideMembers = true;
        Assert.Empty(DiscoverBaseFolder(restarted.Store, relay, task));
        var store = restarted.Store;
        var landing = new WorkKey(WorkOperation.Landing, task, batch, "photo.jpg");
        var skipped = new LandingSkipIntent(relay.Scope, relay.LocalRoot, plan.DirectoryId,
            Assert.Single(plan.Files).ObjectId, landing.RelativePath, true, plan.BaseFolderMarker);
        Assert.True(store.TryRecordLandingSkip(landing, JsonSerializer.Serialize(skipped)));
        var cleanup = landing with { Operation = WorkOperation.Cleanup };
        relay.HideMembers = false;
        Assert.Equal(RelayCleanupStatus.Completed, CleanBaseMember(store, relay, landing));
        Assert.Equal(WorkStatus.Completed, store.Find(cleanup)!.Status);
        Assert.Equal(1, relay.MemberDeletes);
        Assert.Empty(Assert.Single(DiscoverBaseFolder(store, relay, task)).Files);
        relay.HideMembers = false;
        Assert.Empty(DiscoverBaseFolder(store, relay, task));
        relay.HideMembers = true;
        relay.ReplaceDuringRead = true;
        Assert.Empty(DiscoverBaseFolder(restarted.Store, relay, task));
        relay.ReplaceDuringRead = false;
        Assert.Empty(DiscoverBaseFolder(restarted.Store, relay, task));
    }

    private static void SeedBaseFolder(BaseMarkerRelay relay, string batch, byte[] payload)
    {
        relay.CopyAsync("photo.jpg", batch + "/photo.jpg", true, default).GetAwaiter().GetResult();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
        var manifest = BatchCompletion.Encode(batch, "batch-id", [new("photo.jpg", payload.Length, hash)]);
        try
        {
            relay.WriteBaseCompletionAsync(batch, manifest, default).GetAwaiter().GetResult();
        }
        catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
        {
        }
    }

    private static IReadOnlyList<DownloadBatchPlan> DiscoverBaseFolder(WorkStore store, BaseMarkerRelay relay, string task) =>
        new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, task))
            .DiscoverBaseFolderAsync(default).GetAwaiter().GetResult();

    private static RelayCleanupStatus CleanBaseMember(WorkStore store, BaseMarkerRelay relay, WorkKey landing) =>
        new DownloadRelayCleanup(store, relay).CleanAsync(landing.TaskId, landing.BatchId, landing.RelativePath, default)
            .GetAwaiter().GetResult();

    [Fact]
    public void BaseFolderFinalization_RequiresOriginalParentAndRecoversWithoutRepeatingWrite()
    {
        const string batch = "20261210120000";
        const string task = "receive";
        var root = directory.CreateSubdirectory("base-finalize");
        var payload = "synthetic"u8.ToArray();
        File.WriteAllBytes(Path.Combine(root.FullName, "photo.jpg"), payload);
        var relay = new BaseMarkerRelay(root.FullName) { MarkerName = batch + ".txt" };
        SeedBaseFolder(relay, batch, payload);
        using (var state = StateSession.TryOpen(directory.FullName)!)
        {
            var store = state.Store;
            var plan = Assert.Single(DiscoverBaseFolder(store, relay, task));
            Assert.Equal((0, 0), FinalizeBaseFolder(store, relay, task, "base-id"));
            var landing = new WorkKey(WorkOperation.Landing, task, batch, "photo.jpg");
            var skipped = new LandingSkipIntent(relay.Scope, relay.LocalRoot, plan.DirectoryId,
                Assert.Single(plan.Files).ObjectId, landing.RelativePath, true, plan.BaseFolderMarker);
            Assert.True(store.TryRecordLandingSkip(landing, JsonSerializer.Serialize(skipped)));
            Assert.Equal(RelayCleanupStatus.Completed, CleanBaseMember(store, relay, landing));
            Assert.Equal((0, 1), FinalizeBaseFolder(store, relay, task, "other-parent"));
            Assert.Equal(0, relay.MarkerDeletes);
            Assert.Equal((0, 1), FinalizeBaseFolder(store, relay, task, "base-id"));
            Assert.Equal(1, relay.MarkerDeletes);
        }

        using var restarted = StateSession.TryOpen(directory.FullName)!;
        relay.Duplicate = true; // A new object at the old name does not confirm the earlier write.
        Assert.Equal((0, 1), FinalizeBaseFolder(restarted.Store, relay, task, "base-id"));
        relay.Duplicate = false;
        Assert.Equal((1, 0), FinalizeBaseFolder(restarted.Store, relay, task, "base-id"));
        Assert.Equal(1, relay.MarkerDeletes);
    }

    private static (int, int) FinalizeBaseFolder(WorkStore store, BaseMarkerRelay relay, string task, string parent) =>
        new DownloadCompletionCleanup(store, relay, parent).RunAsync(task, default).GetAwaiter().GetResult();

    [Fact]
    public void BaseFolderYaml_EnablesPublicationAndRequiresFolderIdentityForAutomaticCleanup()
    {
        var receive = WriteReceiveYaml("receive-b", "incoming-b", "drive:relay/b", "rename");
        var content = File.ReadAllText(receive);
        File.WriteAllText(receive, content + "\n    baseFolderManifest: false\n");
        Assert.Throws<InvalidDataException>(() => ReceiveConfiguration.Load(receive));
        File.WriteAllText(receive, content + "\n");
        Assert.Null(ReceiveConfiguration.Load(receive).Tasks[1].BaseFolderId);
        File.WriteAllText(receive, "cleanupAfterReceive: true\n" + File.ReadAllText(receive));
        Assert.Throws<InvalidDataException>(() => ReceiveConfiguration.Load(receive));
        File.WriteAllText(receive, File.ReadAllText(receive).Replace("    destinationRoot: incoming-a", "    baseFolderId: base-a\n    destinationRoot: incoming-a") +
            "    baseFolderId: base-id\n");
        Assert.Equal("base-id", ReceiveConfiguration.Load(receive).Tasks[1].BaseFolderId);

        var source = directory.CreateSubdirectory("base-cycle");
        File.WriteAllText(Path.Combine(source.FullName, "photo.jpg"), "synthetic");
        var relay = new BaseMarkerRelay(source.FullName);
        var task = new ScanTask { TaskId = "upload", SourceRoot = source.FullName, DriveFolder = relay.Scope };
        using var state = StateSession.TryOpen(directory.FullName)!;
        var clock = new BatchClock();
        var plan = new UploadBatchPlanner(state.Store, clock).Plan(task)!;
        relay.MarkerName = plan.BatchId + ".txt";
        Assert.Equal(BatchPublicationStatus.NeedsReview, Assert.Single(RunUploadCycle(state.Store, relay, clock, task).Batches)
            .Publication!.Status);
        Assert.Equal(1, RunUploadCycle(state.Store, relay, clock, task).PublishedFiles);
        Assert.Equal(1, relay.Writes);
    }

    private sealed class BaseMarkerRelay(string root) : UploadRelay(root, "success"), IBaseFolderCompletionWriter,
        ICompletionCleanupRelay, IBaseFolderCleanupRelay, IDownloadCleanupRelay
    {
        private byte[]? marker;
        private string markerId = "marker-id";
        public string MarkerName { get; set; } = "";
        public int Writes { get; private set; }
        public bool Duplicate { get; set; }
        public bool ReplaceDuringRead { get; set; }
        public bool RejectRead { get; set; }
        public bool HideMembers { get; set; }
        public bool IncludeLegacyRoots { get; set; }
        public List<string> ListedPaths { get; } = [];
        public string LocalRoot => SourceRoot;
        public int MemberDeletes { get; private set; }
        public int MarkerDeletes { get; private set; }

        public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) => throw new NotSupportedException();

        public Task<bool> VerifyBatchParentAsync(CompletionCleanupIntent intent, CancellationToken token) =>
            Task.FromResult(intent.BaseFolderId == "base-id");

        public async Task DeleteCompletionAsync(CompletionCleanupIntent intent, CancellationToken token)
        {
            if (!await VerifyBatchParentAsync(intent, token))
                throw new CleanupWriteRejectedException();
            MarkerDeletes++;
            marker = null;
            throw new RcException("drive/trash", RcFailure.OutcomeUnknown);
        }

        public Task DeleteFileAsync(RelayCleanupTarget target, CancellationToken token)
        {
            Assert.NotNull(target.BaseFolderMarker);
            MemberDeletes++;
            HideMembers = true;
            return Task.CompletedTask;
        }

        public Task WriteBaseCompletionAsync(string batch, byte[] contents, CancellationToken token)
        {
            Assert.Equal(MarkerName, batch + ".txt");
            Writes++;
            marker = contents;
            return Task.FromException(new RcException("operations/copyfile", RcFailure.OutcomeUnknown));
        }

        public Task<byte[]> ReadBaseCompletionAsync(string batch, CancellationToken token)
        {
            if (RejectRead)
                throw new RcException("operations/copyfile", RcFailure.Rejected);
            if (ReplaceDuringRead)
                markerId += "-replaced";
            return Task.FromResult(marker!);
        }

        public override async Task<IReadOnlyList<RcItem>> ListPublicationAsync(string path, bool recurse, CancellationToken token)
        {
            ListedPaths.Add(path);
            var entries = await base.ListPublicationAsync(path, recurse, token);
            if (path != "" && HideMembers)
                return [];
            if (path == "" && IncludeLegacyRoots)
                entries = [.. entries, new("20261210110000_done", 0, true, "legacy-dir", null),
                    new("20261210100000", 0, true, "nested-done-dir", null)];
            if (path != "" || (!Duplicate && marker is null))
                return entries;
            var item = new RcItem(MarkerName, marker?.Length ?? 1, false, markerId, null);
            return Duplicate ? [.. entries, item, item with { ID = "duplicate-id" }] : [.. entries, item];
        }
    }

    private sealed class MarkerRelay(string root) : UploadRelay(root, "success"), IBatchCompletionWriter
    {
        private byte[]? marker;
        public int Writes { get; private set; }
        public bool LoseWriteResponse { get; init; } = true;
        public bool HideMember { get; set; }
        public bool PartialMarker { get; set; }

        public Task WriteCompletionAsync(string batch, byte[] contents, CancellationToken token)
        {
            Writes++;
            marker = contents;
            return LoseWriteResponse
                ? Task.FromException(new RcException("operations/copyfile", RcFailure.OutcomeUnknown))
                : Task.CompletedTask;
        }

        public Task<byte[]> ReadCompletionAsync(string batch, CancellationToken token) =>
            Task.FromResult(PartialMarker ? "{"u8.ToArray() : marker!);

        public override async Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken token)
        {
            var items = await base.ListPublicationAsync(directory, recurse, token);
            if (!recurse || marker is null)
                return items;
            var done = new RcItem("done.txt", PartialMarker ? 1 : marker.Length, false, "marker-id", null);
            return HideMember ? [done] : [.. items, done];
        }
    }

    private class UploadRelay(string root, string scenario) : IUploadPublicationRelay
    {
        private readonly List<RcItem> items = [];
        private string? batch;
        public List<string> Copies { get; } = [];
        public string Scope => "drive:relay/a";
        public string SourceRoot => root;
        public int Renames { get; private set; }
        public Action? BeforeRename { get; set; }

        public Task CopyAsync(string source, string destination, bool upload, CancellationToken cancellationToken)
        {
            Assert.True(upload);
            Copies.Add(destination);
            var separator = destination.IndexOf('/');
            batch = destination[..separator];
            Assert.Equal(source, destination[(separator + 1)..]);
            var path = Path.Combine(root, source);
            var payload = File.ReadAllBytes(path);
            var second = source == "nested/second.jpg";
            if (!(second && scenario == "lost-missing"))
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
                items.Add(new RcItem(source, payload.Length, false, "file", second && scenario == "missing-hash" ?
                    null : new() { ["sha256"] = hash }));
            }
            if (second && scenario == "changed")
                File.WriteAllText(path, "changed");
            if (second && scenario == "extra-file")
                items.Add(new RcItem("unexpected.jpg", 42, false, "unexpected", null));
            if (second && scenario is "lost-copied" or "lost-missing")
                throw new RcException("operations/copyfile", RcFailure.OutcomeUnknown);
            return Task.CompletedTask;
        }

        public Task RenameBatchAsync(string batchId, string directoryId, CancellationToken token)
        {
            BeforeRename?.Invoke();
            Assert.Equal(batchId, batch);
            Assert.Equal("batch-id", directoryId);
            Renames++;
            if (scenario != "rename-pending")
                batch += "_done";
            if (scenario is "rename-lost" or "rename-pending")
                throw new RcException("rename", RcFailure.OutcomeUnknown);
            return Task.CompletedTask;
        }

        public virtual Task<IReadOnlyList<RcItem>> ListPublicationAsync(string directory, bool recurse, CancellationToken cancellationToken)
        {
            IReadOnlyList<RcItem> result = recurse ? items : batch is null ? [] : [new(batch, -1, true, "batch-id", null)];
            return Task.FromResult(result);
        }

        public Task<RcCapabilities> ProbeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<RcItem>> ListAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RcItem?> StatAsync(string path, CancellationToken cancellationToken) => throw new NotSupportedException();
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
