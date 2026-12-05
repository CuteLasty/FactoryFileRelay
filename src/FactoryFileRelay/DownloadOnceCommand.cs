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

    private static int RunConfiguration(string path, TextWriter output, TextWriter error)
    {
        try
        {
            var config = ReceiveConfiguration.Load(path);
            var endpoint = new Uri(config.RcEndpoint, UriKind.Absolute);
            var user = Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "";
            var password = Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "";
            return RunTasksWithState(config, output, error, (store, task) =>
            {
                using var relay = new RcloneDownloadRelay(endpoint, user, password, task.DriveFolder, task.DestinationRoot);
                return new DownloadCycle(store, relay).RunAsync(task.TaskId, task.CollisionPolicy, CancellationToken.None)
                    .GetAwaiter().GetResult();
            });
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
        WithState(config.StateDirectory, error, store =>
        {
            var exit = 0;
            foreach (var task in config.Tasks)
                exit = Math.Max(exit, WriteSummary(run(store, task), output, task.TaskId));
            return exit;
        });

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

    private static int WriteSummary(DownloadCycleResult result, TextWriter output, string? taskId = null)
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
            ["skipped"] = skipped,
            ["previouslyFinalized"] = previouslyFinalized,
            ["incomplete"] = incomplete,
            ["awaitingCleanup"] = result.AwaitingCleanup.Count,
            ["discoveryFailure"] = result.DiscoveryFailure?.ToString(),
            ["discoveryRemoteFailure"] = result.DiscoveryRemoteFailure?.ToString(),
            ["reasons"] = reasons,
        };
        if (taskId is not null)
            summary["taskId"] = taskId;
        output.WriteLine(JsonSerializer.Serialize(summary));
        return incomplete != 0 || result.DiscoveryFailure is not null ? 4 : 0;
    }

    private static bool Contains(string parent, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(parent, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }
}
