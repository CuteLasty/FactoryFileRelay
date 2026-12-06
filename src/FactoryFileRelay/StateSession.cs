using Microsoft.Data.Sqlite;

namespace FactoryFileRelay;

// Keep the session on its owning thread. The OS releases an abandoned mutex on process exit.
internal sealed class StateSession : IDisposable
{
    private const string MutexName = @"Global\FactoryFileRelay.Worker";
    private static int activeSession;
    private readonly Mutex mutex;
    private readonly SqliteConnection connection;

    private StateSession(Mutex mutex, SqliteConnection connection)
    {
        this.mutex = mutex;
        this.connection = connection;
        Store = new WorkStore(connection);
    }

    public WorkStore Store { get; }

    // Each concurrent task owns its connection. The parent session holds the process mutex.
    public SqliteConnection OpenWorkerConnection()
    {
        var worker = new SqliteConnection(connection.ConnectionString);
        try
        {
            worker.Open();
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    public static StateSession? TryOpen(string directory, bool createIfMissing = true, bool readOnly = false)
    {
        if (Interlocked.CompareExchange(ref activeSession, 1, 0) != 0)
            return null;

        Mutex? mutex = null;
        var acquired = false;
        var opened = false;
        SqliteConnection? connection = null;
        try
        {
            mutex = new Mutex(false, OperatingSystem.IsWindows() ? MutexName : "FactoryFileRelay.Worker");
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
                return null;

            var file = Path.Combine(Path.GetFullPath(directory), "relay.sqlite");
            var initialize = !File.Exists(file);
            if (initialize && (!createIfMissing || readOnly))
                throw new FileNotFoundException("Existing relay state is required.");
            connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file,
                Mode = readOnly ? SqliteOpenMode.ReadOnly :
                    initialize ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
            connection.Open();
            WorkStore.Initialize(connection, initialize);
            opened = true;
            return new StateSession(mutex, connection);
        }
        finally
        {
            if (!opened)
            {
                try
                {
                    connection?.Dispose();
                }
                finally
                {
                    CloseMutex(mutex, acquired);
                }
            }
        }
    }

    public void Dispose()
    {
        try
        {
            connection.Dispose();
        }
        finally
        {
            CloseMutex(mutex, acquired: true);
        }
    }

    private static void CloseMutex(Mutex? mutex, bool acquired)
    {
        try
        {
            if (acquired)
                mutex!.ReleaseMutex();
        }
        finally
        {
            mutex?.Dispose();
            Volatile.Write(ref activeSession, 0);
        }
    }
}
