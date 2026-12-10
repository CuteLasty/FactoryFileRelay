using System.Text.Json;

namespace FactoryFileRelay;

internal enum DownloadCollisionPolicy { Rename, Skip, Overwrite }
internal enum DownloadLandingStatus { Delivered, Skipped, StagingBlocked, NeedsReview }
internal sealed record DownloadLandingResult(DownloadLandingStatus Status, string? FinalRelativePath = null,
    DownloadStagingStatus? StagingStatus = null);
internal sealed record LandingSkipIntent(string Scope, string LocalRoot, string DirectoryId, string ObjectId, string RelativePath,
    bool CompletionMarker = false, CompletionCleanupMarker? BaseFolderMarker = null);

internal sealed class DownloadLanding(WorkStore store, IDownloadStagingRelay relay)
{
    public async Task<DownloadLandingResult> LandAsync(string taskId, DownloadBatchPlan batch, DownloadCandidate candidate,
        CancellationToken token, DownloadCollisionPolicy collision = DownloadCollisionPolicy.Rename,
        bool retryUnverified = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(collision) || !batch.Files.Contains(candidate) || string.IsNullOrWhiteSpace(relay.Scope) ||
            string.IsNullOrWhiteSpace(batch.DirectoryId) || string.IsNullOrWhiteSpace(candidate.ObjectId))
            throw new ArgumentException("Invalid landing candidate or collision policy.");
        DownloadBatchPlanner.ValidateDestinationPath(candidate.RelativePath);
        var key = new WorkKey(WorkOperation.Landing, taskId, batch.BatchId, candidate.RelativePath);
        var renameKey = key with { Operation = WorkOperation.LandingRename };
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relay.LocalRoot));
        var existing = store.Find(key);
        var rename = store.Find(renameKey);
        var replaceKey = key with { Operation = WorkOperation.LandingReplace };
        var replacement = store.Find(replaceKey);
        if (retryUnverified && (existing?.Status != WorkStatus.Pending || rename is not null || replacement is not null ||
                store.Find(key with { Operation = WorkOperation.Cleanup }) is not null))
            return new(DownloadLandingStatus.NeedsReview);
        var skipIntent = new LandingSkipIntent(relay.Scope, root, batch.DirectoryId, candidate.ObjectId, candidate.RelativePath,
            batch.CompletionMarker, batch.BaseFolderMarker);
        if (existing?.Status == WorkStatus.Skipped)
        {
            if (JsonSerializer.Deserialize<LandingSkipIntent>(existing.Intent) != skipIntent)
                throw new InvalidOperationException("Saved Skip no longer matches the download candidate.");
            return new(DownloadLandingStatus.Skipped, candidate.RelativePath);
        }

        if (rename is not null && replacement is not null)
            throw new InvalidDataException("Conflicting finalization intents.");
        if (collision == DownloadCollisionPolicy.Skip && existing is null && rename is null)
        {
            var skipped = await TrySkipAsync(key, batch, candidate, skipIntent, token);
            if (skipped is not null)
                return skipped;
        }

        if (rename is null && replacement is null)
        {
            var staged = await new DownloadStaging(store, relay).StageAsync(taskId, batch, candidate, token, retryUnverified);
            if (staged.Status != DownloadStagingStatus.Verified)
                return new(DownloadLandingStatus.StagingBlocked, StagingStatus: staged.Status);
        }

        var record = store.Find(key) ?? throw new InvalidOperationException("Landing intent is missing.");
        var intent = JsonSerializer.Deserialize<LandingIntent>(record.Intent)
            ?? throw new InvalidDataException("Saved landing intent is invalid.");
        if (!batch.Files.Contains(candidate) || intent.Scope != relay.Scope || intent.LocalRoot != root ||
            intent.RequestedPath != candidate.RelativePath || intent.DirectoryId != batch.DirectoryId ||
            intent.ObjectId != candidate.ObjectId || intent.Fingerprint != candidate.Fingerprint ||
            intent.CompletionMarker != batch.CompletionMarker || intent.BaseFolderMarker != batch.BaseFolderMarker)
            throw new InvalidOperationException("Landing intent no longer matches the download candidate.");
        DownloadStaging.ValidateTemporaryLocation(intent);
        if (DownloadStaging.SiblingPath(intent.RequestedPath, intent.TemporaryName) != intent.TemporaryLocation)
            return new(DownloadLandingStatus.NeedsReview);
        DownloadStaging.EnsureTemporaryParent(intent, create: false);

        var temporary = Path.Combine(root, intent.TemporaryLocation);
        if (replacement is not null || (rename is null && collision == DownloadCollisionPolicy.Overwrite &&
                Path.Exists(Path.Combine(root, intent.RequestedPath))))
            return await new DownloadReplacement(store).ReplaceAsync(key, record.Status, intent, replacement, token);

        var final = rename?.Intent ?? (collision == DownloadCollisionPolicy.Rename ? ChooseName(root, intent.RequestedPath) : intent.RequestedPath);
        DownloadBatchPlanner.ValidateDestinationPath(final);
        if (DownloadStaging.SiblingPath(intent.RequestedPath, final.Split('/')[^1]) != final ||
            string.Equals(final, intent.TemporaryLocation, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Saved final path is outside the intended directory.");
        var destination = Path.Combine(root, final);

        if (record.Status == WorkStatus.Completed && rename is not null)
            return new(DownloadLandingStatus.Delivered, final);
        if (record.Status != WorkStatus.Pending)
            return new(DownloadLandingStatus.NeedsReview);

        if (Path.Exists(temporary))
        {
            if (Path.Exists(destination) || !await MatchesAsync(temporary, intent.Fingerprint, token))
                return new(DownloadLandingStatus.NeedsReview);
            if (rename is not null &&
                !await new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, taskId))
                    .VerifyCandidateAsync(batch.BatchId, batch.DirectoryId, candidate, token,
                    completionMarker: batch.CompletionMarker, baseFolderMarker: batch.BaseFolderMarker))
                return new(DownloadLandingStatus.NeedsReview);
            token.ThrowIfCancellationRequested();
            if (rename is null && !store.TryBegin(renameKey, final))
                throw new InvalidOperationException("Final path was already selected.");
            DownloadStaging.EnsureTemporaryParent(intent, create: false);
            File.Move(temporary, destination, overwrite: false);
        }
        else if (rename is null)
        {
            return new(DownloadLandingStatus.NeedsReview);
        }

        if (!await MatchesAsync(destination, intent.Fingerprint, token))
            return new(DownloadLandingStatus.NeedsReview);
        if (!store.TrySaveResult(key, WorkStatus.Completed))
            throw new InvalidOperationException("Landing status changed before completion.");
        return new(DownloadLandingStatus.Delivered, final);
    }

    private async Task<DownloadLandingResult?> TrySkipAsync(WorkKey key, DownloadBatchPlan batch,
        DownloadCandidate candidate, LandingSkipIntent intent, CancellationToken token)
    {
        DownloadStaging.VerifyLocalRoot(intent.LocalRoot);
        var destination = Path.Combine(intent.LocalRoot, intent.RelativePath);
        if (!Path.Exists(destination))
            return null;
        if (!IsOrdinaryDestination(destination))
            return new(DownloadLandingStatus.NeedsReview);
        if (!await new DownloadBatchPlanner(relay, new ReceiveManifestJournal(store, relay, key.TaskId))
            .VerifyCandidateAsync(batch.BatchId, batch.DirectoryId,
                candidate, token, requireFingerprint: false, completionMarker: batch.CompletionMarker,
                baseFolderMarker: batch.BaseFolderMarker) || !IsOrdinaryDestination(destination))
            return new(DownloadLandingStatus.NeedsReview);

        token.ThrowIfCancellationRequested();
        if (!store.TryRecordLandingSkip(key, JsonSerializer.Serialize(intent)))
            throw new InvalidOperationException("Landing result was already recorded.");
        return new(DownloadLandingStatus.Skipped, intent.RelativePath);
    }

    private static bool IsOrdinaryDestination(string destination)
    {
        try
        {
            DownloadStaging.VerifyLocalRoot(Path.GetDirectoryName(destination)!);
            return (File.GetAttributes(destination) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string ChooseName(string root, string requested)
    {
        if (!Path.Exists(Path.Combine(root, requested)))
            return requested;
        var name = requested.Split('/')[^1];
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var suffix = 1; ; suffix++)
        {
            var proposed = DownloadStaging.SiblingPath(requested, $"{stem} ({suffix}){extension}");
            if (!Path.Exists(Path.Combine(root, proposed)))
                return proposed;
        }
    }

    internal static async Task<bool> MatchesAsync(string path, FileFingerprint expected, CancellationToken token)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            return false;
        await using var stream = File.OpenRead(path);
        var actual = await TransferIntegrity.ReadAsync(stream, token);
        return actual.Size == expected.Size && string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
