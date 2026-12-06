using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class DriveAccessTokenSourceTests
{
    [Fact]
    public async Task ReadsReplacedCredentialWithoutCachingIt()
    {
        var directory = Directory.CreateTempSubdirectory("ffr-token-source-");
        try
        {
            var path = Path.Combine(directory.FullName, "token");
            var next = Path.Combine(directory.FullName, "replacement");
            var source = DriveAccessTokenSource.Create(null, path);
            await Assert.ThrowsAsync<FileNotFoundException>(() => source(default));
            await File.WriteAllTextAsync(path, "first-token\r\n");
            Assert.Equal("first-token", await source(default));
            await File.WriteAllTextAsync(next, "second-token");
            File.Move(next, path, overwrite: true);
            Assert.Equal("second-token", await source(default));
            await File.WriteAllTextAsync(path, "two\nlines");
            await Assert.ThrowsAsync<InvalidDataException>(() => source(default));
            await File.WriteAllTextAsync(path, new string('a', 8193));
            await Assert.ThrowsAsync<InvalidDataException>(() => source(default));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RejectsAmbiguousConfigurationAndRetainsDirectTokenSupport()
    {
        Assert.Throws<InvalidDataException>(() => DriveAccessTokenSource.Create("direct-token", Path.Combine(Path.GetTempPath(), "unused-token")));
        Assert.Throws<InvalidDataException>(() => DriveAccessTokenSource.Create(null, "relative/token"));
        Assert.Equal("direct-token", await DriveAccessTokenSource.Create("direct-token", null)(default));
    }
}
