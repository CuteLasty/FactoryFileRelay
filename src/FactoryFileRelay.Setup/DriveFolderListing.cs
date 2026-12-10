using System.Diagnostics;
using System.Text.Json;

namespace FactoryFileRelay.Setup;

internal sealed record DriveFolderEntry(string Name, bool CanOpen)
{
    public override string ToString() => CanOpen ? Name : $"{Name}（名稱重複或不支援）";
}

internal static class DriveFolderListing
{
    public static async Task<DriveFolderEntry[]> LoadAsync(string executable, string config, string remote,
        string folder, CancellationToken cancellationToken)
    {
        var command = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "lsjson", $"{remote}:{folder}", "--dirs-only", "--config", config })
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command) ?? throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(timeout.Token), output, errors);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            throw;
        }
        if (process.ExitCode != 0)
            throw new IOException("Drive folder listing failed.");
        return Parse(await output);
    }

    public static DriveFolderEntry[] Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a directory listing.");
        var names = new List<string>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("IsDir", out var directory) &&
                directory.ValueKind == JsonValueKind.True && item.TryGetProperty("Name", out var name) &&
                name.ValueKind == JsonValueKind.String)
                names.Add(name.GetString()!);
        }
        return names.GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(group => group.Select(name => new DriveFolderEntry(name,
                group.Count() == 1 && SetupRequest.IsFolderSegment(name))))
            .ToArray();
    }
}
