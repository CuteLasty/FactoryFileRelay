using System.Text;

namespace FactoryFileRelay;

internal static class DriveAccessTokenSource
{
    private const int MaxTokenBytes = 8192;

    public static Func<CancellationToken, Task<string>> FromEnvironment() =>
        Create(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN"),
            Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN_FILE"));

    internal static Func<CancellationToken, Task<string>> Create(string? directToken, string? tokenFile)
    {
        if (string.IsNullOrEmpty(tokenFile))
        {
            var value = Validate(directToken);
            return token =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(value);
            };
        }
        if (!string.IsNullOrEmpty(directToken) || !Path.IsPathFullyQualified(tokenFile))
            throw new InvalidDataException("Configure one Drive credential source and use an absolute token file path.");

        var path = Path.GetFullPath(tokenFile);
        return token => ReadFileAsync(path, token);
    }

    private static async Task<string> ReadFileAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DownloadStaging.VerifyLocalRoot(Path.GetDirectoryName(path)!);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Drive token file must be a regular file.");

        // Delete sharing lets an external credential provider replace the file atomically.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
        var buffer = new byte[MaxTokenBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (length > MaxTokenBytes)
            throw new InvalidDataException("Drive token file is too large.");
        return Validate(Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r', '\n'));
    }

    private static string Validate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenBytes ||
            token.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                character is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
            throw new InvalidDataException("Drive access token is missing or invalid.");
        return token;
    }
}
