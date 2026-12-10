using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal sealed record RelayCleanupTarget(string Scope, string BatchId, string DirectoryId, string RelativePath, string ObjectId,
    bool CompletionMarker = false, CompletionCleanupMarker? BaseFolderMarker = null);

internal interface IDownloadCleanupRelay : IRelayFiles
{
    string Scope { get; }

    // Implementations must target the saved object ID and reject changed scope or parent.
    // A path-only delete is insufficient because the path can be reused.
    Task DeleteFileAsync(RelayCleanupTarget target, CancellationToken token);
}

internal enum RelayCleanupStatus { Completed, AwaitingLanding, NeedsReview }
internal sealed class CleanupWriteRejectedException : IOException;

internal sealed class DownloadRelayCleanup(WorkStore store, IRelayFiles relay)
{
    public Task<RelayCleanupStatus> CleanAsync(string taskId, string batchId, string relativePath, CancellationToken token) =>
        ResolveAsync(taskId, batchId, relativePath, relay as IDownloadCleanupRelay
            ?? throw new InvalidOperationException("The relay cannot delete files."), token);

    public Task<RelayCleanupStatus> ReconcileAsync(string taskId, string batchId, string relativePath, CancellationToken token) =>
        ResolveAsync(taskId, batchId, relativePath, writer: null, token);

    private async Task<RelayCleanupStatus> ResolveAsync(string taskId, string batchId, string relativePath,
        IDownloadCleanupRelay? writer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Regex.IsMatch(batchId, @"\A[0-9]+\z"))
            throw new ArgumentException("Invalid cleanup batch ID.", nameof(batchId));
        DownloadBatchPlanner.ValidateDestinationPath(relativePath);
        var landingKey = new WorkKey(WorkOperation.Landing, taskId, batchId, relativePath);
        var landing = store.Find(landingKey);
        if (landing?.Status is not (WorkStatus.Completed or WorkStatus.Skipped))
            return RelayCleanupStatus.AwaitingLanding;

        var target = ReadTarget(landing);
        var scope = writer?.Scope ?? (relay as IDownloadStagingRelay)?.Scope;
        if (string.IsNullOrWhiteSpace(target.Scope) || target.Scope != scope ||
            string.IsNullOrWhiteSpace(target.DirectoryId) || string.IsNullOrWhiteSpace(target.ObjectId) ||
            target.RelativePath != relativePath)
            throw new InvalidOperationException("Cleanup scope or identity differs from the landing record.");
        if (target.BaseFolderMarker is null)
            return RelayCleanupStatus.NeedsReview;

        var key = landingKey with { Operation = WorkOperation.Cleanup };
        var prior = store.Find(key);
        if (prior is not null && JsonSerializer.Deserialize<RelayCleanupTarget>(prior.Intent) != target)
            throw new InvalidDataException("Saved cleanup intent differs from the landing record.");
        if (prior?.Status == WorkStatus.Completed)
            return RelayCleanupStatus.Completed;
        if (prior?.Status == WorkStatus.NeedsReview)
            return RelayCleanupStatus.NeedsReview;
        if (prior is null && writer is null)
            return RelayCleanupStatus.NeedsReview;

        var observed = await ObserveAsync(taskId, target, requireCompleteManifest: prior is null, token);
        if (prior is null)
        {
            if (observed != TargetObservation.Present)
                return RelayCleanupStatus.NeedsReview;
            token.ThrowIfCancellationRequested();
            if (!store.TryBegin(key, JsonSerializer.Serialize(target)))
                throw new InvalidOperationException("Cleanup intent already exists.");
            try
            {
                await writer!.DeleteFileAsync(target, token);
            }
            catch (CleanupWriteRejectedException)
            {
                if (!store.TryDiscardUnsentCleanup(key))
                    throw new InvalidOperationException("Rejected cleanup intent could not be removed.");
                return RelayCleanupStatus.NeedsReview;
            }
            catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
            {
                return RelayCleanupStatus.NeedsReview;
            }
            observed = await ObserveAsync(taskId, target, requireCompleteManifest: false, token);
        }

