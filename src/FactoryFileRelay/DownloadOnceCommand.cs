using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadOnceCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 2)
            return RunConfiguration(args[1], output, error);

        if (args.Length is not (6 or 7) || !TaskIdentity.IsValid(args[3]) ||
            (args.Length == 7 && args[6] is not ("rename" or "skip" or "overwrite")))
        {
            error.WriteLine("Usage: FactoryFileRelay download-once <config.yaml> | download-once <loopback-url> <remote:folder> <task-id> <destination-dir> <state-dir> [rename|skip|overwrite]");
            return 2;
        }

        try
        {
            var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[4]));
            var stateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[5]));
            if (Contains(destination, stateDirectory) || Contains(stateDirectory, destination))
                throw new ArgumentException("Destination and state directories must be disjoint.");
            DownloadStaging.VerifyLocalRoot(stateDirectory);
            var policy = args.Length == 6 ? DownloadCollisionPolicy.Rename : Enum.Parse<DownloadCollisionPolicy>(args[6], true);
            return RunWithState(stateDirectory, output, error, store =>
            {
                using var relay = new RcloneDownloadRelay(new Uri(args[1]), Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
                    Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", args[2], destination);
                return new DownloadCycle(store, relay).RunAsync(args[3], policy, CancellationToken.None).GetAwaiter().GetResult();
            });
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download cycle stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    public static int Watch(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (args is not (["download-watch", _] or ["download-watch", _, "--stop-on-eof"]))
        {
            error.WriteLine("Usage: FactoryFileRelay download-watch <config.yaml> [--stop-on-eof]");
            return 2;
        }
        var stopOnEof = args.Length == 3;
        if (stopOnEof && !Console.IsInputRedirected)
        {
            error.WriteLine("--stop-on-eof requires redirected standard input.");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            if (stopOnEof)
                _ = Task.Run(() => StopOnInputClose(stop));
            return RunConfiguration(args[1], output, error, clock, stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static void StopOnInputClose(CancellationTokenSource stop)
    {
        using var input = Console.OpenStandardInput();
        var buffer = new byte[256];
        try
        {
            while (input.Read(buffer) != 0) { }
        }
        catch (IOException)
        {
            // A broken control pipe also ends the supervised worker.
        }

        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker already exited through another stop path.
        }
    }

    private static int RunConfiguration(string path, TextWriter output, TextWriter error,
        TimeProvider? watchClock = null, CancellationToken token = default)
    {
        try
        {
            var config = ReceiveConfiguration.Load(path);
            var endpoint = new Uri(config.RcEndpoint, UriKind.Absolute);
            var user = Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "";
            var password = Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "";
            return WithState(config.StateDirectory, error, store =>
            {
                var log = config.RollingLog is null ? null : new ReceiveRollingLog(config.StateDirectory, config.RollingLog);
                Task<int> Round(CancellationToken roundToken) => RunTasksAsync(config, output, async (task, taskToken) =>
                {
                    using var relay = new RcloneDownloadRelay(endpoint, user, password, task.DriveFolder, task.DestinationRoot);
                    return await new DownloadCycle(store, relay, config.DiscoveryRetry, watchClock)
                        .RunAsync(task.TaskId, task.CollisionPolicy, taskToken);
                }, roundToken, log, watchClock);

                if (watchClock is null)
                    return Round(token).GetAwaiter().GetResult();

                ReceiveSchedule.RunAsync(TimeSpan.FromSeconds(config.PollSeconds), watchClock, Round, token)
                    .GetAwaiter().GetResult();
                return 0;
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or IOException or InvalidDataException or
            UnauthorizedAccessException or NotSupportedException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download configuration or cycle stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    internal static int RunTasksWithState(ReceiveConfiguration config, TextWriter output, TextWriter error,
        Func<WorkStore, ReceiveTask, DownloadCycleResult> run) =>
        WithState(config.StateDirectory, error, store => RunTasksAsync(config, output,
            (task, _) => Task.FromResult(run(store, task)), CancellationToken.None).GetAwaiter().GetResult());

    internal static async Task<int> RunTasksAsync(ReceiveConfiguration config, TextWriter output,
        Func<ReceiveTask, CancellationToken, Task<DownloadCycleResult>> run, CancellationToken token,
        ReceiveRollingLog? log = null, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var exit = 0;
        foreach (var task in config.Tasks)
        {
            token.ThrowIfCancellationRequested();
            var started = clock.GetTimestamp();
            var result = await run(task, token);
            exit = Math.Max(exit, WriteSummary(result, output, task.TaskId, log, clock.GetUtcNow(), clock.GetElapsedTime(started)));
        }
        return exit;
    }

    internal static int RunWithState(string stateDirectory, TextWriter output, TextWriter error,
        Func<WorkStore, DownloadCycleResult> run) =>
        WithState(stateDirectory, error, store => WriteSummary(run(store), output));

    private static int WithState(string stateDirectory, TextWriter error, Func<WorkStore, int> run)
    {
        // Keep acquisition and release of the process mutex on this thread.
        using var state = StateSession.TryOpen(stateDirectory);
        if (state is null)
        {
            error.WriteLine("Another FactoryFileRelay worker is running.");
            return 3;
        }

        return run(state.Store);
    }

    private static int WriteSummary(DownloadCycleResult result, TextWriter output, string? taskId = null,
        ReceiveRollingLog? log = null, DateTimeOffset at = default, TimeSpan elapsed = default)
    {
        var previouslyFinalized = result.Files.Count(file => file.PreviouslyFinalized);
        var delivered = result.Files.Count(file => !file.PreviouslyFinalized && file.Landing?.Status == DownloadLandingStatus.Delivered);
        var skipped = result.Files.Count(file => !file.PreviouslyFinalized && file.Landing?.Status == DownloadLandingStatus.Skipped);
        var incomplete = result.Files.Count - delivered - skipped - previouslyFinalized;
        var reasons = result.Files.Where(file => file.Landing?.Status is not (DownloadLandingStatus.Delivered or DownloadLandingStatus.Skipped))
            .GroupBy(file => file.RemoteFailure?.ToString() ?? file.Failure?.ToString() ??
                file.Landing?.StagingStatus?.ToString() ?? file.Landing?.Status.ToString() ?? "Unknown")
            .ToDictionary(group => group.Key, group => group.Count());
        var summary = new Dictionary<string, object?>
        {
            ["delivered"] = delivered,
            ["deliveredBytes"] = result.Files.Sum(file => (decimal)file.DeliveredBytes),
            ["skipped"] = skipped,
            ["previouslyFinalized"] = previouslyFinalized,
            ["incomplete"] = incomplete,
            ["awaitingCleanup"] = result.AwaitingCleanup.Count,
            ["reconciledCleanup"] = result.ReconciledCleanup,
            ["discoveryFailure"] = result.DiscoveryFailure?.ToString(),
            ["discoveryRemoteFailure"] = result.DiscoveryRemoteFailure?.ToString(),
            ["reasons"] = reasons,
        };
        if (taskId is not null)
            summary["taskId"] = taskId;
        output.WriteLine(JsonSerializer.Serialize(summary));
        output.Flush();
        log?.Append(summary, at, elapsed);
        return incomplete != 0 || result.DiscoveryFailure is not null ? 4 : 0;
    }

    private static bool Contains(string parent, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(parent, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }
}
