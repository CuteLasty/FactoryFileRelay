using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace FactoryFileRelay;

internal sealed record DownloadCandidate(string RelativePath, string ObjectId,
    FileFingerprint? Fingerprint, IntegrityResult Integrity);

internal sealed record DownloadBatchPlan(string BatchId, string DirectoryId, IReadOnlyList<DownloadCandidate> Files,
    bool CompletionMarker = false,
    CompletionCleanupMarker? BaseFolderMarker = null)
{
    public string Folder => BatchId;
}

internal sealed class DownloadBatchPlanner(IRelayFiles relay, ReceiveManifestJournal? journal = null)
{
    public async Task<IReadOnlyList<DownloadBatchPlan>> DiscoverBaseFolderAsync(CancellationToken token,
        DownloadBatchPlan? expected = null)
    {
        if (relay is not IBaseFolderCompletionReader reader)
            throw new InvalidOperationException("The relay cannot read Base Folder completion markers.");

        var roots = await relay.ListPublicationAsync("", false, token);
        var plans = new List<DownloadBatchPlan>();
        foreach (var marker in roots.Where(item => !item.IsDir && item.Path.EndsWith(".txt", StringComparison.Ordinal) &&
            BatchCompletion.IsBatchId(item.Path[..^4])))
        {
            token.ThrowIfCancellationRequested();
            var batch = marker.Path[..^4];
            var directory = roots.FirstOrDefault(item => item.IsDir && item.Path == batch);
            if (directory is null || !IsSameBaseMarker(roots, marker) ||
                (expected is not null && (expected.BatchId != batch || expected.DirectoryId != directory.ID ||
                    expected.BaseFolderMarker?.ObjectId != marker.ID)))
                continue;
            try
            {
                VerifyIdentity(roots, directory);
                var data = await reader.ReadBaseCompletionAsync(batch, token);
                var manifest = BatchCompletion.Decode(data, batch, directory.ID!);
                if (marker.Size != data.Length)
                    continue;
                var identity = new CompletionCleanupMarker(marker.ID!, Convert.ToHexString(SHA256.HashData(data)));
                if (expected is not null && expected.BaseFolderMarker != identity)
                    continue;
                var entries = await relay.ListPublicationAsync(batch, true, token);
                if (entries.Any(entry => entry.ID == marker.ID) ||
                    !(journal?.Matches(batch, directory.ID!, marker.ID!, data, manifest, entries, baseFolder: true)
                        ?? BatchCompletion.Matches(manifest.Members, entries)))
                    continue;
                var current = await relay.ListPublicationAsync("", false, token);
                VerifyIdentity(current, directory);
                if (IsSameBaseMarker(current, marker))
                {
                    var candidates = BuildCandidates(entries);
                    journal?.Remember(batch, directory.ID!, marker.ID!, data, baseFolder: true);
                    plans.Add(new(batch, directory.ID!, candidates, CompletionMarker: true, BaseFolderMarker: identity));
                }
            }
            catch (InvalidDataException)
            {
                // A partially visible or ambiguous batch can be checked again next round.
            }
            catch (RcException ex) when (ex.Failure == RcFailure.Rejected)
            {
                // A listed marker or batch directory can disappear before it is read.
            }
        }
        return plans;
    }

    private static bool IsSameBaseMarker(IReadOnlyList<RcItem> roots, RcItem marker) =>
        !string.IsNullOrWhiteSpace(marker.ID) && marker.Size is > 0 and <= BatchCompletion.MaxBytes &&
        roots.Where(item => item.Path.Equals(marker.Path, StringComparison.OrdinalIgnoreCase) || item.ID == marker.ID)
            .ToArray() is [{ IsDir: false } found] &&
        found.Path == marker.Path && found.ID == marker.ID && found.Size == marker.Size;

    public async Task<bool> VerifyCandidateAsync(string batchId, string directoryId, DownloadCandidate candidate,
        CancellationToken token, bool requireFingerprint = true,
        CompletionCleanupMarker? baseFolderMarker = null)
    {
        if (baseFolderMarker is not null)
        {
            var expected = new DownloadBatchPlan(batchId, directoryId, [], true, BaseFolderMarker: baseFolderMarker);
            var plans = await DiscoverBaseFolderAsync(token, expected);
            return plans.SelectMany(plan => plan.Files).Any(file =>
                file.RelativePath == candidate.RelativePath && file.ObjectId == candidate.ObjectId &&
                (!requireFingerprint || file.Fingerprint == candidate.Fingerprint));
        }
        return false;
    }

    private static void VerifyIdentity(IReadOnlyList<RcItem> roots, RcItem published)
    {
        var matches = roots.Where(item =>
            item.Path.Equals(published.Path, StringComparison.OrdinalIgnoreCase) ||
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
