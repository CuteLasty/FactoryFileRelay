using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay.Setup;

internal static class DriveOAuthConfiguration
{
    public static bool IsClientId(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9._-]+\.apps\.googleusercontent\.com\z");

    public static bool IsClientSecret(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9._-]+\z");

    public static string Create(string remote, string clientId, string clientSecret, bool upload)
    {
        if (!SetupRequest.IsRemoteName(remote) || !IsClientId(clientId) || !IsClientSecret(clientSecret))
            throw new ArgumentException("請提供有效的 remote、Google OAuth Client ID 與 Client Secret。");

        var scope = upload ? "drive" : "drive.readonly";
        return $"[{remote}]\ntype = drive\nclient_id = {clientId}\nclient_secret = {clientSecret}\nscope = {scope}\n";
    }

    public static bool HasRefreshToken(IEnumerable<string> lines, string remote)
    {
        var inRemote = false;
        foreach (var line in lines)
        {
            var value = line.Trim();
            if (value.StartsWith('[') && value.EndsWith(']'))
                inRemote = value.Equals($"[{remote}]", StringComparison.Ordinal);
            else if (inRemote)
            {
                var equals = value.IndexOf('=');
                if (equals < 0 || value[..equals].Trim() != "token")
                    continue;
                try
                {
                    using var token = JsonDocument.Parse(value[(equals + 1)..]);
                    return token.RootElement.ValueKind == JsonValueKind.Object &&
                        token.RootElement.TryGetProperty("refresh_token", out var refreshToken) &&
                        refreshToken.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(refreshToken.GetString());
                }
                catch (JsonException) { return false; }
            }
        }
        return false;
    }
}
