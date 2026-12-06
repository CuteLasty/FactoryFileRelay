namespace FactoryFileRelay;

internal static class ForegroundWorker
{
    public static int Run(bool stopOnEof, TextWriter error, Func<CancellationToken, int> run)
    {
        if (stopOnEof && !Console.IsInputRedirected)
        {
            error.WriteLine("--stop-on-eof requires redirected standard input.");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            if (stopOnEof)
                _ = Task.Run(() => StopOnInputClose(stop));
            return run(stop.Token);
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static void StopOnInputClose(CancellationTokenSource stop)
    {
        using var input = Console.OpenStandardInput();
        var buffer = new byte[256];
        try
        {
            while (input.Read(buffer) != 0) { }
        }
        catch (IOException)
        {
            // A broken control pipe also ends the supervised worker.
        }

        try
        {
            stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The worker already exited through another stop path.
        }
    }
}
