namespace FactoryFileRelay;

internal sealed record UploadBatchPlan(string BatchId, string SourceRoot, string DriveFolder, string[] Members);

internal sealed class UploadBatchPlanner(WorkStore store, TimeProvider clock)
{
    public UploadBatchPlan? Plan(ScanTask task)
    {
        var paths = new SourceScanner(clock).Scan(task)
            .Select(candidate => candidate.RelativePath).Order(StringComparer.Ordinal).ToArray();
        foreach (var path in paths)
        {
            RcloneRc.ValidatePath(path);
            if (BatchCompletion.IsReservedPath(path))
                throw new InvalidDataException("The root completion filename is reserved.");
        }
        if (paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException($"Task '{task.TaskId}': ambiguous upload paths.");

        return paths.Length == 0 ? null :
            store.PlanUploadBatch(task.TaskId, task.SourceRoot, task.DriveFolder, clock.GetUtcNow(), paths);
    }
}
