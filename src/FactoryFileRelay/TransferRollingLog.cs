using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FactoryFileRelay;

internal sealed class TransferLogOptions
{
    internal const int MaxRetainedFiles = 20;
    public long MaxBytes { get; set; } = 1_048_576;
    public int RetainedFiles { get; set; } = 5;

    public void Validate()
    {
        if (MaxBytes is < 1024 or > 104_857_600 || RetainedFiles is < 1 or > MaxRetainedFiles)
            throw new InvalidDataException("Invalid transfer log size or retention.");
    }
}

internal enum TransferLogRole { Receive, Upload }

internal sealed class TransferRollingLog
{
    private readonly string directory;
    private readonly TransferLogOptions options;
    private readonly string fileName;

    public TransferRollingLog(string directory, TransferLogOptions options, TransferLogRole role = TransferLogRole.Receive)
    {
        options.Validate();
        this.directory = Path.GetFullPath(directory);
        this.options = options;
        fileName = role == TransferLogRole.Upload ? "upload.log.jsonl" : "receive.log.jsonl";
    }

    public void Append(IReadOnlyDictionary<string, object?> summary, DateTimeOffset at, TimeSpan elapsed)
    {
        var record = new Dictionary<string, object?>(summary)
        {
            ["timestampUtc"] = at.UtcDateTime,
            ["elapsedMs"] = (long)elapsed.TotalMilliseconds,
        };
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record) + "\n");
        if (bytes.Length > options.MaxBytes)
            throw new InvalidDataException("Transfer log record is larger than the configured file limit.");

        DownloadStaging.VerifyLocalRoot(directory);
        var files = Enumerable.Range(0, TransferLogOptions.MaxRetainedFiles).Select(index =>
        {
            var path = LogPath(index);
            return (Path: path, Length: OrdinaryFileLength(path));
        }).ToArray();
        for (var index = 0; index < files.Length; index++)
        {
            var file = files[index];
            if (file.Length is { } size && (index >= options.RetainedFiles || size > options.MaxBytes))
            {
                File.Delete(file.Path);
                files[index] = (file.Path, null);
            }
        }

        var current = files[0];
        if (current.Length is > 0 and var length &&
            (length > options.MaxBytes - bytes.Length || !EndsWithLineFeed(current.Path)))
        {
            var oldest = files[options.RetainedFiles - 1];
            if (oldest.Length.HasValue)
                File.Delete(oldest.Path);
            for (var index = options.RetainedFiles - 2; index >= 0; index--)
            {
                if (files[index].Length.HasValue)
                    File.Move(files[index].Path, files[index + 1].Path, overwrite: false);
            }
        }

        using var stream = new FileStream(current.Path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(bytes);
    }

    public void VerifyWritableFiles()
    {
        DownloadStaging.VerifyLocalRoot(directory);
        for (var index = 0; index < TransferLogOptions.MaxRetainedFiles; index++)
        {
            var path = LogPath(index);
            if (OrdinaryFileLength(path) is not null)
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            }
        }
    }

    private string LogPath(int index) => Path.Combine(directory, index == 0 ? fileName :
        fileName + "." + index.ToString(CultureInfo.InvariantCulture));

    private static bool EndsWithLineFeed(string path)
    {
        using var stream = File.OpenRead(path);
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() == '\n';
    }

    private static long? OrdinaryFileLength(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Transfer log path is not an ordinary file.");
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
