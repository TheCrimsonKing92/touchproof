using Microsoft.Data.Sqlite;
using Mcg.AgentOrchestrator.Infrastructure;

[assembly: Xunit.AssemblyFixture(typeof(OrchestratorAttemptRootLeakGuardFixture))]

public sealed class OrchestratorAttemptRootLeakGuardFixture : IAsyncDisposable
{
    internal static readonly string[] AttemptRootNames =
        ["acceptance-gate-attempts", "pre-review-evidence-attempts"];

    private readonly string? repositoryRoot;
    private readonly Dictionary<string, HashSet<string>> baseline = new(StringComparer.Ordinal);
    private readonly TextWriter? diagnostics;
    private readonly Func<string, bool> wasCreatedByCurrentProcess =
        AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess;

    public OrchestratorAttemptRootLeakGuardFixture()
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_REPOSITORY_ROOT");
            repositoryRoot = GoalAcceptanceVerifier.ResolveOwnerResultsRepositoryRoot(
                string.IsNullOrWhiteSpace(configured)
                    ? InfrastructureTestSupport.FindRepositoryRoot()
                    : configured);
            if (!File.Exists(StateDbPath(repositoryRoot)))
            {
                Console.Error.WriteLine("attempt-root-leak-guard skipped reason=state.db absent");
                repositoryRoot = null;
                return;
            }

