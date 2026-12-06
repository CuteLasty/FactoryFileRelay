namespace FactoryFileRelay;

public static class Program
{
    public static int Main(string[] args) => CliApplication.Run(args, Console.Out, Console.Error);
}

public static class CliApplication
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
        => Run(args, output, error, TimeProvider.System);

    internal static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (args.Length == 0)
        {
            output.WriteLine("FactoryFileRelay");
            return 0;
        }

        if (args is ["state-check", _] or ["state-check", _, "--hold"])
            return CheckState(args[1], args.Length == 3, output, error);

        if (args is ["rc-probe", var endpoint, var remote])
            return ProbeRc(endpoint, remote, output, error);

        if (args[0] == "download-once")
            return DownloadOnceCommand.Run(args, output, error);

        if (args[0] == "download-watch")
            return DownloadOnceCommand.Watch(args, output, error, clock);

        if (args[0] == "download-cleanup")
            return DownloadCleanupCommand.Run(args, output, error);

        if (args[0] == "download-retry")
            return DownloadRetryCommand.Run(args, output, error);

        if (args[0] == "download-status")
            return DownloadStatusCommand.Run(args, output, error);

        if (args[0] == "service-check")
            return ServiceCheckCommand.Run(args, output, error);

        if (args[0] == "windows-service")
            return WindowsServiceCommand.Run(args, output, error, clock);

        if (args[0] == "reset-discovery-retry")
            return ResetDiscoveryRetryCommand.Run(args, output, error);

        if (args[0] == "upload-status")
            return UploadStatusCommand.Run(args, output, error);

        if (args[0] == "upload-watch")
            return UploadStageCommand.Watch(args, output, error, clock);

        if (args[0] == "upload-watch-all")
            return UploadStageCommand.WatchAll(args, output, error, clock);

        if (args[0] is "upload-stage-once" or "upload-once")
            return UploadStageCommand.Run(args, output, error, clock);

        if (args is not ["scan", var configPath])
        {
            error.WriteLine("Usage: FactoryFileRelay scan <config.yaml> | state-check <local-state-directory> [--hold] | rc-probe <loopback-url> <remote:folder> | download-once");
            return 2;
        }

        try
        {
            var config = ScanConfiguration.Load(configPath);
            var scanner = new SourceScanner(clock);
            var candidates = config.Tasks.SelectMany(task => scanner.Scan(task)).ToArray();
            var jsonOptions = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            };
            foreach (var candidate in candidates)
                output.WriteLine(System.Text.Json.JsonSerializer.Serialize(candidate, jsonOptions));
            return 0;
        }
        catch (InvalidDataException ex)
        {
            error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"Unable to load configuration or scan a source ({ex.GetType().Name}).");
            return 2;
        }
    }

    private static int ProbeRc(string endpoint, string remote, TextWriter output, TextWriter error)
    {
        try
        {
            using var rc = new RcloneRc(new Uri(endpoint), Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
                Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", remote);
            var features = rc.ProbeAsync(CancellationToken.None).GetAwaiter().GetResult();
            output.WriteLine(System.Text.Json.JsonSerializer.Serialize(features));
            return 0;
        }
        catch (RcException ex)
        {
            error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            error.WriteLine("Invalid RC endpoint, remote, or credentials.");
            return 2;
        }
    }

    private static int CheckState(string directory, bool hold, TextWriter output, TextWriter error)
    {
        try
        {
            using var state = StateSession.TryOpen(directory);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }
            output.WriteLine("State ready.");
            output.Flush();
            if (hold)
                Console.ReadLine();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            error.WriteLine($"State unavailable ({ex.GetType().Name}). Processing stopped.");
            return 2;
        }
    }
}
