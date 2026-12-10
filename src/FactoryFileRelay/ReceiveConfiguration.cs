namespace FactoryFileRelay;

internal sealed class ReceiveConfiguration
{
    public string RcEndpoint { get; set; } = "";
    public string StateDirectory { get; set; } = "";
    public int PollSeconds { get; set; } = 60;
    public int MaxParallel { get; set; } = 1;
    public bool CleanupAfterReceive { get; set; }
    public int DiscoveryMaxAttempts { get; set; }
    public int DiscoveryRetrySeconds { get; set; } = 60;
    public TransferLogOptions? RollingLog { get; set; }
    public List<ReceiveTask> Tasks { get; set; } = [];

    internal DiscoveryRetryPolicy? DiscoveryRetry => DiscoveryMaxAttempts == 0 ? null :
        new(DiscoveryMaxAttempts, TimeSpan.FromSeconds(DiscoveryRetrySeconds));

    public static ReceiveConfiguration Load(string path)
    {
        var config = ProjectYaml.Load<ReceiveConfiguration>(path);
        if (config?.Tasks is not { Count: > 0 })
            throw new InvalidDataException("At least one receive task is required.");
        if (config.PollSeconds is < 1 or > 86400)
            throw new InvalidDataException("pollSeconds must be between 1 and 86400.");
        if (config.MaxParallel is < 1 or > 32)
            throw new InvalidDataException("maxParallel must be between 1 and 32.");
        if (config.DiscoveryMaxAttempts is < 0 or > 1000 || config.DiscoveryRetrySeconds is < 1 or > 86400)
            throw new InvalidDataException("Invalid discovery retry limits.");
        config.RollingLog?.Validate();
        RcloneRc.ValidateEndpoint(new Uri(config.RcEndpoint, UriKind.Absolute));
        var baseDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        config.StateDirectory = ExistingDirectory(config.StateDirectory, baseDirectory);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var local = new List<string> { config.StateDirectory };
        var remote = new List<string>();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var task in config.Tasks)
        {
            if (task is null || !TaskIdentity.IsValid(task.TaskId) || !ids.Add(task.TaskId))
                throw new InvalidDataException("Receive task IDs must be valid and unique.");
            if (config.RollingLog is not null && task.TaskId.Length > 128)
                throw new InvalidDataException("Logged task IDs must be at most 128 characters.");
            task.DestinationRoot = ExistingDirectory(task.DestinationRoot, baseDirectory);
            if (local.Any(root => ScanConfiguration.Overlaps(root, task.DestinationRoot, Path.DirectorySeparatorChar, comparison)))
                throw new InvalidDataException("Receive destination roots and the state directory must be disjoint.");
            local.Add(task.DestinationRoot);

            if (string.IsNullOrWhiteSpace(task.DriveFolder) || task.DriveFolder.EndsWith(':'))
                throw new InvalidDataException("Receive tasks require a named remote with a dedicated folder.");
            RcloneRc.ValidateRoot(task.DriveFolder);
            if (remote.Any(root => ScanConfiguration.Overlaps(root, task.DriveFolder, '/', StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Receive Drive folders must be disjoint.");
            remote.Add(task.DriveFolder);
            if (task.BaseFolderId is { } baseFolderId && (!task.BaseFolderManifest || !DriveConditionalTrash.IsDriveId(baseFolderId)) ||
                config.CleanupAfterReceive && task.BaseFolderManifest && task.BaseFolderId is null)
                throw new InvalidDataException("Invalid Base Folder ID for the selected manifest and cleanup mode.");
            _ = task.CollisionPolicy;
        }
        return config;
    }

    private static string ExistingDirectory(string path, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("Receive directory is required.");
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, baseDirectory));
        DownloadStaging.VerifyLocalRoot(directory);
        return directory;
    }
}

internal sealed class ReceiveTask
{
    public string TaskId { get; set; } = "";
    public string DestinationRoot { get; set; } = "";
    public string DriveFolder { get; set; } = "";
    public string Collision { get; set; } = "rename";
    public bool BaseFolderManifest { get; set; }
    public string? BaseFolderId { get; set; }

    internal DownloadCollisionPolicy CollisionPolicy => Collision switch
    {
        "rename" => DownloadCollisionPolicy.Rename,
        "skip" => DownloadCollisionPolicy.Skip,
        "overwrite" => DownloadCollisionPolicy.Overwrite,
        _ => throw new InvalidDataException("Unsupported receive collision policy."),
    };
}
