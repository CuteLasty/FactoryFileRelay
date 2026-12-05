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
