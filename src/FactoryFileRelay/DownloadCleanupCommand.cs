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
            if (task.BaseFolderManifest && task.BaseFolderId is null)
                throw new InvalidDataException("Base Folder cleanup requires a configured Drive folder ID.");
            var accessToken = DriveAccessTokenSource.FromEnvironment();

            using var state = StateSession.TryOpen(config.StateDirectory, createIfMissing: false);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            using var api = DriveConditionalTrash.CreateClient();
            var trash = new DriveConditionalTrash(api, accessToken);
            using var relay = new RcloneDownloadRelay(new Uri(config.RcEndpoint),
                Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "", Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "",
                task.DriveFolder, task.DestinationRoot, trash: trash);

            var result = new DownloadCleanupCycle(state.Store, relay, task.BaseFolderId).RunAsync(task.TaskId, args.Length == 4, CancellationToken.None)
                .GetAwaiter().GetResult();
            output.WriteLine(JsonSerializer.Serialize(new
            {
                taskId = task.TaskId, completed = result.Completed, needsReview = result.NeedsReview, legacy = result.Legacy,
                finalizedBatches = result.FinalizedBatches, finalizationNeedsReview = result.FinalizationNeedsReview,
                finalizationFailure = result.FinalizationFailure?.ToString(),
            }));
            return result.Incomplete ? 4 : 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or UriFormatException or SqliteException or InvalidOperationException or JsonException)
        {
            error.WriteLine($"Download cleanup stopped ({ex.GetType().Name}).");
            return 2;
        }
    }
}
