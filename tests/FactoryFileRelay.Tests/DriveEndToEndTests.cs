using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace FactoryFileRelay.Tests;

public sealed class IsolatedDriveCleanupFactAttribute : FactAttribute
{
    public IsolatedDriveCleanupFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_TEST_ROOT")) ||
            (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FFR_DRIVE_ACCESS_TOKEN_FILE"))))
            Skip = "Requires an isolated Drive root and a cleanup credential.";
    }
}

[Collection("Isolated Drive")]
public sealed class DriveEndToEndTests(ITestOutputHelper output)
{
    [IsolatedDriveCleanupFact]
    public async Task ParallelUploadAndReceiveKeepMatchingNamesIsolatedAndCleanAcrossReruns()
    {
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        const string member = "nested/photo.bin";
        string[] tasks = ["product-a", "product-b"];
        var uploadYaml = Path.Combine(fixture.FullName, "scan.yaml");
        var receiveYaml = Path.Combine(fixture.FullName, "receive.yaml");
        var uploadState = fixture.CreateSubdirectory("upload-state").FullName;
        fixture.CreateSubdirectory("receive-state");
        var created = false;

        try
        {
            foreach (var task in tasks)
            {
                var nested = fixture.CreateSubdirectory($"out-{task}/nested");
                fixture.CreateSubdirectory($"in-{task}");
                await File.WriteAllTextAsync(Path.Combine(nested.FullName, "photo.bin"), task, token);
            }
            await File.WriteAllTextAsync(uploadYaml, "tasks:\n" + string.Join('\n', tasks.Select(task => $"""
                  - taskId: {task}
                    sourceRoot: out-{task}
                    driveFolder: "{scope}/{task}"
                    waitMinutes: 0
                """)), token);
            await File.WriteAllTextAsync(receiveYaml, $"""
                rcEndpoint: {endpoint.AbsoluteUri}
                stateDirectory: receive-state
                maxParallel: 2
                cleanupAfterReceive: true
                tasks:
                """ + "\n" + string.Join('\n', tasks.Select(task => $"""
                  - taskId: {task}
                    destinationRoot: in-{task}
                    driveFolder: "{scope}/{task}"
                """)), token);

            await CallAsync("operations/mkdir", container, token);
            created = true;
            foreach (var task in tasks)
                await CallAsync("operations/mkdir", $"{container}/{task}", token);
            var timing = Stopwatch.StartNew();
            await VerifyUploadRoundAsync(expected: 1);
            output.WriteLine($"Two-task upload round elapsed milliseconds: {timing.ElapsedMilliseconds}");
            timing.Restart();
            VerifyReceiveRound(expected: 1);
            output.WriteLine($"Two-task receive and cleanup round elapsed milliseconds: {timing.ElapsedMilliseconds}");
            await VerifyUploadRoundAsync(expected: 0);
            VerifyReceiveRound(expected: 0);
            foreach (var task in tasks)
            {
                var incoming = Path.Combine(fixture.FullName, $"in-{task}");
                Assert.Equal(Path.Combine(incoming, member.Replace('/', Path.DirectorySeparatorChar)),
                    Assert.Single(Directory.EnumerateFiles(incoming, "*", SearchOption.AllDirectories)));
                Assert.Equal(task, await File.ReadAllTextAsync(Path.Combine(incoming, member), token));
                Assert.Equal(task, await File.ReadAllTextAsync(Path.Combine(fixture.FullName, $"out-{task}", member), token));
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

        async Task VerifyUploadRoundAsync(int expected)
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
                endpoint.AbsoluteUri, uploadYaml, uploadState, "3600", "2", "--stop-on-eof" })
                start.ArgumentList.Add(argument);
            using var worker = Process.Start(start)!;
            try
            {
                foreach (var task in tasks)
                {
                    var line = await worker.StandardOutput.ReadLineAsync(token);
                    Assert.True(line is not null, $"Upload worker stopped before reporting: {await ExplainExitAsync(line)}");
                    output.WriteLine(line);
                    using var summary = JsonDocument.Parse(line);
                    Assert.Equal(task, summary.RootElement.GetProperty("taskId").GetString());
                    Assert.Equal(expected, summary.RootElement.GetProperty("publishedFiles").GetInt32());
                }
                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                Assert.Equal(0, worker.ExitCode);
                Assert.Empty(await worker.StandardError.ReadToEndAsync(token));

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
                Assert.Equal(expected, summary.RootElement.GetProperty("cleanedFiles").GetInt32());
                Assert.Equal(expected, summary.RootElement.GetProperty("finalizedBatches").GetInt32());
            }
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
