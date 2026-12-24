using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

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
