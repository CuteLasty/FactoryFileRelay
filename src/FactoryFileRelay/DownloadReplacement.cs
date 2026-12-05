using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal sealed record LandingReplaceIntent(string FinalPath, string BackupName, FileFingerprint PreviousFingerprint);

internal sealed class DownloadReplacement(WorkStore store)
{
    public async Task<DownloadLandingResult> ReplaceAsync(WorkKey key, WorkStatus status, LandingIntent landing,
        WorkRecord? prior, CancellationToken token)
    {
        if (status == WorkStatus.Completed && prior is not null)
            return new(DownloadLandingStatus.Delivered, landing.RequestedPath);
        if (status != WorkStatus.Pending)
            return new(DownloadLandingStatus.NeedsReview);

        var temporary = Path.Combine(landing.LocalRoot, landing.TemporaryLocation);
        var destination = Path.Combine(landing.LocalRoot, landing.RequestedPath);
        var parent = Path.GetDirectoryName(destination)!;
        if (!OperatingSystem.IsWindows() || !IsLocalNtfs(parent) ||
            !string.Equals(parent, Path.GetDirectoryName(temporary), StringComparison.Ordinal))
            throw new PlatformNotSupportedException("Overwrite requires a verified local NTFS destination.");

        LandingReplaceIntent intent;
        if (prior is null)
        {
            if (!IsOrdinaryFile(destination) || !await DownloadLanding.MatchesAsync(temporary, landing.Fingerprint, token))
                return new(DownloadLandingStatus.NeedsReview);
            FileFingerprint previous;
            await using (var existing = File.OpenRead(destination))
                previous = await TransferIntegrity.ReadAsync(existing, token);
            intent = new(landing.RequestedPath, $".ffr-{Guid.NewGuid():N}.bak", previous);
            var backupPath = Path.Combine(parent, intent.BackupName);
            DownloadStaging.EnsureTemporaryParent(landing, create: false);
            if (Path.Exists(backupPath) || !await DownloadLanding.MatchesAsync(destination, previous, token))
                return new(DownloadLandingStatus.NeedsReview);
            token.ThrowIfCancellationRequested();
            if (!store.TryBegin(key with { Operation = WorkOperation.LandingReplace }, JsonSerializer.Serialize(intent)))
                throw new InvalidOperationException("Overwrite intent already exists.");
            try
            {
                File.Replace(temporary, destination, backupPath, ignoreMetadataErrors: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve all paths. Some replacement errors can leave the original under the backup name.
                return new(DownloadLandingStatus.NeedsReview);
            }
        }
        else
        {
            intent = JsonSerializer.Deserialize<LandingReplaceIntent>(prior.Intent)
                ?? throw new InvalidDataException("Saved overwrite intent is invalid.");
            if (intent.FinalPath != landing.RequestedPath ||
                !Regex.IsMatch(intent.BackupName, @"\A\.ffr-[0-9a-f]{32}\.bak\z"))
                throw new InvalidDataException("Saved overwrite paths do not match the landing intent.");
        }

        var backup = Path.Combine(parent, intent.BackupName);
        DownloadStaging.EnsureTemporaryParent(landing, create: false);
        if (Path.Exists(temporary) || !await DownloadLanding.MatchesAsync(destination, landing.Fingerprint, token) ||
            !await DownloadLanding.MatchesAsync(backup, intent.PreviousFingerprint, token))
            return new(DownloadLandingStatus.NeedsReview);
        if (!store.TrySaveResult(key, WorkStatus.Completed))
            throw new InvalidOperationException("Landing status changed before replacement completion.");
        return new(DownloadLandingStatus.Delivered, landing.RequestedPath);
    }

    private static bool IsOrdinaryFile(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static bool IsLocalNtfs(string path)
    {
        var driveRoot = Path.GetPathRoot(path);
        if (driveRoot is null || driveRoot.StartsWith(@"\\", StringComparison.Ordinal))
            return false;
        var drive = new DriveInfo(driveRoot);
        return drive.DriveType == DriveType.Fixed && drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
    }
}
