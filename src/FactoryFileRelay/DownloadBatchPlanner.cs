using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace FactoryFileRelay;

internal sealed record DownloadCandidate(string RelativePath, string ObjectId,
    FileFingerprint? Fingerprint, IntegrityResult Integrity);

internal sealed record DownloadBatchPlan(string BatchId, string DirectoryId, IReadOnlyList<DownloadCandidate> Files,
    bool CompletionMarker = false, CompletionCleanupMarker? MarkerReadyForCleanup = null,
    CompletionCleanupMarker? BaseFolderMarker = null)
{
    public string Folder => CompletionMarker ? BatchId : BatchId + "_done";
}

internal sealed class DownloadBatchPlanner(IRelayFiles relay, ReceiveManifestJournal? journal = null)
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
        if (relay is IBatchCompletionReader reader)
        {
            foreach (var directory in roots.Where(item => item.IsDir && BatchCompletion.IsBatchId(item.Path)))
            {
                token.ThrowIfCancellationRequested();
                var plan = await ReadMarkerBatchAsync(reader, roots, directory, token);
                if (plan is not null)
                    plans.Add(plan);
            }
        }
        return plans;
    }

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
                VerifyIdentity(roots, directory, batch + "_done");
                var data = await reader.ReadBaseCompletionAsync(batch, token);
                var manifest = BatchCompletion.Decode(data, batch, directory.ID!);
                if (marker.Size != data.Length)
                    continue;
                var identity = new CompletionCleanupMarker(marker.ID!, Convert.ToHexString(SHA256.HashData(data)));
                if (expected is not null && expected.BaseFolderMarker != identity)
                    continue;
                var entries = await relay.ListPublicationAsync(batch, true, token);
                if (entries.Any(entry => entry.ID == marker.ID || BatchCompletion.IsReservedPath(entry.Path)) ||
                    !(journal?.Matches(batch, directory.ID!, marker.ID!, data, manifest, entries, baseFolder: true)
                        ?? BatchCompletion.Matches(manifest.Members, entries)))
                    continue;
                var current = await relay.ListPublicationAsync("", false, token);
                VerifyIdentity(current, directory, batch + "_done");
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
        CancellationToken token, bool requireFingerprint = true, bool completionMarker = false,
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
        if (completionMarker)
        {
            if (relay is not IBatchCompletionReader reader || !BatchCompletion.IsBatchId(batchId))
                return false;
            var roots = await relay.ListPublicationAsync("", false, token);
            var expected = new RcItem(batchId, 0, true, directoryId, null);
            var plan = await ReadMarkerBatchAsync(reader, roots, expected, token);
            var actual = plan?.Files.FirstOrDefault(file => file.RelativePath == candidate.RelativePath);
            return actual is not null && actual.ObjectId == candidate.ObjectId &&
                (!requireFingerprint || actual.Fingerprint == candidate.Fingerprint);
        }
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

    private async Task<DownloadBatchPlan?> ReadMarkerBatchAsync(IBatchCompletionReader reader,
        IReadOnlyList<RcItem> roots, RcItem directory, CancellationToken token)
    {
        try
        {
            VerifyIdentity(roots, directory, directory.Path + "_done");
            var entries = await relay.ListPublicationAsync(directory.Path, true, token);
            var marker = BatchCompletion.FindMarker(entries);
            if (marker is null)
                return null;
            var data = await reader.ReadCompletionAsync(directory.Path, token);
            var manifest = BatchCompletion.Decode(data, directory.Path, directory.ID!);
            if (marker.Size != data.Length || entries.Count(item => item.ID == marker.ID) != 1 ||
                !(journal?.Matches(directory.Path, directory.ID!, marker.ID!, data, manifest, entries)
                    ?? BatchCompletion.Matches(manifest.Members, entries)))
                return null;
            var candidates = BuildCandidates(entries.Where(item => !BatchCompletion.IsMarker(item.Path)).ToArray());
            VerifyIdentity(await relay.ListPublicationAsync("", false, token), directory, directory.Path + "_done");
            journal?.Remember(directory.Path, directory.ID!, marker.ID!, data);
            // A valid manifest has at least one member. Zero candidates can only match when
            // every member has a completed cleanup receipt tied to the persisted manifest.
            return new(directory.Path, directory.ID!, candidates, CompletionMarker: true,
                MarkerReadyForCleanup: candidates.Count == 0 && journal is not null
                    ? new(marker.ID!, Convert.ToHexString(SHA256.HashData(data))) : null);
        }
        catch (InvalidDataException)
        {
            // A partially visible or invalid completion manifest cannot release data files.
            return null;
        }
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