        if (observed != TargetObservation.Absent)
            return RelayCleanupStatus.NeedsReview;
        if (!store.TrySaveResult(key, WorkStatus.Completed))
            throw new InvalidOperationException("Cleanup status changed during verification.");
        return RelayCleanupStatus.Completed;
    }

    private async Task<TargetObservation> ObserveAsync(string taskId, RelayCleanupTarget target,
        bool requireCompleteManifest, CancellationToken token)
    {
        var name = target.BatchId;
        var roots = await relay.ListPublicationAsync("", false, token);
        if (!IsSameBatch(roots, target, name))
            return TargetObservation.Ambiguous;
        var entries = await relay.ListPublicationAsync(name, true, token);
        if (!await VerifyManifestAsync(taskId, target, roots, entries, requireCompleteManifest, token))
            return TargetObservation.Ambiguous;
        var matches = entries.Where(item => item.ID == target.ObjectId ||
            item.Path.Equals(target.RelativePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        var current = await relay.ListPublicationAsync("", false, token);
        if (!IsSameBatch(current, target, name) || (target.BaseFolderMarker is not null &&
            FindBaseMarker(current, target)?.Size != FindBaseMarker(roots, target)?.Size))
            return TargetObservation.Ambiguous;
        return matches switch
        {
            [] => TargetObservation.Absent,
            [{ IsDir: false } file] when file.ID == target.ObjectId && file.Path == target.RelativePath =>
                TargetObservation.Present,
            _ => TargetObservation.Ambiguous,
        };
    }

    private async Task<bool> VerifyManifestAsync(string taskId, RelayCleanupTarget target,
        IReadOnlyList<RcItem> roots, IReadOnlyList<RcItem> entries, bool requireCompleteManifest, CancellationToken token)
    {
        if (relay is not IBaseFolderCompletionReader reader || relay is not IDownloadStagingRelay staging ||
            FindBaseMarker(roots, target) is not { } marker || entries.Any(item => item.ID == marker.ID))
            return false;
        return await MatchManifestAsync(staging, marker, reader.ReadBaseCompletionAsync);

        async Task<bool> MatchManifestAsync(IDownloadStagingRelay manifestRelay, RcItem manifestMarker,
            Func<string, CancellationToken, Task<byte[]>> read)
        {
            var journal = new ReceiveManifestJournal(store, manifestRelay, taskId);
            try
            {
                var data = await read(target.BatchId, token);
                if (manifestMarker.Size != data.Length ||
                    (target.BaseFolderMarker is { } identity &&
                        !Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).Equals(identity.Sha256,
                            StringComparison.OrdinalIgnoreCase)) ||
                    !journal.HasIdentity(target.BatchId, target.DirectoryId, manifestMarker.ID!, data, baseFolder: true))
                    return false;
                var manifest = BatchCompletion.Decode(data, target.BatchId, target.DirectoryId);
                return manifest.Members.Any(member => member.Path == target.RelativePath) &&
                    (!requireCompleteManifest || journal.Matches(
                        target.BatchId, target.DirectoryId, manifestMarker.ID!, data, manifest, entries, baseFolder: true));
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }
    }

    internal static RcItem? FindBaseMarker(IReadOnlyList<RcItem> roots, RelayCleanupTarget target)
    {
        if (target.BaseFolderMarker is not { ObjectId.Length: > 0 } marker || marker.ObjectId == target.DirectoryId)
            return null;
        var name = target.BatchId + ".txt";
        return roots.Where(item => item.Path.Equals(name, StringComparison.OrdinalIgnoreCase) || item.ID == marker.ObjectId)
            .ToArray() is [{ IsDir: false, Size: > 0 and <= BatchCompletion.MaxBytes } found] &&
            found.Path == name && found.ID == marker.ObjectId ? found : null;
    }

    internal static bool IsSameBatch(IReadOnlyList<RcItem> entries, RelayCleanupTarget target, string name)
    {
        var relevant = entries.Where(item => item.ID == target.DirectoryId ||
            item.Path.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return relevant is [{ IsDir: true } directory] && directory.Path == name && directory.ID == target.DirectoryId;
    }

    internal static RelayCleanupTarget ReadTarget(WorkRecord landing)
    {
        if (landing.Status == WorkStatus.Skipped &&
            JsonSerializer.Deserialize<LandingSkipIntent>(landing.Intent) is { } skipped)
            return new(skipped.Scope, landing.Key.BatchId, skipped.DirectoryId, skipped.RelativePath, skipped.ObjectId,
                skipped.CompletionMarker, skipped.BaseFolderMarker);
        if (landing.Status == WorkStatus.Completed &&
            JsonSerializer.Deserialize<LandingIntent>(landing.Intent) is { } delivered)
            return new(delivered.Scope, landing.Key.BatchId, delivered.DirectoryId, delivered.RequestedPath, delivered.ObjectId,
                delivered.CompletionMarker, delivered.BaseFolderMarker);
        throw new InvalidDataException("Saved landing result lacks a cleanup target.");
    }

    private enum TargetObservation { Present, Absent, Ambiguous }
}
