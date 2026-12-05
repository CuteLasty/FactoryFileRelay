using System.Text;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class TransferIntegrityTests
{
    [Theory]
    [InlineData("", 0, "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855")]
    [InlineData("abc", 3, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")]
    public async Task ReadUsesByteCountAndSha256(string data, long length, string hash)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        Assert.Equal(new FileFingerprint(length, hash), await TransferIntegrity.ReadAsync(stream, default));
    }

    [Theory]
    [InlineData(-1, "matching", "SizeUnavailable")]
    [InlineData(42, "matching", "SizeMismatch")]
    [InlineData(3, "none", "Sha256Unavailable")]
    [InlineData(3, "empty", "Sha256Unavailable")]
    [InlineData(3, "md5", "Sha256Unavailable")]
    [InlineData(3, "malformed", "Sha256Invalid")]
    [InlineData(3, "duplicate", "Sha256Invalid")]
    [InlineData(3, "different", "Sha256Mismatch")]
    [InlineData(3, "matching", "Match")]
    public void CompareRequiresBothSizeAndAnUnambiguousSha256(long size, string scenario, string expected)
    {
        var hash = new string('a', 64);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (scenario)
        {
            case "empty": hashes["sha256"] = ""; break;
            case "md5": hashes["md5"] = new string('a', 32); break;
            case "malformed": hashes["sha256"] = new string('z', 64); break;
            case "duplicate": hashes["sha256"] = hash; hashes["SHA256"] = hash; break;
            case "different": hashes["sha256"] = new string('b', 64); break;
            case "matching": hashes["SHA256"] = hash.ToUpperInvariant(); break;
        }
        Assert.Equal(expected, TransferIntegrity.Compare(new FileFingerprint(3, hash), size, hashes).ToString());
    }
}
