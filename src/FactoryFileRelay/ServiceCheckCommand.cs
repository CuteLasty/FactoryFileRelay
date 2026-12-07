using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

internal static class ServiceCheckCommand
{
    private sealed record TaskCheck(string Id, string LocalRoot, string Scope, bool NeedsLocalWrite);
    private sealed record Configuration(Uri Endpoint, string StateDirectory, TransferLogOptions? Log,
        TransferLogRole Role, IReadOnlyList<TaskCheck> Tasks, bool CheckCleanupCredential = false);

    public static int Run(string[] args, TextWriter output, TextWriter error,
        Func<Uri, string, Task>? checkRemote = null)
    {
        if (args is ["service-check", "credential-provider", var credentialFile])
            return CheckCredentialProvider(credentialFile, output);
        if (args is not (["service-check", "receive", _] or ["service-check", "receive", _, "--cleanup"]
            or ["service-check", "upload", _, _, _]))
        {
            error.WriteLine("Usage: FactoryFileRelay service-check receive <receive.yaml> [--cleanup] | service-check upload <loopback-url> <scan.yaml> <state-directory> | service-check credential-provider <absolute-token-file>");
            return 2;
        }

        try
        {
            var config = Load(args);
            using var state = StateSession.TryOpen(config.StateDirectory, createIfMissing: false);
            if (state is null)
            {
                error.WriteLine("Another FactoryFileRelay worker is running.");
                return 3;
            }

            int exit = 0;
            exit |= Check("stateWrite", null, () => VerifyDirectoryWrite(config.StateDirectory));
            if (config.CheckCleanupCredential || args is ["service-check", "receive", _, "--cleanup"])
                exit |= Check("cleanupCredential", null, () =>
                    DriveAccessTokenSource.FromEnvironment()(CancellationToken.None).GetAwaiter().GetResult());
            if (config.Log is { } options)
                exit |= Check("logFiles", null, () =>
                    new TransferRollingLog(config.StateDirectory, options, config.Role).VerifyWritableFiles());
            foreach (var task in config.Tasks)
            {
                exit |= Check("localRead", task.Id, () =>
                {
                    DownloadStaging.VerifyLocalRoot(task.LocalRoot);
                    using var entries = Directory.EnumerateFileSystemEntries(task.LocalRoot).GetEnumerator();
                    entries.MoveNext();
                });
                if (task.NeedsLocalWrite)
                    exit |= Check("localWrite", task.Id, () => VerifyDirectoryWrite(task.LocalRoot));
                exit |= Check("remoteList", task.Id, () =>
                    (checkRemote ?? CheckRemoteAsync)(config.Endpoint, task.Scope).GetAwaiter().GetResult());
            }
            return exit;
        }
        catch (Exception ex) when (IsCheckFailure(ex))
        {
            error.WriteLine($"Service check could not start ({ex.GetType().Name}).");
            return 2;
        }

        int Check(string check, string? taskId, Action action)
        {
            string? failure = null;
            try
            {
                action();
            }
            catch (RcException ex)
            {
                failure = ex.Failure.ToString();
            }
            catch (Exception ex) when (IsCheckFailure(ex))
            {
                failure = ex.GetType().Name;
            }
            output.WriteLine(JsonSerializer.Serialize(new { check, taskId, failure }));
            return failure is null ? 0 : 4;
        }
    }

    private static int CheckCredentialProvider(string credentialFile, TextWriter output)
    {
        string? failure = null;
        try
        {
            if (!Path.IsPathFullyQualified(credentialFile) || Path.GetFileName(credentialFile) is "" or "." or "..")
                throw new InvalidDataException("An absolute token file path is required.");

            var path = Path.GetFullPath(credentialFile);
            var directory = Path.GetDirectoryName(path)!;
            DownloadStaging.VerifyLocalRoot(directory);
            // Probe the provider's directory with synthetic content, without opening the credential file.
            var probe = Path.Combine(directory, $".ffr-provider-check-{Guid.NewGuid():N}.tmp");
            var replacement = probe + ".next";
            var probeCreated = false;
            var replacementCreated = false;
            try
            {
                using (var original = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    probeCreated = true;
                    original.WriteByte(0);
                }
                using (var next = new FileStream(replacement, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    replacementCreated = true;
                    next.WriteByte(1);
                }
                File.Move(replacement, probe, overwrite: true);
                replacementCreated = false;
                using var observed = new FileStream(probe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (observed.ReadByte() != 1)
                    throw new IOException("Credential replacement was not visible to a new reader.");
            }
            finally
            {
                try
                {
                    if (replacementCreated)
                        File.Delete(replacement);
                }
                finally
                {
                    if (probeCreated)
                        File.Delete(probe);
                }
            }
        }
        catch (Exception ex) when (IsCheckFailure(ex))
        {
            failure = ex.GetType().Name;
        }
        output.WriteLine(JsonSerializer.Serialize(new { check = "credentialProviderReplace", failure }));
        return failure is null ? 0 : 4;
    }

    private static Configuration Load(string[] args)
    {
        if (args[1] == "receive")
        {
            var receive = ReceiveConfiguration.Load(args[2]);
            return new(new Uri(receive.RcEndpoint), receive.StateDirectory, receive.RollingLog,
                TransferLogRole.Receive, receive.Tasks.Select(task =>
                    new TaskCheck(task.TaskId, task.DestinationRoot, task.DriveFolder, true)).ToArray(),
                receive.CleanupAfterReceive);
        }

        var upload = ScanConfiguration.Load(args[3]);
        var endpoint = new Uri(args[2]);
        RcloneRc.ValidateEndpoint(endpoint);
        return new(endpoint, UploadStageCommand.ValidateStateDirectory(upload, args[4]), upload.RollingLog,
            TransferLogRole.Upload, upload.Tasks.Select(task =>
                new TaskCheck(task.TaskId, task.SourceRoot, task.DriveFolder, task.DeleteSourceAfterPublish)).ToArray());
    }

    private static void VerifyDirectoryWrite(string directory)
    {
        DownloadStaging.VerifyLocalRoot(directory);
        var path = Path.Combine(directory, $".ffr-service-check-{Guid.NewGuid():N}.tmp");
        using var probe = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        probe.Flush();
    }

    private static async Task CheckRemoteAsync(Uri endpoint, string scope)
    {
        using var rc = new RcloneRc(endpoint, Environment.GetEnvironmentVariable("FFR_RC_USER") ?? "",
            Environment.GetEnvironmentVariable("FFR_RC_PASSWORD") ?? "", scope);
        await rc.ListPublicationAsync("", false, CancellationToken.None);
    }

    private static bool IsCheckFailure(Exception ex) =>
        ex is ArgumentException or UriFormatException or IOException or InvalidDataException or UnauthorizedAccessException
            or SqliteException or JsonException or NotSupportedException;
}
