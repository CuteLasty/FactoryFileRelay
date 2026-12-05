using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal enum WorkOperation { Upload, Landing, Cleanup, Publication }
internal enum WorkStatus { Pending, Completed, NeedsReview, Skipped }

internal sealed record WorkKey(WorkOperation Operation, string TaskId, string BatchId, string RelativePath);
internal sealed record WorkRecord(WorkKey Key, string Intent, WorkStatus Status);

internal sealed class WorkStore(SqliteConnection connection)
{
    public static void Initialize(SqliteConnection connection, bool initialize)
    {
        using var command = connection.CreateCommand();
        if (initialize)
        {
            using var transaction = connection.BeginTransaction();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE work (
                    operation TEXT NOT NULL,
                    task_id TEXT NOT NULL COLLATE NOCASE,
                    batch_id TEXT NOT NULL,
                    relative_path TEXT NOT NULL,
                    intent TEXT NOT NULL,
                    status TEXT NOT NULL CHECK(status IN ('Pending', 'Completed', 'NeedsReview', 'Skipped')),
                    PRIMARY KEY (operation, task_id, batch_id, relative_path)
                );
                PRAGMA application_id = 1179013714;
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
            command.Transaction = null;
        }

        command.CommandText = "PRAGMA application_id";
        var applicationId = (long)command.ExecuteScalar()!;
        command.CommandText = "PRAGMA user_version";
        var version = (long)command.ExecuteScalar()!;
        command.CommandText = "PRAGMA quick_check";
        if (applicationId != 1179013714 || version != 1 || !Equals(command.ExecuteScalar(), "ok"))
            throw new InvalidDataException("State database has an invalid format or unsupported schema version.");

        command.CommandText = "SELECT operation, task_id, batch_id, relative_path, intent, status FROM work LIMIT 0";
        using var reader = command.ExecuteReader();
    }

    // For uploads, BatchId is empty and Intent carries the original batch assignment.
    // Landing intents carry the selected target information. Cleanup uses the same relay key.
    public bool TryBegin(WorkKey key, string intent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        using var command = ForKey(key, """
            INSERT INTO work (operation, task_id, batch_id, relative_path, intent, status)
            SELECT $operation, $task, $batch, $path, $intent, 'Pending'
            WHERE $operation <> 'Cleanup' OR EXISTS (
                SELECT 1 FROM work WHERE operation = 'Landing' AND task_id = $task
                    AND batch_id = $batch AND relative_path = $path AND status IN ('Completed', 'Skipped')
            )
            ON CONFLICT (operation, task_id, batch_id, relative_path) DO NOTHING
            """);
        command.Parameters.AddWithValue("$intent", intent);
        return command.ExecuteNonQuery() == 1;
    }

    public bool TrySaveResult(WorkKey key, WorkStatus result)
    {
        if (result is not (WorkStatus.Completed or WorkStatus.NeedsReview or WorkStatus.Skipped) ||
            (result == WorkStatus.Skipped && key.Operation != WorkOperation.Landing))
            throw new ArgumentOutOfRangeException(nameof(result));

        using var command = ForKey(key, """
            UPDATE work SET status = $result
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
                AND status = 'Pending'
            """);
        command.Parameters.AddWithValue("$result", result.ToString());
        return command.ExecuteNonQuery() == 1;
    }

    public WorkRecord? Find(WorkKey key)
    {
        using var command = ForKey(key, """
            SELECT intent, status FROM work
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
            """);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new WorkRecord(key, reader.GetString(0), Enum.Parse<WorkStatus>(reader.GetString(1))) : null;
    }

    private SqliteCommand ForKey(WorkKey key, string sql)
    {
        if (!Enum.IsDefined(key.Operation) || !TaskIdentity.IsValid(key.TaskId) ||
            (key.Operation == WorkOperation.Upload ? key.BatchId != "" : string.IsNullOrWhiteSpace(key.BatchId)) ||
            (key.Operation == WorkOperation.Publication ? key.RelativePath != "" : string.IsNullOrWhiteSpace(key.RelativePath)))
            throw new ArgumentException("Invalid work key.", nameof(key));

        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$operation", key.Operation.ToString());
        command.Parameters.AddWithValue("$task", key.TaskId);
        command.Parameters.AddWithValue("$batch", key.BatchId);
        command.Parameters.AddWithValue("$path", key.RelativePath);
        return command;
    }
}
