using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class GoalBuildRootIndexRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Creating_call_returns_with_durable_owner(bool createLease)
    {
        using var fixture = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        var previous = GoalBuildRootIndex.CreationIndexOverride.Value;
        GoalBuildRootIndex.CreationIndexOverride.Value = _ => fixture.Index;
        try
        {
            var environment = createLease
                ? DotnetBuildEnvironmentManager.CreateAttempt(goal, "test", storageRoot: fixture.Storage, repositoryRoot: fixture.Repo)
                : DotnetBuildEnvironmentManager.ResolveGoalEnvironment(goal, fixture.Storage);
            var row = Assert.Single(new GoalBuildRootIndex(fixture.Db).ReadAll(fixture.Storage));
            Assert.Equal(environment.RootPath, row.RootPath);
            Assert.Equal(goal.Value, row.GoalId);
            Assert.Equal(Environment.ProcessId, row.ProcessId);
            Assert.Equal(TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt, row.StartedAt);
            Assert.True(row.HasOwner);

            if (createLease)
                DotnetBuildEnvironmentManager.CreateAttempt(goal, "retry", storageRoot: fixture.Storage, repositoryRoot: fixture.Repo);
            else
                DotnetBuildEnvironmentManager.ResolveGoalEnvironment(goal, fixture.Storage);
            Assert.Equal(row.Revision, Assert.Single(fixture.Index.ReadAll(fixture.Storage)).Revision);
        }
        finally
        {
            GoalBuildRootIndex.CreationIndexOverride.Value = previous;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Creating_call_propagates_registration_failure(bool createLease)
    {
        using var fixture = new GoalBuildRootFixture();
        Assert.Empty(fixture.Index.ReadAll(fixture.Storage));
        using (var connection = StateDbConnectionFactory.Open(fixture.Db, StateDbConnectionProfile.ReadWrite))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_goal_root BEFORE INSERT ON goal_build_roots
                BEGIN SELECT RAISE(ABORT, 'fixture rejects goal root'); END;
                """;
            command.ExecuteNonQuery();
        }
        var previous = GoalBuildRootIndex.CreationIndexOverride.Value;
        GoalBuildRootIndex.CreationIndexOverride.Value = _ => fixture.Index;
        try
        {
            var goal = GoalBuildRootFixture.Id(2);
            var error = Assert.Throws<SqliteException>(() =>
            {
                if (createLease)
                    DotnetBuildEnvironmentManager.CreateAttempt(goal, "test", storageRoot: fixture.Storage);
                else
                    DotnetBuildEnvironmentManager.ResolveGoalEnvironment(goal, fixture.Storage);
            });
            Assert.Contains("fixture rejects goal root", error.Message);
            Assert.Empty(fixture.Index.ReadAll(fixture.Storage));
        }
        finally
        {
            GoalBuildRootIndex.CreationIndexOverride.Value = previous;
        }
    }
}

internal sealed class GoalBuildRootFixture : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("goal-root-index-");
    internal string Repo => _directory.FullName;
    internal string Db => Path.Combine(Repo, ".orchestrator", "state.db");
    internal DotnetBuildStorageRoot Storage { get; }
    internal GoalBuildRootIndex Index { get; }
    internal Clock Now { get; } = new();
    internal Probe Files { get; } = new();
    internal TerminalGoalSweep.OwnedRootSweepState State { get; } = new();

    internal GoalBuildRootFixture()
    {
        StateDbMigrations.EnsureUpToDate(Db);
        Storage = new(Path.Combine(Repo, "storage"));
        Index = new(Db);
    }

    internal static GoalId Id(int number) => new($"{number:x8}000000000000000000000000");

    internal static GoalBuildRootIndex IndexExistingRoots(string db, DotnetBuildStorageRoot storage)
    {
        StateDbMigrations.EnsureUpToDate(db);
        var index = new GoalBuildRootIndex(db);
        index.Reconcile(storage, SystemGoalBuildRootFileSystem.Instance);
        return index;
    }

    internal string CreateRoot(GoalId id, int pid, bool register, bool writeLease = true)
    {
        var root = DotnetBuildStorageLayout.GoalRoot(id, Storage);
        void Write()
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "payload"), "payload");
            if (!writeLease) return;
            var leaseFolder = Directory.CreateDirectory(Path.Combine(root, "lease")).FullName;
            File.WriteAllText(Path.Combine(leaseFolder, "lease.json"), JsonSerializer.Serialize(new
            {
                goalId = id.Value,
                repositoryRoot = Repo,
                ownerProcessId = pid,
                ownerProcessStartedAt = Now.GetUtcNow().AddDays(-12),
                lastUsedAt = Now.GetUtcNow().AddDays(-10)
            }));
        }
        if (register)
            GoalBuildRootIndex.EnsureRecorded(Index, root, id, Repo, Write);
        else
            Write();
        return root;
    }

    internal void StoreGoal(GoalId id, GoalStatus status) =>
        TerminalBuildRootRetentionScenarioTests.InsertGoal(Db, id.Value, status.ToString(), Now.GetUtcNow().AddDays(-10));

    internal void ChangeGoal(GoalId id, GoalStatus status)
    {
        using var connection = StateDbConnectionFactory.Open(Db, StateDbConnectionProfile.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE goals SET status=$status WHERE id=$id";
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    internal TerminalGoalSweepOwnedRootResult Tick(IEnumerable<(GoalId, GoalStatus)> goals,
        Func<int, DateTimeOffset?, TerminalBuildRootOwnerInspection> inspect,
        ConductorAutonomyPolicy? policy = null, TerminalGoalSweep.OwnedRootSweepState? state = null) =>
        TerminalGoalSweep.ReapOwnedBuildRoots(Db, reclaimGoalRoots: true, tempRoot: Path.Combine(Repo, "temp"),
            clock: Now, sweepState: state ?? State, storageRoot: Storage, orchestratorTempParent: Path.Combine(Repo, "janitor"),
            goals: goals, goalRootFiles: Files, inspectGoalOwner: inspect,
            policy: policy ?? ConductorAutonomyPolicy.Conservative with { BuildRootRetentionDays = 1 });

    public void Dispose() => _directory.Delete(recursive: true);

    internal sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    internal sealed class Probe : IGoalBuildRootFileSystem
    {
        private static readonly SystemGoalBuildRootFileSystem SystemFiles = SystemGoalBuildRootFileSystem.Instance;
        internal List<string> Listings { get; } = [];
        internal List<string> LeaseReads { get; } = [];
        internal List<string> SizeWalks { get; } = [];
        internal Action? OnSizeWalk { get; set; }

        public IReadOnlyList<string> ListGoalRoots(string folder)
        {
            Listings.Add(folder);
            return SystemFiles.ListGoalRoots(folder);
        }

        public GoalBuildRootLease? ReadLease(string root)
        {
            LeaseReads.Add(root);
            return SystemFiles.ReadLease(root);
        }

        public TerminalBuildRootRetainedBytes.Measurement Measure(string root)
        {
            SizeWalks.Add(root);
            OnSizeWalk?.Invoke();
            return SystemFiles.Measure(root);
        }

        internal void Clear()
        {
            Listings.Clear();
            LeaseReads.Clear();
            SizeWalks.Clear();
        }
    }
}
