using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace FactoryFileRelay.Tests;

public sealed class IsolatedDriveCleanupFactAttribute : FactAttribute
{
    public IsolatedDriveCleanupFactAttribute(bool load = false, bool hundredFiles = false)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT")) ||
            (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN_FILE"))))
            Skip = "Requires an isolated Drive root and a cleanup credential.";
        else if (load && Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_LOAD") != "1")
            Skip = "Set FFR_DRIVE_TEST_LOAD=1 to transfer the larger workload.";
        else if (hundredFiles && Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_100_FILES") != "1")
            Skip = "Set FFR_DRIVE_TEST_100_FILES=1 to transfer the 500 MiB workload.";
    }
}

[Collection("Isolated Drive")]
public sealed class DriveEndToEndTests(ITestOutputHelper output)
{
    [IsolatedDriveCleanupFact]
    public Task ParallelUploadAndReceiveKeepMatchingNamesIsolatedAndCleanAcrossReruns() =>
        RunAsync(filesPerTask: 1, bytesPerFile: 9, autoCleanup: true);

    [IsolatedDriveCleanupFact(load: true)]
    public Task ParallelRelayMeasuresMultiFileImageSizeWorkload() =>
        RunAsync(filesPerTask: 3, bytesPerFile: 5 * 1024 * 1024, autoCleanup: false);

    [IsolatedDriveCleanupFact(load: true)]
    public Task ParallelUploadWatchPublishesNewlyEligibleFilesOnTheNextRound() =>
        RunAsync(filesPerTask: 2, bytesPerFile: 5 * 1024 * 1024, autoCleanup: true, firstWaveSize: 1);

    [IsolatedDriveCleanupFact(load: true)]
    public Task ParallelRelayMeasuresScheduledBacklog() =>
        RunAsync(filesPerTask: 12, bytesPerFile: 5 * 1024 * 1024, autoCleanup: false, firstWaveSize: 6,
            waitForEligibility: true);

    [IsolatedDriveCleanupFact(load: true, hundredFiles: true)]
    public Task ParallelRelayMeasuresHundredFileBacklog() =>
        RunAsync(filesPerTask: 50, bytesPerFile: 5 * 1024 * 1024, autoCleanup: false, firstWaveSize: 25,
            waitForEligibility: true, timeoutMinutes: 45);

    [IsolatedDriveCleanupFact]
    public Task CleanupResumesAfterReplacingRejectedCredentialFile() =>
        RunAsync(filesPerTask: 1, bytesPerFile: 9, autoCleanup: false, rotateCleanupCredential: true);

    private async Task RunAsync(int filesPerTask, int bytesPerFile, bool autoCleanup, int firstWaveSize = 0,
        bool waitForEligibility = false, int? timeoutMinutes = null, bool rotateCleanupCredential = false)
    {
        var staggered = firstWaveSize > 0;
        var endpoint = new Uri(Required("FFR_DRIVE_TEST_RC_URL"));
        var root = Required("FFR_DRIVE_TEST_ROOT");
        var user = Required("FFR_RC_USER");
        var password = Required("FFR_RC_PASSWORD");
        var container = "ffr-e2e-" + Guid.NewGuid().ToString("N");
        var scope = root + (root.EndsWith(':') ? "" : "/") + container;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(30),
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        using var remote = new RcloneRc(endpoint, user, password, scope);
        var fixture = Directory.CreateTempSubdirectory("ffr-e2e-");
        using var timeout = new CancellationTokenSource(
            TimeSpan.FromMinutes(timeoutMinutes ?? (waitForEligibility ? 12 : autoCleanup && !staggered ? 2 : 5)));
        var token = timeout.Token;
        var members = Enumerable.Range(1, filesPerTask).Select(i => $"nested/photo-{i:D3}.bin").ToArray();
        var firstWave = members.Take(firstWaveSize).ToArray();
        var secondWaveMembers = members.Skip(firstWaveSize).ToArray();
        string[] tasks = ["product-a", "product-b"];
        var hashes = new Dictionary<(string Task, string Member), byte[]>();
        var uploadYaml = Path.Combine(fixture.FullName, "scan.yaml");
        var receiveYaml = Path.Combine(fixture.FullName, "receive.yaml");
        var uploadState = fixture.CreateSubdirectory("upload-state").FullName;
        var receiveState = fixture.CreateSubdirectory("receive-state").FullName;
        var created = false;
        var folderIds = new Dictionary<string, string?>();

        try
        {
            foreach (var task in tasks)
            {
                fixture.CreateSubdirectory($"out-{task}/nested");
                fixture.CreateSubdirectory($"in-{task}");
                foreach (var member in members)
                {
                    var payload = RandomNumberGenerator.GetBytes(bytesPerFile);
                    hashes.Add((task, member), SHA256.HashData(payload));
                    var path = SourcePath(task, member);
                    await File.WriteAllBytesAsync(path, payload, token);
                    if (staggered)
                        File.SetLastWriteTimeUtc(path, firstWave.Contains(member) ? DateTime.UtcNow.AddMinutes(-2) : DateTime.UtcNow.AddHours(1));
                }
            }
            await File.WriteAllTextAsync(uploadYaml, "tasks:\n" + string.Join('\n', tasks.Select(task => $"""
                  - taskId: {task}
                    sourceRoot: out-{task}
                    driveFolder: "{scope}/{task}"
                    waitMinutes: {(staggered ? 1 : 0)}
                """)), token);
            await CallAsync("operations/mkdir", container, token);
            created = true;
            foreach (var task in tasks)
                await CallAsync("operations/mkdir", $"{container}/{task}", token);
            var folders = await remote.ListPublicationAsync("", false, token);
            foreach (var task in tasks)
                folderIds.Add(task, Assert.Single(folders, item => item.IsDir && item.Path == task).ID);
            await File.WriteAllTextAsync(receiveYaml, $"""
                rcEndpoint: {endpoint.AbsoluteUri}
                stateDirectory: receive-state
                maxParallel: 2
                cleanupAfterReceive: {(autoCleanup ? "true" : "false")}
                tasks:
                """ + "\n" + string.Join('\n', tasks.Select(task => $"""
                  - taskId: {task}
                    destinationRoot: in-{task}
                    driveFolder: "{scope}/{task}"
                    baseFolderId: "{folderIds[task]}"
                """)), token);
            var timing = Stopwatch.StartNew();
            await VerifyUploadRoundAsync(expected: staggered ? firstWaveSize : filesPerTask, secondWave: staggered);
            output.WriteLine($"Two-task upload elapsed milliseconds: {timing.ElapsedMilliseconds}");
            timing.Restart();
            VerifyReceiveRound(expected: filesPerTask);
            output.WriteLine($"Two-task receive{(autoCleanup ? " and cleanup" : "")} round elapsed milliseconds: {timing.ElapsedMilliseconds}");
            if (!autoCleanup)
            {
                timing.Restart();
                if (rotateCleanupCredential)
                    VerifyCleanupAfterCredentialRotation();
                else
                    VerifyCleanupRound(expected: filesPerTask);
                output.WriteLine($"Two-task cleanup elapsed milliseconds: {timing.ElapsedMilliseconds}");
            }
            await VerifyUploadRoundAsync(expected: 0);
            VerifyReceiveRound(expected: 0);
            if (!autoCleanup)
                VerifyCleanupRound(expected: 0);
            foreach (var task in tasks)
            {
                var incoming = Path.Combine(fixture.FullName, $"in-{task}");
                Assert.Equal(members.Select(member => Path.Combine(incoming, member.Replace('/', Path.DirectorySeparatorChar))),
                    Directory.EnumerateFiles(incoming, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
                foreach (var member in members)
                {
                    var expected = hashes[(task, member)];
                    Assert.Equal(expected, await HashAsync(Path.Combine(incoming, member)));
                    Assert.Equal(expected, await HashAsync(Path.Combine(fixture.FullName, $"out-{task}", member)));
                }
            }
            Assert.All(await remote.ListPublicationAsync("", true, token), item => Assert.True(item.IsDir));
        }
        finally
        {
            try
            {
                if (created)
                {
                    var entries = await remote.ListPublicationAsync("", true, CancellationToken.None);
                    foreach (var file in entries.Where(item => !item.IsDir))
                        await CallAsync("operations/deletefile", $"{container}/{file.Path}", CancellationToken.None);
                    foreach (var folder in entries.Where(item => item.IsDir).OrderByDescending(item => item.Path.Length))
                        await CallAsync("operations/rmdir", $"{container}/{folder.Path}", CancellationToken.None);
                    await CallAsync("operations/rmdir", container, CancellationToken.None);
                }
            }
            finally
            {
                fixture.Delete(recursive: true);
            }
        }

        async Task VerifyUploadRoundAsync(int expected, bool secondWave = false)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { typeof(Program).Assembly.Location, "upload-watch-all",
                endpoint.AbsoluteUri, uploadYaml, uploadState, secondWave ? (waitForEligibility ? "65" : "5") : "3600",
                "2", "--stop-on-eof" })
                start.ArgumentList.Add(argument);
            using var worker = Process.Start(start)!;
            try
            {
                var round = Stopwatch.StartNew();
                var first = await ReadSummariesAsync(expected);
                List<string>? second = null;
                if (secondWave)
                {
                    ReportBacklog(1, expected, round.ElapsedMilliseconds);
                    var modified = waitForEligibility ? DateTime.UtcNow : DateTime.UtcNow.AddMinutes(-2);
                    foreach (var task in tasks)
                        foreach (var member in secondWaveMembers)
                            File.SetLastWriteTimeUtc(SourcePath(task, member), modified);
                    var next = Stopwatch.StartNew();
                    second = await ReadSummariesAsync(secondWaveMembers.Length);
                    ReportBacklog(2, expected + secondWaveMembers.Length, next.ElapsedMilliseconds);
                    if (waitForEligibility)
                    {
                        var eligibilityWait = TimeSpan.FromMinutes(1).TotalMilliseconds;
                        Assert.True(next.ElapsedMilliseconds >= eligibilityWait);
                        output.WriteLine($"Second wave modification to publication milliseconds: {next.ElapsedMilliseconds}");
                        output.WriteLine($"Second wave eligibility to publication milliseconds: {next.ElapsedMilliseconds - eligibilityWait}");
                    }
                    else
                    {
                        output.WriteLine($"Second wave eligibility to published summaries milliseconds: {next.ElapsedMilliseconds}");
                    }
                    for (var index = 0; index < tasks.Length; index++)
                        Assert.NotEqual(first[index], second[index]);
                }
                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                Assert.Equal(0, worker.ExitCode);
                Assert.Empty(await worker.StandardError.ReadToEndAsync(token));
                if (second is not null)
                {
                    using var state = StateSession.TryOpen(uploadState)!;
                    for (var index = 0; index < tasks.Length; index++)
                    {
                        Assert.Equal(firstWave, state.Store.FindUploadBatch(tasks[index], first[index])!.Members);
                        Assert.Equal(secondWaveMembers, state.Store.FindUploadBatch(tasks[index], second[index])!.Members);
                    }
                }

                async Task<List<string>> ReadSummariesAsync(int count)
                {
                    var batches = new List<string>();
                    foreach (var task in tasks)
                    {
                        var line = await worker.StandardOutput.ReadLineAsync(token);
                        Assert.True(line is not null, $"Upload worker stopped before reporting: {await ExplainExitAsync(line)}");
                        output.WriteLine(line);
                        using var summary = JsonDocument.Parse(line);
                        Assert.Equal(task, summary.RootElement.GetProperty("taskId").GetString());
                        Assert.Equal(count, summary.RootElement.GetProperty("publishedFiles").GetInt32());
                        Assert.Equal((decimal)count * bytesPerFile, summary.RootElement.GetProperty("publishedBytes").GetDecimal());
                        if (count > 0)
                            batches.Add(Assert.Single(summary.RootElement.GetProperty("batches").EnumerateArray())
                                .GetProperty("batchId").GetString()!);
                    }
                    return batches;
                }

                async Task<string> ExplainExitAsync(string? summary)
                {
                    if (summary is not null)
                        return "";
                    await worker.WaitForExitAsync(token);
                    return $"{worker.ExitCode}: {await worker.StandardError.ReadToEndAsync(token)}";
                }
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill();
                    await worker.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }

        void VerifyReceiveRound(int expected)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["download-once", receiveYaml], stdout, stderr));
            Assert.Empty(stderr.ToString());
            var rows = stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(tasks.Length, rows.Length);
            for (var index = 0; index < tasks.Length; index++)
            {
                using var summary = JsonDocument.Parse(rows[index]);
                Assert.Equal(tasks[index], summary.RootElement.GetProperty("taskId").GetString());
                Assert.Equal(expected, summary.RootElement.GetProperty("delivered").GetInt32());
                Assert.Equal((decimal)expected * bytesPerFile, summary.RootElement.GetProperty("deliveredBytes").GetDecimal());
                if (autoCleanup)
                {
                    Assert.Equal(expected, summary.RootElement.GetProperty("cleanedFiles").GetInt32());
                    Assert.Equal(expected == 0 ? 0 : staggered ? 2 : 1, summary.RootElement.GetProperty("finalizedBatches").GetInt32());
                }
            }
        }

        string SourcePath(string task, string member) => Path.Combine(fixture.FullName, $"out-{task}", member);

        void ReportBacklog(int round, int filesPerTaskInBacklog, long elapsedMilliseconds)
        {
            var files = tasks.Length * filesPerTaskInBacklog;
            output.WriteLine($"Round {round}: accumulated {files} published files, {(long)files * bytesPerFile} bytes; elapsed milliseconds: {elapsedMilliseconds}");
        }

        void VerifyCleanupRound(int expected)
        {
            foreach (var task in tasks)
            {
                var timing = Stopwatch.StartNew();
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                Assert.Equal(0, CliApplication.Run(["download-cleanup", receiveYaml, task, "--finalize"], stdout, stderr));
                Assert.Empty(stderr.ToString());
                using var summary = JsonDocument.Parse(stdout.ToString());
                Assert.Equal(expected, summary.RootElement.GetProperty("completed").GetInt32());
                Assert.Equal(expected == 0 ? 0 : staggered ? 2 : 1, summary.RootElement.GetProperty("finalizedBatches").GetInt32());
                if (expected > 0)
                    output.WriteLine($"Task {task} cleanup elapsed milliseconds: {timing.ElapsedMilliseconds}");
            }
        }

        void VerifyCleanupAfterCredentialRotation()
        {
            var validCredential = DriveAccessTokenSource.FromEnvironment()(token).GetAwaiter().GetResult();
            var tokenPath = Path.Combine(fixture.FullName, "cleanup-token");
            var replacementPath = Path.Combine(fixture.FullName, "cleanup-token-next");
            using var api = DriveConditionalTrash.CreateClient();
            var cleanup = new DriveConditionalTrash(api, DriveAccessTokenSource.Create(null, tokenPath));
            using var state = StateSession.TryOpen(receiveState)!;
            foreach (var task in tasks)
            {
                File.WriteAllText(tokenPath, "invalid-fixture-token");
                using var relay = new RcloneDownloadRelay(endpoint, user, password, $"{scope}/{task}",
                    Path.Combine(fixture.FullName, $"in-{task}"), trash: cleanup);
                var cycle = new DownloadCleanupCycle(state.Store, relay, folderIds[task]!);
                var landing = Assert.Single(state.Store.LandingsAwaitingCleanup(task));
                var cleanupKey = landing.Key with { Operation = WorkOperation.Cleanup };
                var rejected = cycle.RunAsync(task, finalize: true, token).GetAwaiter().GetResult();
                Assert.Equal(0, rejected.Completed);
                Assert.Equal(1, rejected.NeedsReview);
                Assert.Equal(0, rejected.FinalizedBatches);
                Assert.Null(state.Store.Find(cleanupKey));
                var remoteFiles = relay.ListPublicationAsync(landing.Key.BatchId, true, token).GetAwaiter().GetResult();
                Assert.Contains(remoteFiles, file => !file.IsDir && file.Path == landing.Key.RelativePath);
                Assert.Contains(relay.ListPublicationAsync("", false, token).GetAwaiter().GetResult(),
                    file => !file.IsDir && file.Path == landing.Key.BatchId + ".txt");

                File.WriteAllText(replacementPath, validCredential);
                File.Move(replacementPath, tokenPath, overwrite: true);
                var resumed = cycle.RunAsync(task, finalize: true, token).GetAwaiter().GetResult();
                Assert.False(resumed.Incomplete);
                Assert.Equal(1, resumed.Completed);
                Assert.Equal(1, resumed.FinalizedBatches);
                Assert.Equal(WorkStatus.Completed, state.Store.Find(cleanupKey)!.Status);
            }
        }

        async Task<byte[]> HashAsync(string path)
        {
            await using var stream = File.OpenRead(path);
            return await SHA256.HashDataAsync(stream, token);
        }

        async Task CallAsync(string operation, string path, CancellationToken cancellation)
        {
            using var response = await http.PostAsJsonAsync(operation, new { fs = root, remote = path }, cancellation);
            Assert.True(response.IsSuccessStatusCode, $"RC {operation} returned HTTP {(int)response.StatusCode}.");
        }
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"Missing test setting {name}.");
}
