using System.Threading.Channels;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class ReceiveScheduleTests
{
    [Fact]
    public async Task WaitsAfterEachRoundAndContinuesAfterReportedRcFailure()
    {
        var clock = new ManualClock();
        using var cancellation = new CancellationTokenSource();
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rounds = Channel.CreateUnbounded<int>();
        var count = 0;
        using var output = new StringWriter();
        var config = new ReceiveConfiguration { Tasks = [new ReceiveTask { TaskId = "receive" }] };
        var interval = TimeSpan.FromSeconds(15);
        var schedule = ReceiveSchedule.RunAsync(interval, clock, Round, cancellation.Token);
        Assert.False(clock.Pending.Reader.TryRead(out _));
        Assert.Equal(1, count);

        firstMayFinish.SetResult();
        Assert.Equal(4, await rounds.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var timer = await clock.Pending.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(interval, timer.Due);
        Assert.Equal(1, count);
        timer.Fire();

        Assert.Equal(0, await rounds.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var waiting = await clock.Pending.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => schedule);
        waiting.Fire();
        Assert.Equal(2, count);

        async Task Round(CancellationToken token)
        {
            var number = Interlocked.Increment(ref count);
            var exit = await DownloadOnceCommand.RunTasksAsync(config, output, async (_, taskToken) =>
            {
                if (number == 1)
                {
                    await firstMayFinish.Task.WaitAsync(taskToken);
                    return new([], [], DownloadCycleFailure.Remote, RcFailure.Unavailable);
                }
                return new([], []);
            }, token);
            rounds.Writer.TryWrite(exit);
        }
    }

    [Fact]
    public async Task CancellationDuringRoundSkipsRemainingTasksAndDoesNotScheduleAnotherRound()
    {
        var clock = new ManualClock();
        using var cancellation = new CancellationTokenSource();
        var config = new ReceiveConfiguration { Tasks = [new() { TaskId = "one" }, new() { TaskId = "two" }] };
        var visited = new List<string>();
        var schedule = ReceiveSchedule.RunAsync(TimeSpan.FromSeconds(1), clock, token =>
            DownloadOnceCommand.RunTasksAsync(config, TextWriter.Null, (task, _) =>
            {
                visited.Add(task.TaskId);
                cancellation.Cancel();
                return Task.FromResult(new DownloadCycleResult([], []));
            }, token), cancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => schedule);
        Assert.Equal(new[] { "one" }, visited);
        Assert.False(clock.Pending.Reader.TryRead(out _));
    }

    private sealed class ManualClock : TimeProvider
    {
        public Channel<ManualTimer> Pending { get; } = Channel.CreateUnbounded<ManualTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            Pending.Writer.TryWrite(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan due) : ITimer
    {
        private int disposed;
        public TimeSpan Due { get; } = due;

        public void Fire()
        {
            if (Volatile.Read(ref disposed) == 0)
                callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref disposed, 1);
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
