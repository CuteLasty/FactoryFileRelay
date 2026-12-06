namespace FactoryFileRelay;

internal static class WorkerSchedule
{
    public static async Task RunAsync(TimeSpan interval, TimeProvider clock,
        Func<CancellationToken, Task> runRound, CancellationToken token)
    {
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(interval));

        while (true)
        {
            token.ThrowIfCancellationRequested();
            await runRound(token);
            await Task.Delay(interval, clock, token);
        }
    }
}
