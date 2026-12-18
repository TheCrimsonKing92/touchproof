using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record GoalBuildRootIndexRow(
    string RootPath,
    string? GoalId,
    string? RepositoryRoot,
    int? ProcessId,
    DateTimeOffset? StartedAt,
    string Revision,
    TerminalBuildRootRetainedBytes.Measurement? LastKnownSize)
{
    internal bool HasOwner => GoalId is not null && RepositoryRoot is not null &&
        ProcessId is > 0 && StartedAt is not null;

    internal bool Matches(GoalBuildRootLease lease) =>
        HasOwner && StringComparer.OrdinalIgnoreCase.Equals(GoalId, lease.GoalId) &&
        GoalBuildRootIndex.SamePath(RepositoryRoot, lease.RepositoryRoot) &&
        ProcessId == lease.ProcessId && StartedAt == lease.StartedAt;
}

internal readonly record struct GoalBuildRootIndexFingerprint(string Revision, long SchemaVersion);

internal sealed record GoalBuildRootIndexSnapshot(
    GoalBuildRootIndexFingerprint? Fingerprint,
    string GoalsFolder,
    IReadOnlyList<GoalBuildRootIndexRow> Rows);

internal sealed class GoalBuildRootIndex(string stateDbPath, Action? onReadRows = null)
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Lazy<bool> _initialized = new(() =>
    {
        using var connection = StateDbConnectionFactory.Open(stateDbPath, StateDbConnectionProfile.ReadWrite);
        EnsureSchema(connection);
        return true;
    }, LazyThreadSafetyMode.PublicationOnly);

    private static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        var collation = OperatingSystem.IsWindows() ? "NOCASE" : "BINARY";
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS goal_build_roots (
                root_path TEXT PRIMARY KEY COLLATE {collation},
                goals_folder TEXT NOT NULL COLLATE {collation},
                goal_id TEXT,
                repository_root TEXT,
                owner_pid INTEGER,
                owner_started_ticks INTEGER,
                revision TEXT NOT NULL,
                last_known_bytes INTEGER,
                last_known_files INTEGER
            );
            CREATE INDEX IF NOT EXISTS goal_build_roots_folder ON goal_build_roots (goals_folder);
            CREATE TABLE IF NOT EXISTS goal_build_roots_revision (
                singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
                revision TEXT NOT NULL
            );
            INSERT OR IGNORE INTO goal_build_roots_revision VALUES (1, lower(hex(randomblob(16))));
            CREATE TRIGGER IF NOT EXISTS goal_build_roots_revision_insert AFTER INSERT ON goal_build_roots
            BEGIN
                UPDATE goal_build_roots_revision SET revision = lower(hex(randomblob(16))) WHERE singleton = 1;
            END;
            CREATE TRIGGER IF NOT EXISTS goal_build_roots_revision_update AFTER UPDATE ON goal_build_roots
            BEGIN
                UPDATE goal_build_roots_revision SET revision = lower(hex(randomblob(16))) WHERE singleton = 1;
            END;
            CREATE TRIGGER IF NOT EXISTS goal_build_roots_revision_delete AFTER DELETE ON goal_build_roots
            BEGIN
                UPDATE goal_build_roots_revision SET revision = lower(hex(randomblob(16))) WHERE singleton = 1;
            END;
            """;
        command.ExecuteNonQuery();
    }

    internal static string GoalsFolder(DotnetBuildStorageRoot storage) => Path.Combine(storage.RootPath, "goals");

    internal static bool IsGoalRoot(DotnetBuildStorageRoot storage, string path) =>
        PathComparer.Equals(Path.GetDirectoryName(path), GoalsFolder(storage));

    internal static GoalBuildRootIndex? ForCreation(string? repositoryRoot = null, string? explicitStatePath = null)
    {
        static string StatePath(string repository) => Path.Combine(Path.GetFullPath(repository), ".orchestrator", "state.db");
        static GoalBuildRootIndex? OpenIfReady(string path) =>
            File.Exists(path) && (StateDbWriteSession.IsActiveFor(path) || StateDbMigrations.IsUpToDate(path))
                ? new(path) : null;

        if (explicitStatePath is not null)
            return OpenIfReady(explicitStatePath);
        if (!string.IsNullOrWhiteSpace(repositoryRoot) && OpenIfReady(StatePath(repositoryRoot)) is { } repositoryIndex)
            return repositoryIndex;

        // Callers building inside a checkout can name it as the lease repository while the
        // orchestrator's store lives in the configured repository.
        var configuredRepository = Environment.GetEnvironmentVariable("MCG_ORCHESTRATOR_REPOSITORY_ROOT");
        return OpenIfReady(StatePath(string.IsNullOrWhiteSpace(configuredRepository)
            ? Environment.CurrentDirectory : configuredRepository));
    }

    internal static void RecordOwner(GoalBuildRootIndex? index, string root, GoalId goalId, string repositoryRoot,
        DateTimeOffset startedAt, Action assignOwner) =>
        RecordCreation(index, root, goalId, repositoryRoot, startedAt, assignOwner, replaceOwner: true);

    internal static void EnsureRecorded(GoalBuildRootIndex? index, string root, GoalId goalId, string repositoryRoot,
        Action create) =>
        RecordCreation(index, root, goalId, repositoryRoot,
            index is null ? default : TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt, create, replaceOwner: false);

    private static void RecordCreation(GoalBuildRootIndex? index, string root, GoalId goalId, string repositoryRoot,
        DateTimeOffset startedAt, Action create, bool replaceOwner)
    {
        if (index is null)
        {
            create();
            return;
        }

        var row = new GoalBuildRootIndexRow(Normalize(root), goalId.Value, Normalize(repositoryRoot),
            Environment.ProcessId, startedAt, NewRevision(), null);
        index.Write(connection =>
        {
            var prior = ReadOne(connection, row.RootPath);
            var existed = Directory.Exists(row.RootPath);
            create();
            if (!replaceOwner && existed && prior?.HasOwner == true)
                return;
            var owner = row;
            if (!replaceOwner)
            {
                var lease = SystemGoalBuildRootFileSystem.Instance.ReadLease(row.RootPath);
                if (lease is not null)
                    owner = DiscoveredRow(row.RootPath, lease);
                if (existed && prior is not null && (lease is null || !owner.HasOwner))
                    return;
            }
            if (existed && prior is not null && prior.GoalId == owner.GoalId &&
                SamePath(prior.RepositoryRoot, owner.RepositoryRoot) &&
                prior.ProcessId == owner.ProcessId && prior.StartedAt == owner.StartedAt)
                return;
            Upsert(connection, owner);
        });
    }

    internal IReadOnlyList<GoalBuildRootIndexRow> ReadAll(DotnetBuildStorageRoot storage)
    {
        _ = _initialized.Value;
        using var connection = StateDbConnectionFactory.Open(stateDbPath, StateDbConnectionProfile.QueryOnlyRead);
        return ReadRows(connection, GoalsFolder(storage));
    }

    internal GoalBuildRootIndexFingerprint? ReadFingerprint()
    {
        _ = _initialized.Value;
        using var connection = StateDbConnectionFactory.Open(stateDbPath, StateDbConnectionProfile.QueryOnlyRead);
        return ReadFingerprint(connection);
    }

    internal GoalBuildRootIndexSnapshot ReadSnapshot(DotnetBuildStorageRoot storage)
    {
        _ = _initialized.Value;
        using var connection = StateDbConnectionFactory.Open(stateDbPath, StateDbConnectionProfile.QueryOnlyRead);
        using var transaction = connection.BeginTransaction(deferred: true);
        var fingerprint = ReadFingerprint(connection, transaction);
        var goalsFolder = GoalsFolder(storage);
        var rows = ReadRows(connection, goalsFolder, transaction);
        transaction.Commit();
        return new(fingerprint, goalsFolder, rows);
    }

    private static GoalBuildRootIndexFingerprint? ReadFingerprint(
        SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, """
            SELECT revision, schema_version FROM goal_build_roots_revision, pragma_schema_version WHERE singleton = 1
            """);
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), reader.GetInt64(1)) : null;
    }

    private IReadOnlyList<GoalBuildRootIndexRow> ReadRows(
        SqliteConnection connection, string goalsFolder, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, $"SELECT {Columns} FROM goal_build_roots WHERE goals_folder=$folder",
            ("$folder", goalsFolder));
        command.Transaction = transaction;
        onReadRows?.Invoke();
        using var reader = command.ExecuteReader();
        var rows = new List<GoalBuildRootIndexRow>();
        while (reader.Read())
            rows.Add(ReadRow(reader));
        return rows;
    }

    internal (IReadOnlySet<string> Added, IReadOnlyList<GoalBuildRootIndexRow> Defects, GoalBuildRootIndexSnapshot Snapshot) Reconcile(
        DotnetBuildStorageRoot storage, IGoalBuildRootFileSystem files)
    {
        var goalsFolder = GoalsFolder(storage);
        var added = new HashSet<string>(PathComparer);
        var defects = new List<GoalBuildRootIndexRow>();
        IReadOnlyList<GoalBuildRootIndexRow> rows = [];
        GoalBuildRootIndexFingerprint? fingerprint = null;
        Write(connection =>
        {
            // Apply startup changes to both the index and its rows before reading the token in the same transaction.
            var known = ReadRows(connection, goalsFolder).ToDictionary(row => row.RootPath, PathComparer);
            var present = files.ListGoalRoots(goalsFolder).Select(Normalize)
                .Where(path => IsGoalRoot(storage, path)).ToHashSet(PathComparer);
            foreach (var root in present)
            {
                var current = known.GetValueOrDefault(root) ?? ReadOne(connection, root);
                if (current?.HasOwner == true)
                    continue;
                var row = DiscoveredRow(root, files.ReadLease(root));
                if (current is null)
                {
                    Upsert(connection, row);
                    known.Add(root, row);
                    added.Add(row.RootPath);
                    defects.Add(row);
                }
                else if (row.HasOwner)
                {
                    row = row with { RootPath = current.RootPath };
                    Upsert(connection, row);
                    if (known.ContainsKey(current.RootPath))
                        known[current.RootPath] = row;
                    added.Add(row.RootPath);
                }
            }
            foreach (var row in known.Values.Where(row => !present.Contains(row.RootPath)).ToArray())
            {
                Remove(connection, row);
                known.Remove(row.RootPath);
            }
            fingerprint = ReadFingerprint(connection);
            rows = known.Values.ToArray();
        });
        return (added, defects, new(fingerprint, goalsFolder, rows));
    }

    internal void RecordSize(GoalBuildRootIndexRow row, TerminalBuildRootRetainedBytes.Measurement size)
    {
        if (size.Complete && size.Bytes is { } bytes)
            Write(connection =>
            {
                using var command = Command(connection, """
                    UPDATE goal_build_roots SET last_known_bytes=$bytes, last_known_files=$files
                    WHERE root_path=$root AND revision=$revision
                    """, ("$bytes", bytes), ("$files", size.Files), ("$root", row.RootPath), ("$revision", row.Revision));
                command.ExecuteNonQuery();
            });
    }

    internal bool WithCurrent(GoalBuildRootIndexRow row, Func<bool> action)
    {
        var applied = false;
        Write(connection =>
        {
            if (ReadOne(connection, row.RootPath)?.Revision == row.Revision)
                applied = action();
        });
        return applied;
    }

    internal void Remove(GoalBuildRootIndexRow row) => Write(connection => Remove(connection, row));

    private static void Remove(SqliteConnection connection, GoalBuildRootIndexRow row)
    {
        using var command = Command(connection, "DELETE FROM goal_build_roots WHERE root_path=$root AND revision=$revision",
            ("$root", row.RootPath), ("$revision", row.Revision));
        command.ExecuteNonQuery();
    }

    private void Write(Action<SqliteConnection> action)
    {
        void Execute(SqliteConnection connection, string sql)
        {
            using var command = Command(connection, sql);
            command.ExecuteNonQuery();
        }

        // A goal-creation callback can already own the state writer.
        if (StateDbWriteSession.TryExecute(stateDbPath, connection =>
        {
            EnsureSchema(connection);
            action(connection);
        }))
            return;
        _ = _initialized.Value;
        using var connection = StateDbConnectionFactory.Open(stateDbPath, StateDbConnectionProfile.ReadWrite);
        Execute(connection, "BEGIN IMMEDIATE");
        action(connection);
        // Disposal rolls back the transaction if the operation fails.
        Execute(connection, "COMMIT");
    }

    private const string Columns =
        "root_path, goal_id, repository_root, owner_pid, owner_started_ticks, revision, last_known_bytes, last_known_files";

    private static GoalBuildRootIndexRow? ReadOne(SqliteConnection connection, string root)
    {
        using var command = Command(connection, $"SELECT {Columns} FROM goal_build_roots WHERE root_path=$root", ("$root", root));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    private static GoalBuildRootIndexRow ReadRow(SqliteDataReader reader) => new(
        reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3),
        reader.IsDBNull(4) ? null : new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero), reader.GetString(5),
        reader.IsDBNull(6) ? null : new(reader.GetInt64(6), true, reader.IsDBNull(7) ? null : reader.GetInt64(7)));

    private static void Upsert(SqliteConnection connection, GoalBuildRootIndexRow row)
    {
        using var command = Command(connection, """
            INSERT INTO goal_build_roots(root_path, goals_folder, goal_id, repository_root, owner_pid, owner_started_ticks, revision)
            VALUES($root, $folder, $goal, $repository, $pid, $started, $revision)
            ON CONFLICT(root_path) DO UPDATE SET goal_id=excluded.goal_id, repository_root=excluded.repository_root,
                owner_pid=excluded.owner_pid, owner_started_ticks=excluded.owner_started_ticks, revision=excluded.revision,
                last_known_bytes=NULL, last_known_files=NULL
            """, ("$root", row.RootPath), ("$folder", Path.GetDirectoryName(row.RootPath)),
            ("$goal", row.GoalId), ("$repository", row.RepositoryRoot), ("$pid", row.ProcessId),
            ("$started", row.StartedAt?.UtcTicks), ("$revision", row.Revision));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static GoalBuildRootIndexRow DiscoveredRow(string root, GoalBuildRootLease? lease) =>
        new(root, lease?.GoalId, lease?.RepositoryRoot, lease?.ProcessId, lease?.StartedAt, NewRevision(), null);

    private static string NewRevision() => Guid.NewGuid().ToString("N");

    internal static bool SamePath(string? left, string? right) =>
        left is not null && right is not null && PathComparer.Equals(left, right);

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

internal sealed record GoalBuildRootLease(
    string GoalId, string? RepositoryRoot, int ProcessId, DateTimeOffset? StartedAt, DateTimeOffset? LastUsed, string Content);

internal interface IGoalBuildRootFileSystem
{
    IReadOnlyList<string> ListGoalRoots(string goalsFolder);
    GoalBuildRootLease? ReadLease(string root);
    TerminalBuildRootRetainedBytes.Measurement Measure(string root);
}

internal sealed class SystemGoalBuildRootFileSystem : IGoalBuildRootFileSystem
{
    internal static readonly SystemGoalBuildRootFileSystem Instance = new();

    public IReadOnlyList<string> ListGoalRoots(string goalsFolder)
    {
        try
        {
            if ((File.GetAttributes(goalsFolder) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(Path.GetDirectoryName(goalsFolder)!) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Goal build-root folder is a reparse point: {goalsFolder}");
            return Directory.GetDirectories(goalsFolder);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            return [];
        }
    }

    public GoalBuildRootLease? ReadLease(string root)
    {
        var folder = Path.Combine(root, "lease");
        var path = Path.Combine(folder, "lease.json");
        try
        {
            var goalsFolder = Path.GetDirectoryName(root)!;
            foreach (var entry in new[] { Path.GetDirectoryName(goalsFolder)!, goalsFolder, root, folder, path })
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    return null;
            var content = File.ReadAllText(path);
            using var document = JsonDocument.Parse(content);
            var lease = document.RootElement;
            if (!lease.TryGetProperty("goalId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: 32 } goalId || !goalId.All(Uri.IsHexDigit) ||
                !StringComparer.OrdinalIgnoreCase.Equals(goalId[..8], Path.GetFileName(root)) ||
                !lease.TryGetProperty("ownerProcessId", out var pid) || !pid.TryGetInt32(out var processId) || processId <= 0 ||
                !TerminalBuildRootRetention.TryReadOwnerStartTime(lease, out var startedAt))
                return null;
            var repo = lease.TryGetProperty("repositoryRoot", out var repository) && repository.ValueKind == JsonValueKind.String &&
                repository.GetString() is { } repositoryRoot && Path.IsPathFullyQualified(repositoryRoot)
                ? GoalBuildRootIndex.Normalize(repositoryRoot) : null;
            DateTimeOffset? lastUsed = lease.TryGetProperty("lastUsedAt", out var used) &&
                used.ValueKind == JsonValueKind.String && used.TryGetDateTimeOffset(out var timestamp) ? timestamp : null;
            return new(goalId, repo, processId, startedAt, lastUsed, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    public TerminalBuildRootRetainedBytes.Measurement Measure(string root) =>
        TerminalBuildRootRetainedBytes.Measure(root, DirectorySizeWalker.Default);
}
