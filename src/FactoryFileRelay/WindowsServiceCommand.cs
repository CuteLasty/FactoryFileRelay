using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace FactoryFileRelay;

internal static class WindowsServiceCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error, TimeProvider clock)
    {
        if (!TryGetWorker(args, out var name, out var worker))
        {
            error.WriteLine("Usage: FactoryFileRelay windows-service <service-name> <download-watch|upload-watch|upload-watch-all> <worker arguments with absolute paths>");
            return 2;
        }
        if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService())
        {
            error.WriteLine("The windows-service entry point requires Windows Service Control Manager.");
            return 2;
        }

        try
        {
            return RunHostAsync(token => RunWorker(worker, output, error, clock, token), error, name)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
            or UnauthorizedAccessException or IOException)
        {
            error.WriteLine($"Windows Service host stopped ({ex.GetType().Name}).");
            return 2;
        }
    }

    internal static bool TryGetWorker(string[] args, out string name, out string[] worker)
    {
        name = "";
        worker = [];
        if (args is not ["windows-service", var serviceName, .. var command] ||
            !TaskIdentity.IsValid(serviceName) || serviceName.Length > 80)
            return false;
        var valid = command switch
        {
            ["download-watch", var config] => Path.IsPathFullyQualified(config),
            ["upload-watch" or "upload-watch-all", _, var yaml, var state, _, _] =>
                Path.IsPathFullyQualified(yaml) && Path.IsPathFullyQualified(state),
            _ => false,
        };
        if (!valid)
            return false;
        name = serviceName;
        worker = command;
        return true;
    }

    internal static int RunWorker(string[] args, TextWriter output, TextWriter error, TimeProvider clock,
        CancellationToken stop) => args[0] switch
    {
        "download-watch" => DownloadOnceCommand.RunConfiguration(args[1], output, error, clock, stop),
        "upload-watch" => UploadStageCommand.Watch(args, output, error, clock, stop),
        "upload-watch-all" => UploadStageCommand.WatchAll(args, output, error, clock, stop),
        _ => throw new ArgumentException("Unsupported Service worker."),
    };

    internal static async Task<int> RunHostAsync(Func<CancellationToken, int> run, TextWriter error,
        string? serviceName = null, CancellationToken token = default)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (serviceName is not null)
            builder.Services.AddWindowsService(options => options.ServiceName = serviceName);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromMinutes(2));
        builder.Services.AddSingleton(services => new RelayServiceWorker(run, error,
            services.GetRequiredService<IHostApplicationLifetime>(), services.GetRequiredService<IHostLifetime>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<RelayServiceWorker>());

        var host = builder.Build();
        var worker = host.Services.GetRequiredService<RelayServiceWorker>();
        await host.RunAsync(token);
        return worker.ExitCode;
    }

    private sealed class RelayServiceWorker(Func<CancellationToken, int> run, TextWriter error,
        IHostApplicationLifetime lifetime, IHostLifetime hostLifetime) : BackgroundService
    {
        public int ExitCode { get; private set; }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.Factory.StartNew(() =>
            {
                try
                {
                    ExitCode = run(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    ExitCode = 0;
                }
                catch (Exception ex)
                {
                    error.WriteLine($"Service worker stopped ({ex.GetType().Name}).");
                    ExitCode = 2;
                }
                finally
                {
                    if (OperatingSystem.IsWindows() && hostLifetime is WindowsServiceLifetime service)
                        service.ExitCode = ExitCode;
                    lifetime.StopApplication();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
