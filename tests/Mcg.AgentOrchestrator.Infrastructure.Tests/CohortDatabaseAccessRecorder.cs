using System.Collections.Concurrent;
using System.Runtime.InteropServices;

// The SQLite extension is process-wide. It installs an authorizer only on the fixture's database.
internal sealed class CohortDatabaseAccessRecorder : IDisposable
{
    private const string IntentTable = "cohort_landing_intents";
    private static readonly AutoExtensionCallback Extension = Attach;
    private static readonly AuthorizerCallback Authorizer = Observe;
    private static CohortDatabaseAccessRecorder? _active;
    private readonly string _path;
    private readonly ConcurrentQueue<int> _intentActions = new();
    private int _tableReads;
    private Exception? _failure;

    internal CohortDatabaseAccessRecorder(string path)
    {
        _path = Path.GetFullPath(path);
        if (Interlocked.CompareExchange(ref _active, this, null) is not null)
            throw new InvalidOperationException("A cohort database access recorder is already active.");

        try
        {
            var result = Register(Extension);
            if (result != SQLitePCL.raw.SQLITE_OK)
                throw new InvalidOperationException($"SQLite returned {result} when registering the cohort recorder.");
        }
        catch
        {
            Volatile.Write(ref _active, null);
            throw;
        }
    }

    internal int TableReads => Volatile.Read(ref _tableReads);
    internal int[] IntentActions => _intentActions.ToArray();
    internal Exception? Failure => Volatile.Read(ref _failure);

    private static int Attach(nint database, nint error, nint api)
    {
        var recorder = Volatile.Read(ref _active);
        if (recorder is null)
            return SQLitePCL.raw.SQLITE_OK;

        try
        {
            if (recorder.Matches(database))
            {
                var result = SetAuthorizer(database, Authorizer, database);
                if (result != SQLitePCL.raw.SQLITE_OK)
                    throw new InvalidOperationException($"SQLite returned {result} when installing the cohort authorizer.");
            }
        }
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref recorder._failure, exception, null);
        }
        return SQLitePCL.raw.SQLITE_OK;
    }

    private static int Observe(nint database, int action, nint first, nint second, nint schema, nint source)
    {
        var recorder = Volatile.Read(ref _active);
        if (recorder is null)
            return SQLitePCL.raw.SQLITE_OK;

        try
        {
            if (recorder.Matches(database))
            {
                if (action == SQLitePCL.raw.SQLITE_READ)
                    Interlocked.Increment(ref recorder._tableReads);

                if ((action is SQLitePCL.raw.SQLITE_READ or SQLitePCL.raw.SQLITE_INSERT or
                    SQLitePCL.raw.SQLITE_UPDATE or SQLitePCL.raw.SQLITE_DELETE) &&
                    string.Equals(Marshal.PtrToStringUTF8(first), IntentTable, StringComparison.OrdinalIgnoreCase))
                    recorder._intentActions.Enqueue(action);
            }
        }
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref recorder._failure, exception, null);
        }
        return SQLitePCL.raw.SQLITE_OK;
    }

    private bool Matches(nint database)
    {
        var path = Marshal.PtrToStringUTF8(DatabaseFilename(database, "main"));
        return string.Equals(path, _path, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (!ReferenceEquals(Volatile.Read(ref _active), this))
            return;

        var cancelled = Cancel(Extension);
        Volatile.Write(ref _active, null);
        if (cancelled != 1)
            throw new InvalidOperationException("SQLite did not unregister the cohort recorder.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AutoExtensionCallback(nint database, nint error, nint api);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AuthorizerCallback(nint context, int action, nint first, nint second, nint schema, nint source);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_auto_extension", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Register(AutoExtensionCallback callback);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_cancel_auto_extension", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Cancel(AutoExtensionCallback callback);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_db_filename", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint DatabaseFilename(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string schema);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_set_authorizer", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetAuthorizer(nint database, AuthorizerCallback callback, nint context);
}
