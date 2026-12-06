using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace FactoryFileRelay.Tests;

[Collection("Isolated Drive")]
public sealed class ReceiveWatchProcessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadWatchRunsSuccessiveRoundsAndReleasesLockOnEof(bool allTasks)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("ffr-upload-watch-");
        try
        {
            var state = root.CreateSubdirectory("state");
            root.CreateSubdirectory("source");
            var configuration = Path.Combine(root.FullName, "scan.yaml");
            await File.WriteAllTextAsync(configuration, """
                rollingLog:
                  maxBytes: 1024
                  retainedFiles: 2
                tasks:
                  - taskId: upload
                    sourceRoot: source
                    driveFolder: fixture:relay
                """, token);

            using var worker = allTasks
                ? Start("upload-watch-all", "http://127.0.0.1:1/", configuration, state.FullName, "1", "2", "--stop-on-eof")
                : Start("upload-watch", "http://127.0.0.1:1/", configuration, state.FullName, "upload", "1", "--stop-on-eof");
            try
            {
                for (var round = 0; round < 2; round++)
                {
                    using var summary = JsonDocument.Parse(await ReadSummary(worker, token));
                    Assert.Equal("upload", summary.RootElement.GetProperty("taskId").GetString());
                    Assert.Equal("NoCandidates", summary.RootElement.GetProperty("planning").GetString());
                }

                using var contender = Start("upload-once", "http://127.0.0.1:1/", configuration, state.FullName, "upload");
                await contender.WaitForExitAsync(token);
                Assert.Equal(3, contender.ExitCode);

                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                Assert.Equal(0, worker.ExitCode);
                Assert.Empty(await worker.StandardError.ReadToEndAsync(token));
                var uploadLog = Path.Combine(state.FullName, "upload.log.jsonl");
                Assert.True(File.ReadLines(uploadLog).Count() >= 2);
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill();
                    await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            using var successor = Start("upload-once", "http://127.0.0.1:1/", configuration, state.FullName, "upload");
            await successor.WaitForExitAsync(token);
            Assert.Equal(0, successor.ExitCode);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task WatchRecoversLoopbackConnectionAndReleasesLockOnEof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var root = Directory.CreateTempSubdirectory("ffr-watch-");
        try
        {
            var state = root.CreateSubdirectory("state");
            root.CreateSubdirectory("incoming");
            var configuration = Path.Combine(root.FullName, "receive.yaml");
            await File.WriteAllTextAsync(configuration, $"""
                rcEndpoint: http://127.0.0.1:{port}/
                stateDirectory: state
                pollSeconds: 1
                tasks:
                  - taskId: receive
                    destinationRoot: incoming
                    driveFolder: fixture:relay
                """, token);

            using var worker = Start("download-watch", configuration, "--stop-on-eof");
            try
            {
                using (var outage = JsonDocument.Parse(await ReadSummary(worker, token)))
                    Assert.Equal("Unavailable", outage.RootElement.GetProperty("discoveryRemoteFailure").GetString());

                using (var contender = Start("state-check", state.FullName))
                {
                    await contender.WaitForExitAsync(token);
                    Assert.Equal(3, contender.ExitCode);
                }

                using var recovered = new TcpListener(IPAddress.Loopback, port);
                recovered.Start();
                await ReplyToListing(recovered, token);
                while (true)
                {
                    using var summary = JsonDocument.Parse(await ReadSummary(worker, token));
                    if (summary.RootElement.GetProperty("discoveryFailure").ValueKind == JsonValueKind.Null)
                    {
                        Assert.Equal("receive", summary.RootElement.GetProperty("taskId").GetString());
                        Assert.Equal(0, summary.RootElement.GetProperty("incomplete").GetInt32());
                        break;
                    }
                }

                worker.StandardInput.Close();
                await worker.WaitForExitAsync(token);
                Assert.Equal(0, worker.ExitCode);
                Assert.Empty(await worker.StandardError.ReadToEndAsync(token));
            }
            finally
            {
                if (!worker.HasExited)
                {
                    worker.Kill();
                    await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }

            using var successor = Start("state-check", state.FullName);
            await successor.WaitForExitAsync(token);
            Assert.Equal(0, successor.ExitCode);
            Assert.Contains("State ready.", await successor.StandardOutput.ReadToEndAsync(token));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<string> ReadSummary(Process worker, CancellationToken token) =>
        await worker.StandardOutput.ReadLineAsync(token)
            ?? throw new InvalidOperationException("Watch exited before reporting its cycle.");

    private static async Task ReplyToListing(TcpListener listener, CancellationToken token)
    {
        using var client = await listener.AcceptTcpClientAsync(token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.StartsWith("POST /operations/list ", await reader.ReadLineAsync(token));
        var contentLength = 0;
        string? header;
        while ((header = await reader.ReadLineAsync(token)) is { Length: > 0 })
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                contentLength = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
            else if (header.StartsWith("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
                contentLength = -1;
        }
        if (contentLength == -1)
        {
            while (int.Parse((await reader.ReadLineAsync(token))!, System.Globalization.NumberStyles.HexNumber) is var size && size > 0)
            {
                Assert.Equal(size, await reader.ReadBlockAsync(new char[size], token));
                await reader.ReadLineAsync(token);
            }
            await reader.ReadLineAsync(token);
        }
        else
            Assert.Equal(contentLength, await reader.ReadBlockAsync(new char[contentLength], token));
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"list\":[]}"u8.ToArray(), token);
    }

    private static Process Start(params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.Environment["FFR_RC_USER"] = "fixture";
        info.Environment["FFR_RC_PASSWORD"] = Guid.NewGuid().ToString("N");
        info.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }
}
