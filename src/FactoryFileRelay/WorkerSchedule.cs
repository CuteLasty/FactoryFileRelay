namespace FactoryFileRelay;

internal static class WorkerSchedule
{
    public static async Task<TResult[]> RunParallelAsync<TTask, TResult>(IReadOnlyList<TTask> tasks, int parallelism,
        Func<TTask, CancellationToken, Task<TResult>> runTask, CancellationToken token)
    {
        var results = new TResult[tasks.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, tasks.Count),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = token },
            async (index, taskToken) => results[index] = await runTask(tasks[index], taskToken));
        return results;
    }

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
