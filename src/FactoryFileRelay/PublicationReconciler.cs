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

        return await MatchesDirectoryAsync(publishedName, batch, directoryId, members, cancellationToken)
            ? PublicationObservation.Published
            : PublicationObservation.NeedsReview;
    }

    public async Task<string?> VerifyOriginalAsync(string batch, IReadOnlyList<PublicationMember> members,
        CancellationToken cancellationToken, bool baseFolderMarker = false)
    {
        var roots = await relay.ListPublicationAsync("", false, cancellationToken);
        var original = roots.FirstOrDefault(item => item.IsDir && item.Path == batch);
        if (string.IsNullOrWhiteSpace(original?.ID) ||
            !OnlyExpectedDirectory(roots, batch, batch + "_done", original.ID))
            return null;

        ValidateManifest(batch, original.ID, members);
        return await MatchesDirectoryAsync(batch, batch + "_done", original.ID, members, cancellationToken,
            requireNoBaseMarker: baseFolderMarker)
            ? original.ID
            : null;
    }

    public async Task<PublicationObservation> ObserveMarkerAsync(string batch, string directoryId,
        IReadOnlyList<PublicationMember> members, CancellationToken token)
    {
        if (relay is not IBatchCompletionReader reader)
            throw new InvalidOperationException("The relay cannot read completion markers.");
        var expected = BatchCompletion.Encode(batch, directoryId, members);
        var roots = await relay.ListPublicationAsync("", false, token);
        if (!OnlyExpectedDirectory(roots, batch, batch + "_done", directoryId))
            return PublicationObservation.NeedsReview;
        var entries = await relay.ListPublicationAsync(batch, true, token);
        var marker = BatchCompletion.FindMarker(entries);
        if (marker is null)
            return entries.Any(entry => BatchCompletion.IsMarker(entry.Path)) ? PublicationObservation.NeedsReview
                : PublicationObservation.OriginalObserved;
        if (!BatchCompletion.Matches(members, entries))
            return PublicationObservation.NeedsReview;
        if (marker.Size != expected.Length || !(await reader.ReadCompletionAsync(batch, token)).AsSpan().SequenceEqual(expected))
            return PublicationObservation.NeedsReview;
        roots = await relay.ListPublicationAsync("", false, token);
        return OnlyExpectedDirectory(roots, batch, batch + "_done", directoryId)
            ? PublicationObservation.Published : PublicationObservation.NeedsReview;
    }

    public async Task<PublicationObservation> ObserveBaseFolderMarkerAsync(string batch, string directoryId,
        IReadOnlyList<PublicationMember> members, CancellationToken token)
    {
        if (relay is not IBaseFolderCompletionWriter reader)
            throw new InvalidOperationException("The relay cannot read Base Folder completion markers.");
        var expected = BatchCompletion.Encode(batch, directoryId, members);
        var name = batch + ".txt";
        var roots = await relay.ListPublicationAsync("", false, token);
        if (!OnlyExpectedDirectory(roots, batch, batch + "_done", directoryId))
            return PublicationObservation.NeedsReview;
        var candidates = BaseMarkers(roots, name);
        if (candidates.Length == 0)
            return PublicationObservation.OriginalObserved;
        if (candidates is not [{ IsDir: false } marker] || marker.Path != name || marker.Size != expected.Length ||
            string.IsNullOrWhiteSpace(marker.ID) || marker.ID == directoryId)
            return PublicationObservation.NeedsReview;
        if (!(await reader.ReadBaseCompletionAsync(batch, token)).AsSpan().SequenceEqual(expected) ||
            !await MatchesDirectoryAsync(batch, batch + "_done", directoryId, members, token))
            return PublicationObservation.NeedsReview;
        roots = await relay.ListPublicationAsync("", false, token);
        return OnlyExpectedDirectory(roots, batch, batch + "_done", directoryId) &&
            BaseMarkers(roots, name) is [var confirmed] && confirmed.ID == marker.ID &&
            confirmed.Path == name && !confirmed.IsDir && confirmed.Size == marker.Size
            ? PublicationObservation.Published : PublicationObservation.NeedsReview;
    }

    private static RcItem[] BaseMarkers(IReadOnlyList<RcItem> roots, string name) =>
        roots.Where(item => item.Path.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();

    private async Task<bool> MatchesDirectoryAsync(string name, string other, string directoryId,
        IReadOnlyList<PublicationMember> members, CancellationToken cancellationToken, bool requireNoBaseMarker = false)
    {
        var entries = await relay.ListPublicationAsync(name, true, cancellationToken);
        var files = new Dictionary<string, RcItem>(StringComparer.Ordinal);
        foreach (var entry in entries.Where(entry => !entry.IsDir))
        {
            if (!files.TryAdd(entry.Path, entry))
                return false;
        }

        if (files.Count != members.Count || members.Any(member =>
            !files.TryGetValue(member.Path, out var file) ||
            TransferIntegrity.Compare(new FileFingerprint(member.Size, member.Sha256), file.Size, file.Hashes) != IntegrityResult.Match))
            return false;

        var roots = await relay.ListPublicationAsync("", false, cancellationToken);
        return OnlyExpectedDirectory(roots, name, other, directoryId) &&
            (!requireNoBaseMarker || BaseMarkers(roots, name + ".txt").Length == 0);
    }

    internal static void ValidateManifest(string batch, string directoryId, IReadOnlyList<PublicationMember> members)
    {
        if (batch is null || !Regex.IsMatch(batch, @"\A[0-9]+\z") || string.IsNullOrWhiteSpace(directoryId) ||
            members is not { Count: > 0 } || members.Any(member => member is null || string.IsNullOrWhiteSpace(member.Path) ||
                member.Size < 0 || !TransferIntegrity.IsSha256(member.Sha256)) ||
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

}
