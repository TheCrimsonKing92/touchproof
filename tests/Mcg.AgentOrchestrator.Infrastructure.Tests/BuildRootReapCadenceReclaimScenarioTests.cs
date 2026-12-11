using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Every filesystem root, registry and SQLite store belongs to this fixture.
public sealed class BuildRootReapCadenceReclaimScenarioTests : IDisposable
{
    private readonly string fixture = Directory.CreateTempSubdirectory("build-root-cadence-scenario-").FullName;
    private readonly TerminalGoalSweep.OwnedRootSweepState state = new();
    private readonly TerminalGoalSweepBuildRootCadenceTests.SweepClock clock = new();
    private string Repo => Path.Combine(fixture, "repo");
    private string Db => Path.Combine(Repo, ".orchestrator", "state.db");
    private DotnetBuildStorageRoot Storage => new(Path.Combine(fixture, "storage"));

    [Fact]
    public void Sweep_reclaims_on_owner_exit_and_terminal_transition_while_protecting_live_roots()
    {
        var projects = new OrchestratorProjectRegistry(Path.Combine(fixture, "registry"), Path.Combine(fixture, "data"));
        var policy = ConductorAutonomyPolicy.Conservative with { BuildRootRetentionDays = 3 };
        var initiallyTerminal = Enumerable.Range(1, 3).Select(index => Seed(index, GoalStatus.Completed)).ToArray();
        var transitioning = Seed(4, GoalStatus.Active);
        var active = Seed(5, GoalStatus.Active);
        var parked = Seed(6, GoalStatus.Parked);
        var activeSnapshot = TerminalBuildRootRetentionScenarioTests.Snapshot(active.Root);
        var parkedSnapshot = TerminalBuildRootRetentionScenarioTests.Snapshot(parked.Root);

        GoalBuildRootFixture.IndexExistingRoots(Db, Storage);
        foreach (var goal in initiallyTerminal.Concat([transitioning, active, parked]))
            TerminalBuildRootRetentionScenarioTests.InsertGoal(Db, goal.Id.Value, goal.Status.ToString(), clock.GetUtcNow().AddDays(-10));
        var thirdOwnerExited = false;
        TerminalGoalSweepOwnedRootResult Sweep(bool transitioned = false) =>
            TerminalGoalSweep.ReapOwnedBuildRootsCore(Db, Storage, state,
                pid => (pid == 3 && !thirdOwnerExited) || pid is 5 or 6,
                usesSharedStorageRoot: true, canonicalRepoRoot: Repo, projectRegistry: projects,
                reclaimGoalRoots: false, policy: policy, timeProvider: clock,
                goals: [(transitioning.Id, transitioned ? GoalStatus.Completed : GoalStatus.Active),
                    (active.Id, GoalStatus.Active), (parked.Id, GoalStatus.Parked)]);

        void AssertProtected()
        {
            Assert.Equal(activeSnapshot, TerminalBuildRootRetentionScenarioTests.Snapshot(active.Root));
            Assert.Equal(parkedSnapshot, TerminalBuildRootRetentionScenarioTests.Snapshot(parked.Root));
        }

        Assert.Contains("reclaimed=2", Sweep().BuildRootRetentionSummary);
        Assert.All(initiallyTerminal.Take(2), goal => Assert.False(Directory.Exists(goal.Root)));
        Assert.True(Directory.Exists(initiallyTerminal[2].Root));
        Assert.True(Directory.Exists(transitioning.Root));
        AssertProtected();

        var skipped = Sweep();
        Assert.Null(skipped.BuildRootRetentionSummary);
        Assert.Equal(0, skipped.RemovedCount);
        Assert.True(Directory.Exists(initiallyTerminal[2].Root));
        AssertProtected();

        thirdOwnerExited = true;
        Assert.Contains("reclaimed=1", Sweep().BuildRootRetentionSummary);
        Assert.False(Directory.Exists(initiallyTerminal[2].Root));
        Assert.True(Directory.Exists(transitioning.Root));
        AssertProtected();

        MarkCompleted(transitioning.Id);
        Assert.Contains("reclaimed=1", Sweep(transitioned: true).BuildRootRetentionSummary);
        Assert.False(Directory.Exists(transitioning.Root));
        AssertProtected();

        Assert.Null(Sweep(transitioned: true).BuildRootRetentionSummary);
        AssertProtected();
    }

    private (GoalId Id, string Root, GoalStatus Status) Seed(int number, GoalStatus status)
    {
        var id = new GoalId($"{number:00000000}000000000000000000000000");
        var root = DotnetBuildEnvironmentManager.CreateAttempt(id, "acceptance",
            storageRoot: Storage, repositoryRoot: Repo).RootPath;
        File.WriteAllBytes(Path.Combine(root, "payload.bin"), new byte[1000]);
        var leasePath = Path.Combine(root, "lease", "lease.json");
        var lease = JsonNode.Parse(File.ReadAllText(leasePath))!;
        lease["ownerProcessId"] = number;
        lease["lastUsedAt"] = clock.GetUtcNow().AddDays(-10);
        File.WriteAllText(leasePath, lease.ToJsonString());
        return (id, root, status);
    }

    private void MarkCompleted(GoalId id)
    {
        using var connection = new SqliteConnection($"Data Source={Db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE goals SET status = 'Completed' WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    public void Dispose()
    {
        while (DotnetBuildEnvironmentManager.DrainOwnedRunRootWriteFailures(25, Storage).Count == 25) { }
        Directory.Delete(fixture, recursive: true);
    }
}
