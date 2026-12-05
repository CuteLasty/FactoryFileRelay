using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class ResetDiscoveryRetryCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is not ["reset-discovery-retry", var path, var taskId] || !TaskIdentity.IsValid(taskId))
        {
            error.WriteLine("Usage: FactoryFileRelay reset-discovery-retry <config.yaml> <task-id>");
            return 2;
        }

        try
        {
            var config = ReceiveConfiguration.Load(path);
            var task = config.Tasks.Find(candidate => candidate.TaskId.Equals(taskId, StringComparison.OrdinalIgnoreCase));
            if (task is null || config.DiscoveryRetry is null)
            {
                error.WriteLine("A configured receive task with a discovery retry budget is required.");
                return 2;
            }

            using var state = StateSession.TryOpen(config.StateDirectory, createIfMissing: false);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            var changed = DiscoveryRetryBudget.ResetExisting(state.Store, task.TaskId, task.DriveFolder);
            output.WriteLine(JsonSerializer.Serialize(new { taskId = task.TaskId, status = changed ? "reset" : "unchanged" }));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or UriFormatException or SqliteException or NotSupportedException)
        {
            error.WriteLine($"Discovery retry reset stopped ({ex.GetType().Name}).");
            return 2;
        }
    }
}
