using System.Text.Json;

namespace FactoryFileRelay;

internal enum DownloadLandingStatus { Delivered, StagingBlocked, NeedsReview }
internal sealed record DownloadLandingResult(DownloadLandingStatus Status, string? FinalRelativePath = null,
    DownloadStagingStatus? StagingStatus = null);

internal sealed class DownloadLanding(WorkStore store, IDownloadStagingRelay relay)
{
    public async Task<DownloadLandingResult> LandAsync(string taskId, DownloadBatchPlan batch, DownloadCandidate candidate,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DownloadBatchPlanner.ValidateDestinationPath(candidate.RelativePath);
        var key = new WorkKey(WorkOperation.Landing, taskId, batch.BatchId, candidate.RelativePath);
        var renameKey = key with { Operation = WorkOperation.LandingRename };
        var rename = store.Find(renameKey);
        if (rename is null)
        {
            var staged = await new DownloadStaging(store, relay).StageAsync(taskId, batch, candidate, token);
            if (staged.Status != DownloadStagingStatus.Verified)
                return new(DownloadLandingStatus.StagingBlocked, StagingStatus: staged.Status);
        }

        var record = store.Find(key) ?? throw new InvalidOperationException("Landing intent is missing.");
        var intent = JsonSerializer.Deserialize<LandingIntent>(record.Intent)
            ?? throw new InvalidDataException("Saved landing intent is invalid.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relay.LocalRoot));
        if (!batch.Files.Contains(candidate) || intent.Scope != relay.Scope || intent.LocalRoot != root ||
            intent.RequestedPath != candidate.RelativePath || intent.DirectoryId != batch.DirectoryId ||
            intent.ObjectId != candidate.ObjectId || intent.Fingerprint != candidate.Fingerprint)
            throw new InvalidOperationException("Landing intent no longer matches the download candidate.");
        DownloadStaging.ValidateTemporaryLocation(intent);
        if (DownloadStaging.SiblingPath(intent.RequestedPath, intent.TemporaryName) != intent.TemporaryLocation)
            return new(DownloadLandingStatus.NeedsReview);
        DownloadStaging.EnsureTemporaryParent(intent, create: false);

        var temporary = Path.Combine(root, intent.TemporaryLocation);
        var final = rename?.Intent ?? ChooseName(root, intent.RequestedPath);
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
                !await new DownloadBatchPlanner(relay).VerifyCandidateAsync(batch.BatchId, batch.DirectoryId, candidate, token))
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

    private static async Task<bool> MatchesAsync(string path, FileFingerprint expected, CancellationToken token)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            return false;
        await using var stream = File.OpenRead(path);
        var actual = await TransferIntegrity.ReadAsync(stream, token);
        return actual.Size == expected.Size && string.Equals(actual.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
