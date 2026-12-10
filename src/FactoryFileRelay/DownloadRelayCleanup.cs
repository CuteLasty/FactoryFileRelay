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
        if (target.BaseFolderMarker is not null)
            return RelayCleanupStatus.NeedsReview;
        var scope = writer?.Scope ?? (relay as IDownloadStagingRelay)?.Scope;
        if (string.IsNullOrWhiteSpace(target.Scope) || target.Scope != scope ||
            string.IsNullOrWhiteSpace(target.DirectoryId) || string.IsNullOrWhiteSpace(target.ObjectId) ||
            target.RelativePath != relativePath)
            throw new InvalidOperationException("Cleanup scope or identity differs from the landing record.");
        if (target.CompletionMarker && BatchCompletion.IsReservedPath(relativePath))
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
        var name = target.CompletionMarker ? target.BatchId : target.BatchId + "_done";
        if (!IsSameBatch(await relay.ListPublicationAsync("", false, token), target, name))
            return TargetObservation.Ambiguous;
        var entries = await relay.ListPublicationAsync(name, true, token);
        if (target.CompletionMarker && !await VerifyManifestAsync(taskId, target, entries, requireCompleteManifest, token))
            return TargetObservation.Ambiguous;
        var matches = entries.Where(item => item.ID == target.ObjectId ||
            item.Path.Equals(target.RelativePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!IsSameBatch(await relay.ListPublicationAsync("", false, token), target, name))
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
        IReadOnlyList<RcItem> entries, bool requireCompleteManifest, CancellationToken token)
    {
        if (relay is not IDownloadStagingRelay staging || relay is not IBatchCompletionReader reader ||
            BatchCompletion.FindMarker(entries) is not { } marker ||
            entries.Count(item => item.ID == marker.ID) != 1)
            return false;

        var journal = new ReceiveManifestJournal(store, staging, taskId);
        try
        {
            var data = await reader.ReadCompletionAsync(target.BatchId, token);
            if (marker.Size != data.Length || !journal.HasIdentity(target.BatchId, target.DirectoryId, marker.ID!, data))
                return false;
            var manifest = BatchCompletion.Decode(data, target.BatchId, target.DirectoryId);
            return manifest.Members.Any(member => member.Path == target.RelativePath) &&
                (!requireCompleteManifest || journal.Matches(
                    target.BatchId, target.DirectoryId, marker.ID!, data, manifest, entries));
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    internal static bool IsSameBatch(IReadOnlyList<RcItem> entries, RelayCleanupTarget target, string name)
    {
        var relevant = entries.Where(item => item.ID == target.DirectoryId ||
            item.Path.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            item.Path.Equals(target.CompletionMarker ? target.BatchId + "_done" : target.BatchId, StringComparison.OrdinalIgnoreCase)).ToArray();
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
