using System.Text.RegularExpressions;

namespace FactoryFileRelay.Setup;

internal sealed record SetupRequest(string Role, string LocalDirectory, string Remote, string DriveFolder,
    string RcloneConfig, string? TaskConfiguration)
{
    public static SetupRequest Create(bool upload, string localDirectory, string remote, string folder,
        string rcloneConfig, string? taskConfiguration)
    {
        if (!File.Exists(rcloneConfig))
            throw new ArgumentException("請先完成 Google Drive 授權，或選擇既有的 rclone.conf。");
        if (!string.IsNullOrWhiteSpace(taskConfiguration))
        {
            if (!File.Exists(taskConfiguration))
                throw new ArgumentException("找不到要匯入的 YAML。");
            return new(upload ? "Upload" : "Receive", "", "", "", rcloneConfig, taskConfiguration);
        }

        if (!Path.IsPathFullyQualified(localDirectory) || !Directory.Exists(localDirectory))
            throw new ArgumentException("請選擇已存在的本機目錄。");
        folder = folder.Trim();
        if (!IsRemoteName(remote) || !folder.Split('/').All(IsFolderSegment))
            throw new ArgumentException("請輸入有效的 remote 名稱與 Drive 相對目錄，例如 relay/photos。");
        return new(upload ? "Upload" : "Receive", localDirectory, remote, folder, rcloneConfig, null);
    }

    public static bool IsRemoteName(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+\z");

    public static bool IsFolderSegment(string value) => !string.IsNullOrWhiteSpace(value) &&
        value is not ("." or "..") && !value.EndsWith('.') && !value.EndsWith(' ') &&
        !value.Any(character => char.IsControl(character) || character is '/' or '\\' or ':');
}
