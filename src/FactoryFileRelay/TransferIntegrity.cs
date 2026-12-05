using System.Security.Cryptography;

namespace FactoryFileRelay;

internal sealed record FileFingerprint(long Size, string Sha256);

internal enum IntegrityResult
{
    Match,
    SizeUnavailable,
    SizeMismatch,
    Sha256Unavailable,
    Sha256Invalid,
    Sha256Mismatch,
}

internal static class TransferIntegrity
{
    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    // The caller owns the stream and supplies it positioned at the start of the file.
    public static async Task<FileFingerprint> ReadAsync(Stream contents, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long size = 0;
        int count;
        while ((count = await contents.ReadAsync(buffer, cancellationToken)) != 0)
        {
            hash.AppendData(buffer.AsSpan(0, count));
            size = checked(size + count);
        }
        return new FileFingerprint(size, Convert.ToHexString(hash.GetHashAndReset()));
    }

    public static IntegrityResult Compare(FileFingerprint expected, long observedSize,
        IReadOnlyDictionary<string, string>? observedHashes)
    {
        if (expected.Size < 0 || !IsSha256(expected.Sha256))
            throw new ArgumentException("Invalid expected fingerprint.", nameof(expected));
        if (observedSize < 0)
            return IntegrityResult.SizeUnavailable;
        if (observedSize != expected.Size)
            return IntegrityResult.SizeMismatch;

        var hashResult = ReadSha256(observedHashes, out var observed);
        if (hashResult != IntegrityResult.Match)
            return hashResult;
        return string.Equals(expected.Sha256, observed, StringComparison.OrdinalIgnoreCase)
            ? IntegrityResult.Match
            : IntegrityResult.Sha256Mismatch;
    }

    internal static IntegrityResult ReadSha256(IReadOnlyDictionary<string, string>? observedHashes, out string? observed)
    {
        observed = null;
        var hashes = observedHashes?.Where(hash => hash.Key.Equals("sha256", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hashes is null or [])
            return IntegrityResult.Sha256Unavailable;
        if (hashes.Length != 1)
            return IntegrityResult.Sha256Invalid;
        observed = hashes[0].Value;
        if (string.IsNullOrWhiteSpace(observed))
            return IntegrityResult.Sha256Unavailable;
        if (!IsSha256(observed))
            return IntegrityResult.Sha256Invalid;
        return IntegrityResult.Match;
    }
}
