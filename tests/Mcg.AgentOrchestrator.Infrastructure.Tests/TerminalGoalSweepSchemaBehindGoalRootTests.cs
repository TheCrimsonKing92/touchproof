using System.Security.Cryptography;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class TerminalGoalSweepSchemaBehindGoalRootTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("shared-sweep-").FullName;
    private readonly string _repo;
    private readonly OrchestratorProjectRegistry _registry;
    private readonly string _defaultDb;
    private readonly string _projectDb;
    private readonly DotnetBuildStorageRoot _storage;
    private readonly GoalId _projectGoal = GoalId.New();
    private readonly string _projectRoot;
    private readonly string _orphanRoot;

    public TerminalGoalSweepSchemaBehindGoalRootTests()
    {
        _repo = Directory.CreateDirectory(Path.Combine(_temp, "default")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_temp, "other")).FullName;
        _registry = new OrchestratorProjectRegistry(Path.Combine(_temp, "registry"), Path.Combine(_temp, "data"));
        _registry.CreateProject("other", other);
        _defaultDb = OrchestratorWorkspace.ForDirectory(_repo).SqliteStatePath;
        _projectDb = _registry.GetRequiredProject("other").ResolveWorkspace().SqliteStatePath;
        StateDbMigrations.EnsureUpToDate(_defaultDb);
        StateDbMigrations.EnsureUpToDate(_projectDb);

        _storage = new DotnetBuildStorageRoot(Path.Combine(_temp, "isolated"));
        _projectRoot = DotnetBuildEnvironmentManager.CreateAttempt(
            _projectGoal, "acceptance", storageRoot: _storage, repositoryRoot: other).RootPath;
        _orphanRoot = DotnetBuildEnvironmentManager.CreateAttempt(
            GoalId.New(), "acceptance", storageRoot: _storage, repositoryRoot: _repo).RootPath;
        File.WriteAllText(Path.Combine(_projectRoot, "keep.bin"), "project goal bytes");
        GoalBuildRootFixture.IndexExistingRoots(_defaultDb, _storage);
    }

    [Fact]
    public void Schema_behind_registered_store_protects_its_goal_ids_and_allows_reclaim()
    {
        using (var connection = new SqliteConnection($"Data Source={_projectDb};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO goals (id, status, objective, updated_at, snapshot_json)
                VALUES ($id, 'Active', 'project goal', '2026-01-01', '{}');
                DELETE FROM schema_migrations WHERE migration_number = (SELECT MAX(migration_number) FROM schema_migrations);
                """;
            command.Parameters.AddWithValue("$id", _projectGoal.Value);
            command.ExecuteNonQuery();
        }
        Assert.False(StateDbMigrations.IsUpToDate(_projectDb));
        var storeBefore = SHA256.HashData(File.ReadAllBytes(_projectDb));
        var rootBefore = Snapshot(_projectRoot);

        var result = Sweep();

        Assert.Empty(result.GoalRootReclaimFailures!);
        Assert.DoesNotContain(result.OperatorEvents, line => line.StartsWith("SWEEP_GOAL_ROOT_RECLAIM_FAILED", StringComparison.Ordinal));
        Assert.Equal(_orphanRoot, Assert.Single(result.ReclaimedGoalRoots!));
        Assert.False(Directory.Exists(_orphanRoot));
        Assert.Equal(rootBefore, Snapshot(_projectRoot));
        Assert.False(StateDbMigrations.IsUpToDate(_projectDb));
        Assert.Equal(storeBefore, SHA256.HashData(File.ReadAllBytes(_projectDb)));
    }

    [Fact]
    public void Corrupt_registered_store_keeps_every_goal_root_and_reports_that_store()
    {
        File.WriteAllBytes(_projectDb, []);

        var result = Sweep();

        Assert.Equal(_orphanRoot, Assert.Single(result.ReclaimedGoalRoots!));
        Assert.False(Directory.Exists(_orphanRoot));
        Assert.True(Directory.Exists(_projectRoot));
        var failure = Assert.Single(result.GoalRootReclaimFailures!);
        Assert.Contains($"SWEEP_GOAL_ROOT_RECLAIM_FAILED detail=\"{failure}\"", result.OperatorEvents);
        Assert.Equal($"shared goal store unavailable or not migrated: {_projectDb}", failure);
    }

    [Fact]
    public void Non_sqlite_registered_store_keeps_every_goal_root_with_existing_read_failure()
    {
        File.WriteAllText(_projectDb, "not a SQLite database");

        var result = Sweep();

        Assert.Equal(_orphanRoot, Assert.Single(result.ReclaimedGoalRoots!));
        Assert.False(Directory.Exists(_orphanRoot));
        Assert.True(Directory.Exists(_projectRoot));
        var failure = Assert.Single(result.GoalRootReclaimFailures!);
        Assert.Contains($"SWEEP_GOAL_ROOT_RECLAIM_FAILED detail=\"{failure}\"", result.OperatorEvents);
        Assert.Contains(_projectDb, failure);
        Assert.StartsWith("shared goal store read failed:", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void Unreadable_canonical_store_keeps_every_goal_root_and_reports_that_store()
    {
        // Leave the index and migration metadata readable so the sweep reaches the goal query.
        using (var connection = new SqliteConnection($"Data Source={_defaultDb};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE goals RENAME TO hidden_goals";
            command.ExecuteNonQuery();
        }
        Assert.True(StateDbMigrations.IsUpToDate(_defaultDb));

        Assert.Contains(_defaultDb, AssertSweepKeptBothRoots());
    }

    [Fact]
    public void Two_unreadable_project_stores_each_emit_their_own_reclaim_failure()
    {
        var third = Directory.CreateDirectory(Path.Combine(_temp, "third")).FullName;
        var thirdDb = _registry.CreateProject("third", third).ResolveWorkspace().SqliteStatePath;
        StateDbMigrations.EnsureUpToDate(thirdDb);
        File.WriteAllBytes(_projectDb, []);
        File.WriteAllText(thirdDb, "not a SQLite database");

        var result = Sweep();

        Assert.Equal(_orphanRoot, Assert.Single(result.ReclaimedGoalRoots!));
        var events = result.OperatorEvents.Where(line =>
            line.StartsWith("SWEEP_GOAL_ROOT_RECLAIM_FAILED", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, events.Length);
        Assert.Contains(events, line => line.Contains(_projectDb, StringComparison.Ordinal));
        Assert.Contains(events, line => line.Contains(thirdDb, StringComparison.Ordinal));
    }

    private TerminalGoalSweepOwnedRootResult Sweep() =>
        TerminalGoalSweep.ReapOwnedBuildRootsCore(
            _defaultDb, _storage, new TerminalGoalSweep.OwnedRootSweepState(),
            _ => false, usesSharedStorageRoot: true,
            canonicalRepoRoot: _repo, projectRegistry: _registry);

    private string AssertSweepKeptBothRoots()
    {
        var result = Sweep();

        Assert.Empty(result.ReclaimedGoalRoots!);
        Assert.True(Directory.Exists(_projectRoot));
        Assert.True(Directory.Exists(_orphanRoot));
        var failure = Assert.Single(result.GoalRootReclaimFailures!);
        Assert.Contains($"SWEEP_GOAL_ROOT_RECLAIM_FAILED detail=\"{failure}\"", result.OperatorEvents);
        return failure;
    }

    private static string[] Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .OrderBy(path => path, StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
        .ToArray();

    public void Dispose()
    {
        while (DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(25, _storage).Count == 25) { }
        Directory.Delete(_temp, recursive: true);
    }
}
