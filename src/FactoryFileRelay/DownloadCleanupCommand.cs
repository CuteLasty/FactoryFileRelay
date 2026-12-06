using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class DownloadCleanupCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not (["download-cleanup", _, _] or ["download-cleanup", _, _, "--finalize"]) ||
            !TaskIdentity.IsValid(args[2]))
        {
            error.WriteLine("Usage: FactoryFileRelay download-cleanup <receive.yaml> <task-id> [--finalize]");
            return 2;
        }

        try
        {
            var config = ReceiveConfiguration.Load(args[1]);
            var task = config.Tasks.Find(item => item.TaskId.Equals(args[2], StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException("Receive task is not configured.");
            var token = Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN");
            if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            {
                error.WriteLine("A Drive access token is required in FFR_DRIVE_ACCESS_TOKEN.");
                return 2;
            }

            using var state = StateSession.TryOpen(config.StateDirectory, createIfMissing: false);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            using var api = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            var trash = new DriveConditionalTrash(api, _ => Task.FromResult(token));
            using var relay = new RcloneDownloadRelay(new Uri(config.RcEndpoint),
                Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "", Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "",
                task.DriveFolder, task.DestinationRoot, trash: trash);

            var cleanup = new DownloadRelayCleanup(state.Store, relay);
            var completed = 0;
            var needsReview = 0;
            var legacy = 0;
            foreach (var landing in state.Store.LandingsAwaitingCleanup(task.TaskId))
            {
                var target = DownloadRelayCleanup.ReadTarget(landing);
                if (target.Scope != relay.Scope)
                    continue;
                if (!target.CompletionMarker)
                {
                    legacy++;
                    continue;
                }
                try
                {
                    var result = cleanup.CleanAsync(task.TaskId, target.BatchId, target.RelativePath, CancellationToken.None)
                        .GetAwaiter().GetResult();
                    if (result == RelayCleanupStatus.Completed)
                        completed++;
                    else
                        needsReview++;
                }
                catch (RcException)
                {
                    needsReview++;
                }
            }
            var finalized = args.Length == 4
                ? new DownloadCompletionCleanup(state.Store, relay).RunAsync(task.TaskId, CancellationToken.None)
                    .GetAwaiter().GetResult()
                : (Completed: 0, NeedsReview: 0);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                taskId = task.TaskId, completed, needsReview, legacy,
                finalizedBatches = finalized.Completed, finalizationNeedsReview = finalized.NeedsReview,
            }));
            return needsReview == 0 && finalized.NeedsReview == 0 ? 0 : 4;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or UriFormatException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download cleanup stopped ({ex.GetType().Name}).");
            return 2;
        }
    }
}
