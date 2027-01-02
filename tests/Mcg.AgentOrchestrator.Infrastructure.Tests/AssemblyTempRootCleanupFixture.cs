using System.Data;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.Infrastructure;

[assembly: Xunit.AssemblyFixture(typeof(AssemblyTempRootCleanupFixture))]

public sealed class AssemblyTempRootCleanupFixture : IAsyncDisposable
{
    private readonly StateDbOpenConnectionTracker connectionTracker = new();
    private readonly Func<TempRootDeleteOutcome?> releaseOwnedRoot;
    private readonly TextWriter? diagnostics;
    private readonly IDisposable? sharedReaders;
    private readonly LaunchLockAttribution? attribution;
    private readonly Action? flushCpuSampler;
    private readonly Func<string, IReadOnlyList<OpenConnection>> findOpenConnections;
    private readonly Func<string, AssemblyTempRootCleanupHolderReport> describeHolders;

    public AssemblyTempRootCleanupFixture()
        : this(() => AssemblyTempRedirect.ReleaseOwnedRoot(AssemblyTempRootCleanupOwner.AssemblyFixture), null,
            sharedReaders: ResolveSharedGitReaders(), attribution: InstallLaunchAttribution())
    {
        var cpuSampler = LaunchLockInProcessCpuSampler.StartLive();
        flushCpuSampler = () => cpuSampler?.StopAndFlush();
    }

    internal AssemblyTempRootCleanupFixture(
        Func<TempRootDeleteOutcome?> releaseOwnedRoot,
        TextWriter? diagnostics,
        Func<ProcessCommandLineSnapshot>? processSnapshot = null,
        Func<int, ProcessCurrentDirectoryReadResult>? currentDirectoryReader = null,
        IDisposable? sharedReaders = null,
        LaunchLockAttribution? attribution = null,
        Action? flushCpuSampler = null,
        Func<string, IReadOnlyList<OpenConnection>>? findOpenConnections = null,
        Func<string, AssemblyTempRootCleanupHolderReport>? describeHolders = null,
        Func<int, IEnumerable<string>?>? moduleReader = null)
    {
        this.releaseOwnedRoot = releaseOwnedRoot;
        this.diagnostics = diagnostics;
        this.sharedReaders = sharedReaders;
        this.attribution = attribution;
        this.flushCpuSampler = flushCpuSampler;
        this.findOpenConnections = findOpenConnections ?? connectionTracker.FindWithin;
        this.describeHolders = describeHolders ?? (root => AssemblyTempRootCleanupHolderDiagnostics.Describe(
            root, processSnapshot ?? ProcessCommandLines.Snapshot, currentDirectoryReader, moduleReader));
    }

    internal bool IsConnectionTrackerDisposed => connectionTracker.IsDisposed;

    private static LaunchLockAttribution InstallLaunchAttribution()
    {
        var attribution = LaunchLockTelemetry.Attribution;
        attribution.SetProvider(static () => Xunit.TestContext.Current.TestClass?.TestClassName ?? "(none)");
        attribution.SetMethodProvider(static () => Xunit.TestContext.Current.TestMethod?.MethodName);
        return attribution;
    }

