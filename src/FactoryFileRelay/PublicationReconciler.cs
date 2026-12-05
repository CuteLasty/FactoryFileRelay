using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal enum PublicationObservation { Published, OriginalObserved, NeedsReview }

internal sealed record PublicationMember(string Path, long Size, string Sha256);

internal sealed class PublicationReconciler(IRelayFiles relay)
{
    // OriginalObserved describes a snapshot. An earlier request may still be running.
    public async Task<PublicationObservation> ObserveAsync(string batch, string directoryId,
        IReadOnlyList<PublicationMember> members, CancellationToken cancellationToken)
    {
        ValidateManifest(batch, directoryId, members);

        var publishedName = batch + "_done";
        var roots = await relay.ListPublicationAsync("", false, cancellationToken);
        if (OnlyExpectedDirectory(roots, batch, publishedName, directoryId))
            return PublicationObservation.OriginalObserved;
        if (!OnlyExpectedDirectory(roots, publishedName, batch, directoryId))
            return PublicationObservation.NeedsReview;

        var entries = await relay.ListPublicationAsync(publishedName, true, cancellationToken);
        var files = new Dictionary<string, RcItem>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(entry => !entry.IsDir))
        {
            if (!files.TryAdd(entry.Path, entry))
                return PublicationObservation.NeedsReview;
        }

        if (files.Count != members.Count || members.Any(member =>
            !files.TryGetValue(member.Path, out var file) || file.Size != member.Size || !HashMatches(file, member)))
            return PublicationObservation.NeedsReview;

        roots = await relay.ListPublicationAsync("", false, cancellationToken);
        return OnlyExpectedDirectory(roots, publishedName, batch, directoryId)
            ? PublicationObservation.Published
            : PublicationObservation.NeedsReview;
    }

    internal static void ValidateManifest(string batch, string directoryId, IReadOnlyList<PublicationMember> members)
    {
        if (batch is null || !Regex.IsMatch(batch, @"\A[0-9]+\z") || string.IsNullOrWhiteSpace(directoryId) ||
            members is not { Count: > 0 } || members.Any(member => member is null || string.IsNullOrWhiteSpace(member.Path) ||
                member.Size < 0 || member.Sha256 is null || !Regex.IsMatch(member.Sha256, @"\A[0-9a-fA-F]{64}\z")) ||
            members.Select(member => member.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != members.Count)
            throw new ArgumentException("Invalid publication manifest.");

        foreach (var member in members)
            RcloneRc.ValidatePath(member.Path);
    }

    private static bool OnlyExpectedDirectory(IReadOnlyList<RcItem> entries, string expected, string other, string id)
    {
        var relevant = entries.Where(entry => entry.Path.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
            entry.Path.Equals(other, StringComparison.OrdinalIgnoreCase) || entry.ID == id).ToArray();
        return relevant is [{ IsDir: true } directory] && directory.Path == expected && directory.ID == id;
    }

    private static bool HashMatches(RcItem file, PublicationMember member)
    {
        var hashes = file.Hashes?.Where(hash => hash.Key.Equals("sha256", StringComparison.OrdinalIgnoreCase)).ToArray();
        return hashes is [{ Value: var sha256 }] && string.Equals(sha256, member.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
