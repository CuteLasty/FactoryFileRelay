using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadOnceCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length is not (6 or 7) || !TaskIdentity.IsValid(args[3]) ||
            (args.Length == 7 && args[6] is not ("rename" or "skip" or "overwrite")))
        {
            error.WriteLine("Usage: FactoryFileRelay download-once <loopback-url> <remote:folder> <task-id> <destination-dir> <state-dir> [rename|skip|overwrite]");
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

    internal static int RunWithState(string stateDirectory, TextWriter output, TextWriter error,
        Func<WorkStore, DownloadCycleResult> run)
    {
        // Keep acquisition and release of the process mutex on this thread.
        using var state = StateSession.TryOpen(stateDirectory);
        if (state is null)
        {
            error.WriteLine("Another FactoryFileRelay worker is running.");
            return 3;
        }

        var result = run(state.Store);
        var delivered = result.Files.Count(file => file.Landing?.Status == DownloadLandingStatus.Delivered);
        var skipped = result.Files.Count(file => file.Landing?.Status == DownloadLandingStatus.Skipped);
        var incomplete = result.Files.Count - delivered - skipped;
        var reasons = result.Files.Where(file => file.Landing?.Status is not (DownloadLandingStatus.Delivered or DownloadLandingStatus.Skipped))
            .GroupBy(file => file.RemoteFailure?.ToString() ?? file.Failure?.ToString() ??
                file.Landing?.StagingStatus?.ToString() ?? file.Landing?.Status.ToString() ?? "Unknown")
            .ToDictionary(group => group.Key, group => group.Count());
        output.WriteLine(JsonSerializer.Serialize(new
        {
            delivered, skipped, incomplete, awaitingCleanup = result.AwaitingCleanup.Count,
            discoveryFailure = result.DiscoveryFailure?.ToString(),
            discoveryRemoteFailure = result.DiscoveryRemoteFailure?.ToString(),
            reasons,
        }));
        return incomplete != 0 || result.DiscoveryFailure is not null ? 4 : 0;
    }

    private static bool Contains(string parent, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(parent, comparison) || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, comparison);
    }
}
