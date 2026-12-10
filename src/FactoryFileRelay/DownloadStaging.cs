using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal interface IDownloadStagingRelay : IRelayFiles
{
    string Scope { get; }
    string LocalRoot { get; }
}

internal enum DownloadStagingStatus { Verified, UnverifiableSource, RemoteChanged, OutcomeUnknown, IntegrityFailed, AlreadyFinalized }

internal sealed record DownloadStagingResult(DownloadStagingStatus Status, string? TemporaryPath = null);
internal sealed record LandingIntent(string Scope, string LocalRoot, string DirectoryId, string ObjectId,
    string RequestedPath, string TemporaryName, FileFingerprint Fingerprint, string? TemporaryRelativePath = null,
    bool CompletionMarker = false, CompletionCleanupMarker? BaseFolderMarker = null)
{
    public string TemporaryLocation => TemporaryRelativePath ?? TemporaryName;
}

internal sealed class DownloadStaging(WorkStore store, IDownloadStagingRelay relay)
{
    public async Task<DownloadStagingResult> StageAsync(string taskId, DownloadBatchPlan batch, DownloadCandidate candidate,
        CancellationToken token, bool retryUnverified = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Regex.IsMatch(batch.BatchId, @"\A[0-9]+\z") || string.IsNullOrWhiteSpace(batch.DirectoryId) ||
            string.IsNullOrWhiteSpace(candidate.ObjectId) || !batch.Files.Contains(candidate))
            throw new ArgumentException("Invalid download candidate.");
        DownloadBatchPlanner.ValidateDestinationPath(candidate.RelativePath);
        if (candidate.Integrity != IntegrityResult.Match || candidate.Fingerprint is not { Size: >= 0 } fingerprint ||
            !TransferIntegrity.IsSha256(fingerprint.Sha256))
            return new(DownloadStagingStatus.UnverifiableSource);

        ArgumentException.ThrowIfNullOrWhiteSpace(relay.Scope);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relay.LocalRoot));
        VerifyLocalRoot(root);
        var key = new WorkKey(WorkOperation.Landing, taskId, batch.BatchId, candidate.RelativePath);
        var existing = store.Find(key);
        if (existing?.Status == WorkStatus.Skipped || (retryUnverified && existing?.Status != WorkStatus.Pending))
            return new(DownloadStagingStatus.AlreadyFinalized);
        var temporaryName = $".ffr-{Guid.NewGuid():N}.tmp";
        var fresh = new LandingIntent(relay.Scope, root, batch.DirectoryId, candidate.ObjectId, candidate.RelativePath,
            temporaryName, fingerprint, SiblingPath(candidate.RelativePath, temporaryName), batch.CompletionMarker, batch.BaseFolderMarker);
        var intent = fresh;
        if (existing is not null)
        {
            var saved = JsonSerializer.Deserialize<LandingIntent>(existing.Intent)
                ?? throw new InvalidDataException("Saved landing intent is invalid.");
            if ((saved with { TemporaryName = intent.TemporaryName, TemporaryRelativePath = intent.TemporaryRelativePath }) != intent)
            {
                if (retryUnverified)
                    return new(DownloadStagingStatus.RemoteChanged);
                throw new InvalidOperationException("Saved landing intent no longer matches this candidate.");
            }
            ValidateTemporaryLocation(saved);
            if (existing.Status != WorkStatus.Pending)
                return new(DownloadStagingStatus.AlreadyFinalized);
            intent = saved;
        }

        var planner = new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, taskId));
        if (!await planner.VerifyCandidateAsync(batch.BatchId, batch.DirectoryId, candidate, token,
                completionMarker: batch.CompletionMarker, baseFolderMarker: batch.BaseFolderMarker))
            return new(DownloadStagingStatus.RemoteChanged);
        VerifyLocalRoot(root);
        var copy = existing is null;
        if (retryUnverified)
        {
            if (SiblingPath(intent.RequestedPath, intent.TemporaryName) != intent.TemporaryLocation)
                return new(DownloadStagingStatus.IntegrityFailed);
            EnsureTemporaryParent(intent, create: false);
            var previousPath = Path.Combine(root, intent.TemporaryLocation);
            if (!await DownloadLanding.MatchesAsync(previousPath, fingerprint, token))
            {
                intent = fresh;
                copy = true;
            }
        }

        var temporaryPath = Path.Combine(root, intent.TemporaryLocation);
        if (copy)
        {
            EnsureTemporaryParent(intent, create: true);
            if (Path.Exists(temporaryPath))
                throw new IOException("Reserved temporary name already exists.");
            token.ThrowIfCancellationRequested();
            var serialized = JsonSerializer.Serialize(intent);
            var saved = existing is null ? store.TryBegin(key, serialized)
                : store.TryReplacePendingLandingIntent(existing, serialized);
            if (!saved)
                throw new InvalidOperationException("Landing intent changed or has a finalization record.");
            try
            {
                await relay.CopyAsync($"{batch.Folder}/{candidate.RelativePath}", intent.TemporaryLocation, upload: false, token);
            }
            catch (RcException ex) when (ex.Failure == RcFailure.OutcomeUnknown)
            {
                return new(DownloadStagingStatus.OutcomeUnknown);
            }
        }

        EnsureTemporaryParent(intent, create: false);
        if (!File.Exists(temporaryPath))
            return new(DownloadStagingStatus.OutcomeUnknown);
        if ((File.GetAttributes(temporaryPath) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Temporary path is not an ordinary file.");
        await using var stream = File.OpenRead(temporaryPath);
        var actual = await TransferIntegrity.ReadAsync(stream, token);
        if (actual.Size != fingerprint.Size || !string.Equals(actual.Sha256, fingerprint.Sha256, StringComparison.OrdinalIgnoreCase))
            return new(DownloadStagingStatus.IntegrityFailed);
        if (!await planner.VerifyCandidateAsync(batch.BatchId, batch.DirectoryId, candidate, token,
                completionMarker: batch.CompletionMarker, baseFolderMarker: batch.BaseFolderMarker))
            return new(DownloadStagingStatus.RemoteChanged);
        return new(DownloadStagingStatus.Verified, temporaryPath);
    }

    internal static string SiblingPath(string relative, string name) => relative[..(relative.LastIndexOf('/') + 1)] + name;

    internal static void ValidateTemporaryLocation(LandingIntent intent)
    {
        if (!Regex.IsMatch(intent.TemporaryName, @"\A\.ffr-[0-9a-f]{32}\.tmp\z") ||
            (intent.TemporaryRelativePath is not null &&
             intent.TemporaryRelativePath != SiblingPath(intent.RequestedPath, intent.TemporaryName)))
            throw new InvalidDataException("Saved temporary path is invalid.");
    }

    internal static void EnsureTemporaryParent(LandingIntent intent, bool create)
    {
        VerifyLocalRoot(intent.LocalRoot);
        var parent = intent.LocalRoot;
        foreach (var part in intent.TemporaryLocation.Split('/')[..^1])
        {
            parent = Path.Combine(parent, part);
            if (create && !Path.Exists(parent))
                Directory.CreateDirectory(parent);
            VerifyLocalRoot(parent);
        }
    }

    internal static void VerifyLocalRoot(string root)
    {
        for (DirectoryInfo? directory = new(root); directory is not null; directory = directory.Parent)
        {
            if ((File.GetAttributes(directory.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Download staging requires an existing non-linked local directory.");
        }
    }
}
