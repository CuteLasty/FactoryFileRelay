using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class SourceScanTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Scan_IsolatesTasksAndAppliesWaitAndFiltersWithoutWriting()
    {
        AddFile("a/nested/photo.JPG", -5);
        AddFile("a/photo.JPG", -5);
        AddFile("a/new.jpg", -5, 1);
        AddFile("a/future.jpg", 1);
        AddFile("a/nested/skip.jpg", -6);
        AddFile("a/other.txt", -6);
        AddFile("b/nested/photo.JPG", -1);
        var config = WriteConfig("""
            tasks:
              - taskId: A
                sourceRoot: a
                driveFolder: drive:relay/a
                include: ["**/*.jpg"]
                exclude: ["**/skip.jpg"]
              - taskId: B
                sourceRoot: b
                driveFolder: drive:relay/b
                waitMinutes: 1
            """);
        var before = Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, path => (File.GetLastWriteTimeUtc(path), File.ReadAllText(path)));

        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliApplication.Run(["scan", config], output, error, new FixedClock()));
        Assert.Empty(error.ToString());
        Assert.Equal(new[]
        {
            """{"taskId":"A","relativePath":"nested/photo.JPG"}""",
            """{"taskId":"A","relativePath":"photo.JPG"}""",
            """{"taskId":"B","relativePath":"nested/photo.JPG"}""",
        }, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Order());
        Assert.Equal(before.Count, Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).Length);
        foreach (var (path, snapshot) in before)
            Assert.Equal(snapshot, (File.GetLastWriteTimeUtc(path), File.ReadAllText(path)));
    }

    [Theory]
    [InlineData("a", "b", "drive:relay/b", "", "taskId")]
    [InlineData("B", "a", "drive:relay/b", "", "sourceRoot")]
    [InlineData("B", "a/nested", "drive:relay/b", "", "sourceRoot")]
    [InlineData("B", "b", "drive:relay/a/nested", "", "driveFolder")]
    [InlineData("B", "b", "drive:relay/b", "    exclude: ['../*.jpg']", "exclude")]
    [InlineData("B", "b", "drive:relay/b", "    waitMinutes: -1", "waitMinutes")]
    public void Scan_RejectsInvalidConfiguration(string id, string source, string drive, string extra, string field)
    {
        var config = WriteConfig($"""
            tasks:
              - taskId: A
                sourceRoot: a
                driveFolder: drive:relay/a
              - taskId: {id}
                sourceRoot: {source}
                driveFolder: {drive}
            {extra}
            """);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["scan", config], output, error, new FixedClock()));
        Assert.Empty(output.ToString());
        Assert.Contains(field, error.ToString());
    }

    private void AddFile(string relativePath, int minutes, int seconds = 0)
    {
        var path = Path.Combine(root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, relativePath);
        File.SetLastWriteTimeUtc(path, Now.AddMinutes(minutes).AddSeconds(seconds).UtcDateTime);
    }

    private string WriteConfig(string yaml)
    {
        var path = Path.Combine(root.FullName, "scan.yaml");
        File.WriteAllText(path, yaml);
        return path;
    }

    public void Dispose() => root.Delete(recursive: true);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
