using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal sealed record DownloadCandidate(string RelativePath, string ObjectId,
    FileFingerprint? Fingerprint, IntegrityResult Integrity);

internal sealed record DownloadBatchPlan(string BatchId, string DirectoryId, IReadOnlyList<DownloadCandidate> Files);

internal sealed class DownloadBatchPlanner(IRelayFiles relay)
{
    public async Task<IReadOnlyList<DownloadBatchPlan>> DiscoverAsync(CancellationToken token)
    {
        var roots = await relay.ListPublicationAsync("", false, token);
        var plans = new List<DownloadBatchPlan>();
        foreach (var published in roots.Where(item => item.IsDir && IsPublishedName(item.Path)))
        {
            token.ThrowIfCancellationRequested();
            var batchId = published.Path[..^5];
            VerifyIdentity(roots, published, batchId);
            var entries = await relay.ListPublicationAsync(published.Path, true, token);
            var candidates = BuildCandidates(entries);
            var current = await relay.ListPublicationAsync("", false, token);
            VerifyIdentity(current, published, batchId);
            plans.Add(new DownloadBatchPlan(batchId, published.ID!, candidates));
        }
        return plans;
    }

    public async Task<bool> VerifyCandidateAsync(string batchId, string directoryId, DownloadCandidate candidate,
        CancellationToken token, bool requireFingerprint = true)
    {
        var name = batchId + "_done";
        if (!IsPublishedName(name) || string.IsNullOrWhiteSpace(directoryId))
            throw new ArgumentException("Invalid published batch identity.");
        var published = new RcItem(name, 0, true, directoryId, null);
        VerifyIdentity(await relay.ListPublicationAsync("", false, token), published, batchId);
        var entries = await relay.ListPublicationAsync(name, true, token);
        var current = BuildCandidates(entries).FirstOrDefault(file => file.RelativePath == candidate.RelativePath);
        VerifyIdentity(await relay.ListPublicationAsync("", false, token), published, batchId);
        return current is not null && current.ObjectId == candidate.ObjectId &&
            (!requireFingerprint || current.Fingerprint == candidate.Fingerprint);
    }

    private static bool IsPublishedName(string path) => Regex.IsMatch(path, @"\A[0-9]+_done\z");

    private static void VerifyIdentity(IReadOnlyList<RcItem> roots, RcItem published, string batchId)
    {
        var matches = roots.Where(item =>
            item.Path.Equals(published.Path, StringComparison.OrdinalIgnoreCase) ||
            item.Path.Equals(batchId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(published.ID) && item.ID == published.ID)).ToArray();
        if (string.IsNullOrWhiteSpace(published.ID) ||
            matches is not [{ IsDir: true } match] || match.Path != published.Path || match.ID != published.ID)
            throw new InvalidDataException("Published batch identity is ambiguous or changed.");
    }

    private static IReadOnlyList<DownloadCandidate> BuildCandidates(IReadOnlyList<RcItem> entries)
    {
        var paths = new Dictionary<string, RcItem>(StringComparer.OrdinalIgnoreCase);
        var fileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in entries)
        {
            ValidateDestinationPath(item.Path);
            if (!paths.TryAdd(item.Path, item) ||
                (!item.IsDir && (string.IsNullOrWhiteSpace(item.ID) || !fileIds.Add(item.ID))))
                throw new InvalidDataException("Published batch contains an ambiguous file or path.");
        }

        foreach (var item in entries)
        {
            var slash = item.Path.LastIndexOf('/');
            while (slash >= 0)
            {
                if (paths.TryGetValue(item.Path[..slash], out var parent) && !parent.IsDir)
                    throw new InvalidDataException("Published batch contains a file where a directory is needed.");
                slash = item.Path.LastIndexOf('/', slash - 1);
            }
        }

        return entries.Where(item => !item.IsDir).Select(item =>
        {
            var result = TransferIntegrity.ReadSha256(item.Hashes, out var sha256);
            if (item.Size < 0)
                result = IntegrityResult.SizeUnavailable;
            return new DownloadCandidate(item.Path, item.ID!,
                result == IntegrityResult.Match ? new FileFingerprint(item.Size, sha256!) : null, result);
        }).OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray();
    }

    internal static void ValidateDestinationPath(string path)
    {
        try
        {
            RcloneRc.ValidatePath(path);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException("Published batch contains an unsafe destination path.");
        }
        if (path.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || path.Split('/').Any(segment =>
            Regex.IsMatch(segment.Split('.')[0].TrimEnd(' '), @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new InvalidDataException("Published batch contains an unsafe destination path.");
    }
}
