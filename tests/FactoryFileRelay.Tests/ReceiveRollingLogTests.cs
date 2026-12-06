using System.Text.Json;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class ReceiveRollingLogTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();

    [Fact]
    public void RollsByUtf8BytesAndRetainsOnlyOwnedFiles()
    {
        var options = new TransferLogOptions { MaxBytes = 1024, RetainedFiles = 2 };
        var log = new TransferRollingLog(root.FullName, options);
        var unrelated = Path.Combine(root.FullName, "unrelated.txt");
        File.WriteAllText(unrelated, "keep");
        for (var number = 1; number <= 4; number++)
            log.Append(new Dictionary<string, object?> { ["number"] = number, ["fixture"] = new string('x', 600) },
                DateTimeOffset.UnixEpoch, TimeSpan.FromMilliseconds(25));

        var files = Directory.GetFiles(root.FullName, "receive.log.jsonl*").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(2, files.Length);
        Assert.All(files, path => Assert.InRange(new FileInfo(path).Length, 1, options.MaxBytes));
        using var current = JsonDocument.Parse(File.ReadAllText(files[0]));
        using var archive = JsonDocument.Parse(File.ReadAllText(files[1]));
        Assert.Equal(4, current.RootElement.GetProperty("number").GetInt32());
        Assert.Equal(3, archive.RootElement.GetProperty("number").GetInt32());
        Assert.Equal(25, current.RootElement.GetProperty("elapsedMs").GetInt64());
        Assert.Equal("keep", File.ReadAllText(unrelated));

        new TransferRollingLog(root.FullName, new TransferLogOptions { MaxBytes = 1024, RetainedFiles = 1 })
            .Append(new Dictionary<string, object?> { ["number"] = 5 }, DateTimeOffset.UnixEpoch, TimeSpan.Zero);
        Assert.Single(Directory.GetFiles(root.FullName, "receive.log.jsonl*"));
    }

    [Fact]
    public void RotatesAnInterruptedTailBeforeAppendingACompleteRecord()
    {
        var file = Path.Combine(root.FullName, "receive.log.jsonl");
        File.WriteAllText(file, "{partial");
        var log = new TransferRollingLog(root.FullName, new TransferLogOptions());
        log.Append(new Dictionary<string, object?> { ["number"] = 1 }, DateTimeOffset.UnixEpoch, TimeSpan.Zero);
        using var record = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(1, record.RootElement.GetProperty("number").GetInt32());
        Assert.Equal("{partial", File.ReadAllText(file + ".1"));
    }

    [Fact]
    public async Task TaskSummaryLogsCountsAndCategoriesWithoutSensitivePaths()
    {
        using var console = new StringWriter();
        var config = new ReceiveConfiguration { Tasks = [new() { TaskId = "receive" }] };
        var log = new TransferRollingLog(root.FullName, new TransferLogOptions());
        var result = new DownloadCycleResult([
            new("123", "private/photo.jpg", new(DownloadLandingStatus.Delivered, "private/target.jpg"), DeliveredBytes: 42),
            new("123", "private/failed.jpg", null, DownloadCycleFailure.Remote, RcFailure.Unavailable),
        ], [new("secret-remote", "123", "directory-id", "secret-path", "object-id")]);
        Assert.Equal(4, await DownloadOnceCommand.RunTasksAsync(config, console,
            (_, _) => Task.FromResult(result), default, log));
        var text = File.ReadAllText(Path.Combine(root.FullName, "receive.log.jsonl"));
        using var record = JsonDocument.Parse(text);
        Assert.Equal("receive", record.RootElement.GetProperty("taskId").GetString());
        Assert.Equal(42, record.RootElement.GetProperty("deliveredBytes").GetInt32());
        Assert.Equal(1, record.RootElement.GetProperty("reasons").GetProperty("Unavailable").GetInt32());
        Assert.True(record.RootElement.TryGetProperty("timestampUtc", out _));
        Assert.DoesNotContain("private", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("object-id", text);
    }

    [Fact]
    public void UploadSummaryRotatesIndependentlyAndOmitsFileDetails()
    {
        var receivePath = Path.Combine(root.FullName, "receive.log.jsonl");
        File.WriteAllText(receivePath, "receive fixture");
        var options = new TransferLogOptions { MaxBytes = 1024, RetainedFiles = 2 };
        var log = new TransferRollingLog(root.FullName, options, TransferLogRole.Upload);
        var result = new UploadCycleResult([
            new("private-batch", 2, true, new(BatchPublicationStatus.Published, PublishedBytes: 42)),
            new("failed-batch", 1, false, null, UploadCycleFailure.Remote, RcFailure.Unavailable),
        ], UploadPlanningStatus.Failed, UploadCycleFailure.LocalIo)
        {
            SourceCleanup = [new("private-batch", "private/path.jpg", SourceDeletionStatus.NeedsReview)],
        };

        for (var index = 0; index < 12; index++)
            Assert.Equal(4, UploadStageCommand.Report("upload", result, TextWriter.Null,
                log, DateTimeOffset.UnixEpoch, TimeSpan.FromMilliseconds(25)));
        var files = Directory.GetFiles(root.FullName, "upload.log.jsonl*");
        Assert.Equal(2, files.Length);
        Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, options.MaxBytes));
        Assert.Equal("receive fixture", File.ReadAllText(receivePath));
        var line = File.ReadLines(Path.Combine(root.FullName, "upload.log.jsonl")).First();
        using var record = JsonDocument.Parse(line);
        Assert.Equal(42, record.RootElement.GetProperty("publishedBytes").GetInt32());
        Assert.Equal(25, record.RootElement.GetProperty("elapsedMs").GetInt64());
        Assert.Equal("LocalIo", record.RootElement.GetProperty("planningFailure").GetString());
        Assert.Equal(1, record.RootElement.GetProperty("failures").GetProperty("Unavailable").GetInt32());
        Assert.Equal(1, record.RootElement.GetProperty("failures").GetProperty("NeedsReview").GetInt32());
        Assert.DoesNotContain("private", line);
        Assert.DoesNotContain("failed-batch", line);
    }

    [Fact]
    public void RefusesDirectoryInPlaceOfLogFile()
    {
        var protectedDirectory = root.CreateSubdirectory("receive.log.jsonl.1");
        var log = new TransferRollingLog(root.FullName, new TransferLogOptions { RetainedFiles = 1 });
        Assert.Throws<IOException>(() => log.Append(new Dictionary<string, object?>(), DateTimeOffset.UnixEpoch, TimeSpan.Zero));
        Assert.True(Directory.Exists(protectedDirectory.FullName));
        Assert.False(File.Exists(Path.Combine(root.FullName, "receive.log.jsonl")));
    }

    public void Dispose() => root.Delete(recursive: true);
}
