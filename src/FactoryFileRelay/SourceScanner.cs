namespace FactoryFileRelay;

internal sealed class SourceScanner(TimeProvider clock)
{
    public IEnumerable<ScanCandidate> Scan(ScanTask task)
    {
        var now = clock.GetUtcNow();
        var wait = TimeSpan.FromMinutes(task.WaitMinutes);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(task.SourceRoot));

        for (DirectoryInfo? ancestor = pending.Peek(); ancestor is not null; ancestor = ancestor.Parent)
        {
            if ((File.GetAttributes(ancestor.FullName) & FileAttributes.ReparsePoint) != 0)
                throw task.Invalid("sourceRoot", "must not traverse a symbolic link or junction");
        }

        while (pending.TryPop(out var directory))
        {
            if ((File.GetAttributes(directory.FullName) & FileAttributes.ReparsePoint) != 0)
                continue;

            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (entry is DirectoryInfo child)
                {
                    if (!child.Name.Equals(UploadSourceCleanup.HoldingDirectory, StringComparison.OrdinalIgnoreCase))
                        pending.Push(child);
                    continue;
                }

                var relative = Path.GetRelativePath(task.SourceRoot, entry.FullName)
                    .Replace(Path.DirectorySeparatorChar, '/');
                if (now - entry.LastWriteTimeUtc >= wait &&
                    !task.ExcludeRules.Any(rule => rule.IsMatch(relative)) &&
                    (task.IncludeRules.Length == 0 || task.IncludeRules.Any(rule => rule.IsMatch(relative))))
                    yield return new ScanCandidate(task.TaskId, relative);
            }
        }
    }
}

internal sealed record ScanCandidate(string TaskId, string RelativePath);
