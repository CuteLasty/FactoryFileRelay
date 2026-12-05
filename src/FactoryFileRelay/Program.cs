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

        if (args is not ["scan", var configPath])
        {
            error.WriteLine("Usage: FactoryFileRelay scan <config.yaml>");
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
}