    // This fixture is also linked into Execution.Tests, which has no Infrastructure reference.
    internal static IDisposable? ResolveSharedGitReaders()
    {
        try
        {
            return Type.GetType(
                    "Mcg.AgentOrchestrator.Infrastructure.GitRevisionReader, Mcg.AgentOrchestrator.Execution",
                    throwOnError: false)
                ?.GetProperty("Shared", BindingFlags.Static | BindingFlags.NonPublic)
                ?.GetValue(null) as IDisposable;
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync() =>
        AssemblyCleanupFailureDiagnostic.RunAsync(nameof(AssemblyTempRootCleanupFixture), DisposeCore, diagnostics);

    private ValueTask DisposeCore()
    {
        void RunStep(string step, Action action) =>
            AssemblyCleanupFailureDiagnostic.RunBestEffortStep(
                nameof(AssemblyTempRootCleanupFixture), step, action, diagnostics);

        try
        {
            RunStep("cpu-sampler-flush", () => flushCpuSampler?.Invoke());
            try
            {
                sharedReaders?.Dispose();
            }
            catch (Exception ex)
            {
                AssemblyCleanupFailureDiagnostic.TryWrite(diagnostics,
                    () => $"assembly-temp-cleanup-reader-dispose-failed exception={ex.GetType().Name}");
            }
            RunStep("teardown-telemetry", () =>
            {
                foreach (var line in LaunchLockTelemetry.FormatTeardownLines(
                             LaunchLockTelemetry.Process.Snapshot(), attribution, Environment.ProcessId))
                {
                    (diagnostics ?? Console.Error).WriteLine(line);
                }
            });

            TempRootDeleteOutcome? outcome = null;
            RunStep("temp-root-release", () => outcome = releaseOwnedRoot());
            if (outcome?.Status == TempRootDeleteStatus.Failed)
            {
                RunStep("open-connection-report", () =>
                {
                    var openConnections = findOpenConnections(outcome.Path);
                    AssemblyCleanupFailureDiagnostic.TryWrite(diagnostics, () =>
                        $"state-db-connection-tracking source=StateDbConnectionFactory " +
                        $"root={Quote(outcome.Path)} open_count={openConnections.Count}");
                    foreach (var connection in openConnections.Take(8))
                    {
                        AssemblyCleanupFailureDiagnostic.TryWrite(diagnostics, connection.FormatDiagnostic);
                    }
                    if (openConnections.Count > 8)
                    {
                        AssemblyCleanupFailureDiagnostic.TryWrite(diagnostics,
                            () => $"state-db-open-connection omitted_count={openConnections.Count - 8}");
                    }
                });

                AssemblyTempRootCleanupHolderReport? report = null;
                RunStep("holder-report", () =>
                {
                    report = describeHolders(outcome.Path);
                    foreach (var line in report.DiagnosticLines)
                    {
                        AssemblyCleanupFailureDiagnostic.TryWrite(diagnostics, () => line);
                    }
                });

                AssemblyCleanupFailureDiagnostic.TryWriteReleaseFailure(
                    diagnostics, nameof(AssemblyTempRootCleanupFixture), outcome,
                    () => DescribeFailure(outcome, report?.MessageText)!);
            }

            return ValueTask.CompletedTask;
        }
        finally
        {
            RunStep("connection-tracker-dispose", connectionTracker.Dispose);
        }
    }

    private static string Quote(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    internal sealed class StateDbOpenConnectionTracker : IDisposable
    {
        private readonly object gate = new();
        private readonly Dictionary<int, TrackedConnection> trackedConnections = [];
        private int nextConnectionId;
        private bool disposed;

        public StateDbOpenConnectionTracker()
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics += ObserveConnection;
        }

        internal bool IsDisposed
        {
            get
            {
                lock (gate)
                {
                    return disposed;
                }
            }
        }

        internal IReadOnlyList<OpenConnection> FindWithin(string root)
        {
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            lock (gate)
            {
                if (disposed)
                {
                    return [];
                }

                var deadConnectionIds = new List<int>();
                var openConnections = new List<OpenConnection>();
                foreach (var (id, tracked) in trackedConnections)
                {
                    if (!tracked.Connection.TryGetTarget(out var connection))
                    {
                        deadConnectionIds.Add(id);
                        continue;
                    }

                    if (connection.State == ConnectionState.Open &&
                        tracked.Diagnostic.DatabasePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        openConnections.Add(tracked.Diagnostic);
                    }
                }

                foreach (var id in deadConnectionIds)
                {
                    trackedConnections.Remove(id);
                }

                return openConnections
                    .OrderBy(candidate => candidate.Id)
                    .ToArray();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                trackedConnections.Clear();
            }

            StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= ObserveConnection;
        }

        private void ObserveConnection(SqliteConnection connection, string databasePath)
        {
            var creationSite = Environment.StackTrace
                .Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line =>
                    line.Contains("Mcg.AgentOrchestrator.Infrastructure.Tests", StringComparison.Ordinal) &&
                    !line.Contains(nameof(StateDbOpenConnectionTracker), StringComparison.Ordinal))
                ?? "unavailable";
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                var id = ++nextConnectionId;
                trackedConnections[id] = new TrackedConnection(
                    new WeakReference<SqliteConnection>(connection),
                    new OpenConnection(
                        id,
                        databasePath,
                        Environment.CurrentManagedThreadId,
                        creationSite));
            }
        }

        private sealed record TrackedConnection(
            WeakReference<SqliteConnection> Connection,
            OpenConnection Diagnostic);
    }

    internal sealed record OpenConnection(int Id, string DatabasePath, int ThreadId, string CreationSite)
    {
        internal string FormatDiagnostic() =>
            $"state-db-open-connection id={Id} thread={ThreadId} path={Quote(DatabasePath)} " +
            $"creation_site={Quote(Bound(CreationSite, 512))}";

        private static string Bound(string value, int maximumLength) =>
            value.Length <= maximumLength ? value : value[..maximumLength];
    }

    internal static string? DescribeFailure(TempRootDeleteOutcome? outcome, string? holderDiagnostics = null)
    {
        if (outcome?.Status != TempRootDeleteStatus.Failed)
        {
            return null;
        }

        return $"Assembly temp-root cleanup failed for '{outcome.Path}' " +
            $"({outcome.ExceptionType ?? "unknown"}, " +
            $"hresult={FormatHResult(outcome.ExceptionHResult)}, " +
            $"attempts={outcome.DeleteAttempts}, " +
            $"at '{outcome.FailurePath ?? "unknown"}'): " +
            $"{outcome.ExceptionMessage ?? "message unavailable"}" +
            (holderDiagnostics is null ? string.Empty : Environment.NewLine + holderDiagnostics);
    }

    private static string FormatHResult(int? hresult) =>
        hresult is null ? "unknown" : $"0x{unchecked((uint)hresult.Value):X8}";
}

internal enum AssemblyTempRootCleanupOwner
{
    AssemblyFixture,
    ProcessExitFallback
}