            foreach (var rootName in AttemptRootNames)
            {
                baseline[rootName] = Snapshot(AttemptRoot(repositoryRoot, rootName));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"attempt-root-leak-guard skipped reason={exception.GetType().Name}");
            repositoryRoot = null;
        }
    }

    internal OrchestratorAttemptRootLeakGuardFixture(
        string repositoryRoot, TextWriter? diagnostics, Func<string, bool> wasCreatedByCurrentProcess)
    {
        this.diagnostics = diagnostics;
        this.wasCreatedByCurrentProcess = wasCreatedByCurrentProcess;
        if (!File.Exists(StateDbPath(repositoryRoot)))
        {
            (diagnostics ?? Console.Error).WriteLine("attempt-root-leak-guard skipped reason=state.db absent");
            return;
        }

        this.repositoryRoot = repositoryRoot;
        foreach (var rootName in AttemptRootNames)
        {
            baseline[rootName] = Snapshot(AttemptRoot(repositoryRoot, rootName));
        }
    }

    public ValueTask DisposeAsync() =>
        AssemblyCleanupFailureDiagnostic.RunAsync(nameof(OrchestratorAttemptRootLeakGuardFixture), DisposeCore, diagnostics);

    private ValueTask DisposeCore()
    {
        if (repositoryRoot is null)
        {
            return ValueTask.CompletedTask;
        }

        if (!TryReadGoalIds(StateDbPath(repositoryRoot), out var goalIds))
        {
            (diagnostics ?? Console.Error).WriteLine("attempt-root-leak-guard skipped reason=state.db unreadable");
            return ValueTask.CompletedTask;
        }

        void RunStep(string step, Action action) =>
            AssemblyCleanupFailureDiagnostic.RunBestEffortStep(
                nameof(OrchestratorAttemptRootLeakGuardFixture), step, action, diagnostics);

        var leaks = new List<string>();
        foreach (var rootName in AttemptRootNames)
        {
            var root = AttemptRoot(repositoryRoot, rootName);
            HashSet<string>? current = null;
            RunStep($"snapshot:{rootName}", () => current = SnapshotEntries(root));
            if (current is null)
            {
                continue;
            }

            (IReadOnlyList<string> Leaks, IReadOnlyList<string> Ignored)? classified = null;
            RunStep($"leak-detection:{rootName}", () =>
                classified = Classify(root, baseline[rootName], current, goalIds, wasCreatedByCurrentProcess));
            if (classified is not { } entries)
            {
                continue;
            }

            RunStep($"ignored-entry-report:{rootName}", () =>
                WriteIgnoredEntries(diagnostics ?? Console.Error, rootName, entries.Ignored));

            foreach (var name in entries.Leaks)
            {
                var entryName = $"{rootName}/{name}";
                var description = entryName;
                RunStep($"leak-description:{entryName}", () =>
                {
                    var entry = Path.Combine(root, name);
                    var created = Directory.GetCreationTimeUtc(entry);
                    var children = Directory.Exists(entry)
                        ? Directory.EnumerateFileSystemEntries(entry).Take(5).Select(Path.GetFileName)
                        : [];
                    description = $"{entryName} created={created:O} children={string.Join(',', children)}";
                });
                leaks.Add(description);
            }
        }

        if (leaks.Count > 0)
        {
            throw new InvalidOperationException(
                "Test assembly created non-goal entries in live attempt roots: " + string.Join("; ", leaks));
        }

        return ValueTask.CompletedTask;
    }

    internal static HashSet<string> Snapshot(string root)
    {
        try
        {
            return SnapshotEntries(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"attempt-root-leak-guard skipped root={root} reason={exception.GetType().Name}");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static HashSet<string> SnapshotEntries(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName)
                .Where(name => name is not null).Select(name => name!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    internal static (IReadOnlyList<string> Leaks, IReadOnlyList<string> Ignored) Classify(
        string root,
        IReadOnlySet<string> baseline,
        IReadOnlySet<string> current,
        IReadOnlySet<string> goalIds,
        Func<string, bool> wasCreated)
    {
        var leaks = new List<string>();
        var ignored = new List<string>();
        foreach (var name in current.Where(name => !baseline.Contains(name) &&
                                                   !name.Equals("operator", StringComparison.OrdinalIgnoreCase) &&
                                                   !goalIds.Contains(name))
                                   .OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            var entries = wasCreated(Path.Combine(root, name)) ? leaks : ignored;
            entries.Add(name);
        }

        return (leaks, ignored);
    }

    internal static IReadOnlyList<string> FindLeaks(
        string root,
        IReadOnlySet<string> baseline,
        IReadOnlySet<string> current,
        IReadOnlySet<string> goalIds) =>
        Classify(root, baseline, current, goalIds,
            AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess).Leaks;

    internal static IReadOnlyList<string> FindIgnoredEntries(
        string root,
        IReadOnlySet<string> baseline,
        IReadOnlySet<string> current,
        IReadOnlySet<string> goalIds) =>
        Classify(root, baseline, current, goalIds,
            AcceptanceOwnerResultsRoot.WasOwnerResultsDirectoryCreatedByCurrentProcess).Ignored;

    internal static void WriteIgnoredEntries(
        TextWriter output,
        string rootName,
        string root,
        IReadOnlySet<string> baseline,
        IReadOnlySet<string> current,
        IReadOnlySet<string> goalIds) =>
        WriteIgnoredEntries(output, rootName, FindIgnoredEntries(root, baseline, current, goalIds));

    private static void WriteIgnoredEntries(TextWriter output, string rootName, IReadOnlyList<string> ignored)
    {
        foreach (var name in ignored)
        {
            output.WriteLine($"attempt-root-leak-guard ignored root={rootName} entry={name} reason=creator-not-current-process");
        }
    }

    internal static bool TryReadGoalIds(string stateDbPath, out HashSet<string> goalIds)
    {
        goalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(stateDbPath))
        {
            return false;
        }

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = stateDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT id FROM goals";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                goalIds.Add(reader.GetString(0));
            }

            return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            goalIds.Clear();
            return false;
        }
    }

    private static string AttemptRoot(string repositoryRoot, string name) =>
        Path.Combine(repositoryRoot, ".orchestrator", name);

    private static string StateDbPath(string repositoryRoot) =>
        Path.Combine(repositoryRoot, ".orchestrator", "state.db");
}
