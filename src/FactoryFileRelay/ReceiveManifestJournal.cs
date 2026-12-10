using System.Security.Cryptography;
using System.Text.Json;

namespace FactoryFileRelay;

internal sealed class ReceiveManifestJournal(WorkStore store, IDownloadStagingRelay relay, string taskId)
{
    private sealed record Identity(string Scope, string LocalRoot, string DirectoryId, string MarkerId, string Sha256,
        bool BaseFolder = false);

    public bool Matches(string batchId, string directoryId, string markerId, byte[] data, BatchCompletion manifest,
        IReadOnlyList<RcItem> entries, bool baseFolder = false)
    {
        var key = Key(batchId);
        var saved = store.Find(key);
        if (saved is null)
            return BatchCompletion.Matches(manifest.Members, entries);
        var identity = Identify(directoryId, markerId, data, baseFolder);
        if (JsonSerializer.Deserialize<Identity>(saved.Intent) != identity)
            return false;

        var paths = entries.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = entries.Select(item => item.ID).ToHashSet(StringComparer.Ordinal);
        var remaining = new List<PublicationMember>();
        foreach (var member in manifest.Members)
        {
            var cleanup = store.Find(key with { Operation = WorkOperation.Cleanup, RelativePath = member.Path });
            if (cleanup?.Status != WorkStatus.Completed)
            {
                remaining.Add(member);
                continue;
            }

            var landing = store.Find(key with { Operation = WorkOperation.Landing, RelativePath = member.Path });
            if (landing?.Status is not (WorkStatus.Completed or WorkStatus.Skipped))
                return false;
            var target = DownloadRelayCleanup.ReadTarget(landing);
            if (JsonSerializer.Deserialize<RelayCleanupTarget>(cleanup.Intent) != target ||
                !target.CompletionMarker || target.Scope != relay.Scope || target.DirectoryId != directoryId ||
                target.BaseFolderMarker != (baseFolder ? new CompletionCleanupMarker(markerId, identity.Sha256) : null) ||
                target.RelativePath != member.Path || string.IsNullOrWhiteSpace(target.ObjectId) ||
                ids.Contains(target.ObjectId) || paths.Contains(member.Path))
                return false;
        }

        return BatchCompletion.Matches(remaining, entries);
    }

    public void Remember(string batchId, string directoryId, string markerId, byte[] data, bool baseFolder = false)
    {
        // The planner has already validated identity and all members or their completed cleanup receipts.
        var key = Key(batchId);
        if (store.Find(key) is null && !store.TryBegin(key, JsonSerializer.Serialize(Identify(directoryId, markerId, data, baseFolder))))
            throw new InvalidOperationException("Receive manifest intent already exists.");
    }

    public bool HasIdentity(string batchId, string directoryId, string markerId, byte[] data, bool baseFolder = false) =>
        store.Find(Key(batchId)) is { } saved &&
        JsonSerializer.Deserialize<Identity>(saved.Intent) == Identify(directoryId, markerId, data, baseFolder);

    public bool HasIdentity(CompletionCleanupIntent intent) =>
        store.Find(Key(intent.BatchId)) is { } saved &&
        JsonSerializer.Deserialize<Identity>(saved.Intent) ==
            new Identity(intent.Scope, intent.LocalRoot, intent.DirectoryId, intent.Marker.ObjectId, intent.Marker.Sha256,
                intent.BaseFolderId is not null);

    private Identity Identify(string directoryId, string markerId, byte[] data, bool baseFolder = false) =>
        new(relay.Scope, Path.TrimEndingDirectorySeparator(Path.GetFullPath(relay.LocalRoot)),
            directoryId, markerId, Convert.ToHexString(SHA256.HashData(data)), baseFolder);

    private WorkKey Key(string batchId) => new(WorkOperation.ReceiveManifest, taskId, batchId, "");
}
