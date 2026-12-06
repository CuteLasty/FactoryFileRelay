using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal enum WorkOperation { Upload, Landing, Cleanup, Publication, UploadBatch, UploadTransfer, LandingRename, LandingReplace, DiscoveryRetry, SourceCleanup, ReceiveManifest, CompletionCleanup }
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
    public bool TryBegin(WorkKey key, string intent) => TryBegin(key, intent, null);

    public bool TryReplacePendingLandingIntent(WorkRecord previous, string intent)
    {
        if (previous.Key.Operation != WorkOperation.Landing || previous.Status != WorkStatus.Pending)
            throw new ArgumentException("Expected a pending landing record.", nameof(previous));
        using var command = ForKey(previous.Key, """
            UPDATE work SET intent = $intent
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
                AND status = 'Pending' AND intent = $previous
                AND NOT EXISTS (
                    SELECT 1 FROM work WHERE task_id = $task AND batch_id = $batch AND relative_path = $path
                        AND operation IN ('LandingRename', 'LandingReplace', 'Cleanup')
                )
            """);
        command.Parameters.AddWithValue("$intent", intent);
        command.Parameters.AddWithValue("$previous", previous.Intent);
        return command.ExecuteNonQuery() == 1;
    }

    public void SaveDiscoveryRetry(WorkKey key, DiscoveryRetryState state)
    {
        if (key.Operation != WorkOperation.DiscoveryRetry)
            throw new ArgumentException("Expected a discovery retry key.", nameof(key));
        using var command = ForKey(key, """
            INSERT INTO work (operation, task_id, batch_id, relative_path, intent, status)
            VALUES ($operation, $task, $batch, $path, $intent, 'Pending')
            ON CONFLICT (operation, task_id, batch_id, relative_path) DO UPDATE SET intent = excluded.intent
            """);
        command.Parameters.AddWithValue("$intent", JsonSerializer.Serialize(state));
        command.ExecuteNonQuery();
    }

    public bool ResetExistingDiscoveryRetry(WorkKey key)
    {
        if (key.Operation != WorkOperation.DiscoveryRetry)
            throw new ArgumentException("Expected a discovery retry key.", nameof(key));
        using var command = ForKey(key, """
            UPDATE work SET intent = $reset
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
                AND intent <> $reset
            """);
        command.Parameters.AddWithValue("$reset", JsonSerializer.Serialize(DiscoveryRetryState.Cleared));
        return command.ExecuteNonQuery() == 1;
    }

    public bool TryRecordLandingSkip(WorkKey key, string intent)
    {
        if (key.Operation != WorkOperation.Landing)
            throw new ArgumentException("Skip requires a landing key.", nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(intent);
        using var command = ForKey(key, """
            INSERT INTO work (operation, task_id, batch_id, relative_path, intent, status)
            VALUES ($operation, $task, $batch, $path, $intent, 'Skipped')
            ON CONFLICT (operation, task_id, batch_id, relative_path) DO NOTHING
            """);
        command.Parameters.AddWithValue("$intent", intent);
        return command.ExecuteNonQuery() == 1;
    }

    private bool TryBegin(WorkKey key, string intent, SqliteTransaction? transaction)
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
        command.Transaction = transaction;
        return command.ExecuteNonQuery() == 1;
    }

    public UploadBatchPlan? PlanUploadBatch(string taskId, string sourceRoot, string driveFolder,
        DateTimeOffset timestamp, IReadOnlyList<string> paths)
    {
        using var transaction = connection.BeginTransaction();
        string batchId;
        WorkKey batchKey;
        // Advance the timestamp by one tick when the clock repeats or moves backwards
        // into an occupied batch ID. A reserved ID is never reused for this task.
        do
        {
            batchId = timestamp.UtcDateTime.ToString("yyyyMMddHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture);
            batchKey = new WorkKey(WorkOperation.UploadBatch, taskId, batchId, "");
            if (Find(batchKey, transaction) is null &&
                Find(new WorkKey(WorkOperation.Publication, taskId, batchId, ""), transaction) is null &&
                !HasUploadAssignment(taskId, batchId, transaction))
                break;
            timestamp = timestamp.AddTicks(1);
        } while (true);

        var members = paths.Where(path =>
            TryBegin(new WorkKey(WorkOperation.Upload, taskId, "", path), batchId, transaction)).ToArray();
        if (members.Length == 0)
            return null;

        var plan = new UploadBatchPlan(batchId, sourceRoot, driveFolder, members);
        if (!TryBegin(batchKey, JsonSerializer.Serialize(plan), transaction))
            throw new InvalidOperationException("Upload batch ID was already reserved.");
        transaction.Commit();
        return plan;
    }

    public UploadBatchPlan? FindUploadBatch(string taskId, string batchId)
    {
        var record = Find(new WorkKey(WorkOperation.UploadBatch, taskId, batchId, ""));
        return record is null ? null : ReadUploadBatch(record.Intent);
    }

    public IReadOnlyList<UploadBatchPlan> PendingUploadBatches(string taskId) =>
        ReadUploadBatches(taskId, """
            SELECT intent FROM work WHERE operation = 'UploadBatch' AND task_id = $task AND status = 'Pending'
            ORDER BY batch_id
            """);

    public IReadOnlyList<UploadBatchPlan> UploadBatchesAwaitingSourceCleanup(string taskId) =>
        ReadUploadBatches(taskId, """
            SELECT batch.intent FROM work AS batch
            JOIN work AS publication ON publication.task_id = batch.task_id AND publication.batch_id = batch.batch_id
                AND publication.operation = 'Publication' AND publication.status = 'Completed'
            WHERE batch.operation = 'UploadBatch' AND batch.task_id = $task AND batch.status = 'Completed'
                AND EXISTS (
                    SELECT 1 FROM work AS member WHERE member.operation = 'Upload' AND member.task_id = batch.task_id
                        AND member.intent = batch.batch_id AND NOT EXISTS (
                            SELECT 1 FROM work AS cleanup WHERE cleanup.operation = 'SourceCleanup'
                                AND cleanup.task_id = batch.task_id AND cleanup.batch_id = batch.batch_id
                                AND cleanup.relative_path = member.relative_path AND cleanup.status = 'Completed'
                        )
                )
            ORDER BY batch.batch_id
            """);

    private IReadOnlyList<UploadBatchPlan> ReadUploadBatches(string taskId, string sql)
    {
        if (!TaskIdentity.IsValid(taskId))
            throw new ArgumentException("Invalid task ID.", nameof(taskId));
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$task", taskId);
        using var reader = command.ExecuteReader();
        var batches = new List<UploadBatchPlan>();
        while (reader.Read())
            batches.Add(ReadUploadBatch(reader.GetString(0)));
        return batches;
    }

    public IReadOnlyList<WorkRecord> PendingDownloadLandings(string taskId)
    {
        if (!TaskIdentity.IsValid(taskId))
            throw new ArgumentException("Invalid task ID.", nameof(taskId));
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT batch_id, relative_path, intent, status
            FROM work
            WHERE operation = 'Landing' AND task_id = $task AND status IN ('Pending', 'NeedsReview')
            ORDER BY batch_id, relative_path
            """;
        command.Parameters.AddWithValue("$task", taskId);
        return ReadLandings(command, taskId);
    }

    public IReadOnlyList<WorkRecord> LandingsAwaitingCleanup(string taskId, bool onlyStarted = false)
    {
        if (!TaskIdentity.IsValid(taskId))
            throw new ArgumentException("Invalid task ID.", nameof(taskId));
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT landing.batch_id, landing.relative_path, landing.intent, landing.status
            FROM work AS landing
            WHERE landing.operation = 'Landing' AND landing.task_id = $task
                AND landing.status IN ('Completed', 'Skipped')
                AND NOT EXISTS (
                    SELECT 1 FROM work AS cleanup WHERE cleanup.operation = 'Cleanup' AND cleanup.task_id = landing.task_id
                        AND cleanup.batch_id = landing.batch_id AND cleanup.relative_path = landing.relative_path
                        AND cleanup.status = 'Completed'
                )
                AND ($onlyStarted = 0 OR EXISTS (
                    SELECT 1 FROM work AS cleanup WHERE cleanup.operation = 'Cleanup' AND cleanup.task_id = landing.task_id
                        AND cleanup.batch_id = landing.batch_id AND cleanup.relative_path = landing.relative_path
                        AND cleanup.status = 'Pending'
                ))
            ORDER BY landing.batch_id, landing.relative_path
            """;
        command.Parameters.AddWithValue("$task", taskId);
        command.Parameters.AddWithValue("$onlyStarted", onlyStarted ? 1 : 0);
        return ReadLandings(command, taskId);
    }

    private static IReadOnlyList<WorkRecord> ReadLandings(SqliteCommand command, string taskId)
    {
        using var reader = command.ExecuteReader();
        var records = new List<WorkRecord>();
        while (reader.Read())
        {
            var key = new WorkKey(WorkOperation.Landing, taskId, reader.GetString(0), reader.GetString(1));
            records.Add(new WorkRecord(key, reader.GetString(2), Enum.Parse<WorkStatus>(reader.GetString(3))));
        }
        return records;
    }

    private static UploadBatchPlan ReadUploadBatch(string intent) => JsonSerializer.Deserialize<UploadBatchPlan>(intent)
        ?? throw new InvalidDataException("Saved upload batch is invalid.");

    private bool HasUploadAssignment(string taskId, string batchId, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM work WHERE operation = 'Upload' AND task_id = $task AND intent = $batch LIMIT 1";
        command.Parameters.AddWithValue("$task", taskId);
        command.Parameters.AddWithValue("$batch", batchId);
        return command.ExecuteScalar() is not null;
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

    public bool TryDiscardUnsentCleanup(WorkKey key)
    {
        if (key.Operation is not (WorkOperation.Cleanup or WorkOperation.CompletionCleanup))
            throw new ArgumentException("Expected a relay cleanup key.", nameof(key));
        using var command = ForKey(key, """
            DELETE FROM work
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
                AND status = 'Pending'
            """);
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<WorkRecord> PendingCompletionCleanups(string taskId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT batch_id, intent FROM work
            WHERE operation = 'CompletionCleanup' AND task_id = $task AND status = 'Pending'
            ORDER BY batch_id
            """;
        command.Parameters.AddWithValue("$task", taskId);
        using var reader = command.ExecuteReader();
        var records = new List<WorkRecord>();
        while (reader.Read())
            records.Add(new(new(WorkOperation.CompletionCleanup, taskId, reader.GetString(0), ""),
                reader.GetString(1), WorkStatus.Pending));
        return records;
    }

    public WorkRecord? Find(WorkKey key) => Find(key, null);

    private WorkRecord? Find(WorkKey key, SqliteTransaction? transaction)
    {
        using var command = ForKey(key, """
            SELECT intent, status FROM work
            WHERE operation = $operation AND task_id = $task AND batch_id = $batch AND relative_path = $path
            """);
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        return reader.Read() ? new WorkRecord(key, reader.GetString(0), Enum.Parse<WorkStatus>(reader.GetString(1))) : null;
    }

    private SqliteCommand ForKey(WorkKey key, string sql)
    {
        if (!Enum.IsDefined(key.Operation) || !TaskIdentity.IsValid(key.TaskId) ||
            (key.Operation == WorkOperation.Upload ? key.BatchId != "" : string.IsNullOrWhiteSpace(key.BatchId)) ||
            (key.Operation is WorkOperation.Publication or WorkOperation.UploadBatch or WorkOperation.ReceiveManifest or WorkOperation.CompletionCleanup
                ? key.RelativePath != "" : string.IsNullOrWhiteSpace(key.RelativePath)))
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
