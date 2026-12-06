using Xunit;

namespace FactoryFileRelay.Tests;

[Collection("Isolated Drive")]
public sealed class WindowsServiceCommandTests
{
    [Fact]
    public async Task HostStopCancelsActiveWorkAndReleasesLockForRestart()
    {
        var directory = Directory.CreateTempSubdirectory("ffr-service-host-");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var key = new WorkKey(WorkOperation.Landing, "receive", "123", "synthetic.bin");
            using var output = new StringWriter();
            var running = WindowsServiceCommand.RunHostAsync(token =>
            {
                using var state = StateSession.TryOpen(directory.FullName)!;
                Assert.True(state.Store.TryBegin(key, "saved-intent"));
                started.SetResult();
                token.WaitHandle.WaitOne();
                token.ThrowIfCancellationRequested();
                return 0;
            }, output, token: stop.Token);

            await started.Task.WaitAsync(stop.Token);
            Assert.Null(StateSession.TryOpen(directory.FullName));
            await stop.CancelAsync();
            Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("", output.ToString());

            using var restarted = StateSession.TryOpen(directory.FullName)!;
            Assert.Equal(WorkStatus.Pending, restarted.Store.Find(key)?.Status);
            Assert.Equal("saved-intent", restarted.Store.Find(key)?.Intent);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HostReturnsWorkerExitCodeWhenStartupFails()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(3, await WindowsServiceCommand.RunHostAsync(_ => 3, TextWriter.Null, token: timeout.Token));
    }

    [Fact]
    public void ServiceRequiresAbsolutePathsAndScheduledWorkers()
    {
        var path = Path.GetFullPath("receive.yaml");
        Assert.True(WindowsServiceCommand.TryGetWorker(
            ["windows-service", "RelayReceive", "download-watch", path], out var name, out var args));
        Assert.Equal("RelayReceive", name);
        Assert.Equal(new[] { "download-watch", path }, args);
        Assert.False(WindowsServiceCommand.TryGetWorker(
            ["windows-service", "RelayReceive", "download-watch", "receive.yaml"], out _, out _));
        Assert.False(WindowsServiceCommand.TryGetWorker(
            ["windows-service", "RelayReceive", "download-watch", path, "--stop-on-eof"], out _, out _));
        Assert.False(WindowsServiceCommand.TryGetWorker(
            ["windows-service", "RelayReceive", "download-once", path], out _, out _));
    }
}
