using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TerminalGoalSweepBuildRootCadenceTests : IDisposable
{
    private readonly DirectoryInfo fixture = Directory.CreateTempSubdirectory("build-root-cadence-");

    [Fact]
    public void Sweep_coalesces_goal_transitions_on_the_same_tick()
    {
        using var indexed = new GoalBuildRootFixture();
        var first = GoalBuildRootFixture.Id(1);
        var second = GoalBuildRootFixture.Id(2);
        indexed.CreateRoot(first, 1001, register: true);
        indexed.CreateRoot(second, 1002, register: true);
        (GoalId, GoalStatus)[] active = [(first, GoalStatus.Active), (second, GoalStatus.Active)];
        (GoalId, GoalStatus)[] terminal = [(first, GoalStatus.Completed), (second, GoalStatus.Cancelled)];

        Assert.Equal(0, indexed.Tick(active, LiveOwner).GoalRootsExamined);
        var unchanged = indexed.Tick(active, LiveOwner);
        Assert.Equal(0, unchanged.GoalRootsExamined);
        Assert.Empty(unchanged.ReclaimedGoalRoots!);
        Assert.Empty(unchanged.GoalRootReclaimFailures!);
        Assert.Equal(2, indexed.Tick(terminal, LiveOwner).GoalRootsExamined);
        Assert.Equal(0, indexed.Tick(terminal, LiveOwner).GoalRootsExamined);
    }

    [Fact]
    public async Task Sweep_runs_early_once_after_checkpoint_evicts_a_live_goal()
    {
        // The database and all sweep roots belong to this fixture.
        var db = Path.Combine(fixture.FullName, "checkpoint.db");
        var repository = InfrastructureTestSupport.CreateMigratedStateRepository(db);
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, AgentCatalog.Default().Agents, "Checkpoint sweep fixture");
        using var indexed = new GoalBuildRootFixture();
        indexed.CreateRoot(goal.Id, 1001, register: true);
        await repository.SaveAsync(kernel);
        var baselines = new Dictionary<string, GoalSnapshot> { [goal.Id.Value] = kernel.ExportGoalSnapshot(goal.Id) };

        var goalReloads = new Dictionary<string, ConductorGoalReloadObservation>();
        var reloadEvictions = new Dictionary<string, GoalStatus>();
        TerminalGoalSweepOwnedRootResult Tick(params string[] heldIds) => indexed.Tick(
            TerminalGoalSweep.ObserveConductorBuildRootGoals(kernel, goalReloads, reloadEvictions,
                heldIds.ToHashSet(StringComparer.Ordinal), indexed.State.BuildRootTrigger), LiveOwner);

        Assert.Equal(0, Tick().GoalRootsExamined);
        Assert.Equal(0, Tick().GoalRootsExamined);

        kernel.CancelGoal(goal.Id, "Checkpoint sweep fixture");
        var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(
            kernel, [goal.Id], baselines, repository, db, containTransientBaselineLoads: true, out var holds);
        Assert.Empty(holds);
        var checkpoint = Assert.Single(await repository.CheckpointGoalSnapshotsAsync(requests));
        Assert.True(checkpoint.IsDurable);
        var save = Assert.IsType<GoalSnapshotSaveResult>(checkpoint.SaveResult);
        Assert.Equal(GoalStatus.Cancelled, save.PersistedSnapshot!.Status);
        CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(kernel, save);
        Assert.Equal(1, kernel.EvictTerminalGoalAggregates([goal.Id]));
        Assert.Empty(kernel.Goals);

        Assert.Equal(0, Tick(goal.Id.Value).GoalRootsExamined);
        Assert.Equal(1, Tick().GoalRootsExamined);
        Assert.Equal(0, Tick().GoalRootsExamined);
    }

    [Fact]
    public void Sweep_measures_cpu_once_on_admission_and_records_zero_calls_on_skip()
    {
        using var indexed = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        indexed.CreateRoot(goal, 1001, register: true);
        indexed.StoreGoal(goal, GoalStatus.Active);
        indexed.Tick([(goal, GoalStatus.Active)], LiveOwner);
        indexed.ChangeGoal(goal, GoalStatus.Parked);
        var cpu = TimeSpan.Zero;
        indexed.Files.OnSizeWalk = () => cpu += TimeSpan.FromMilliseconds(7);

        string Tick()
        {
            var kernel = new AgentOrchestratorKernel();
            GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, AgentCatalog.Default().Agents, "Build-root sweep fixture");
            var loop = new ConductorBatchLoop(measuredSweep: _ =>
            {
                var result = ConductorTickStepLedger.Measure("owned-root-reap", () => indexed.Tick([(goal, GoalStatus.Parked)], LiveOwner));
                return new TerminalGoalSweepResult([]) { OwnedRoots = result };
            }, processCpuTime: () => cpu);
            var tick = ConductorBatchLoopTestsStepLedger.OneTick(
                loop, kernel, ConductorBatchLoopTestsStepLedger.FixtureDriver());
            return ConductorBatchLoopTestsStepLedger.Phase(tick, "sweep");
        }

        Assert.Contains(",owned-root-build-roots:7:1,", Tick());
        Assert.Contains(",owned-root-build-roots:0:0,", Tick());
    }

    [Fact]
    public void Policy_round_trips_the_interval_and_rejects_zero()
    {
        var policy = ConductorAutonomyPolicy.Conservative with { BuildRootReapIntervalSeconds = 30 };
        var json = policy.ToJson();
        Assert.Equal(30, ConductorAutonomyPolicy.ParseJson(json).BuildRootReapIntervalSeconds);
        Assert.Throws<FormatException>(() => ConductorAutonomyPolicy.ParseJson(
            (policy with { BuildRootReapIntervalSeconds = 0 }).ToJson()));
    }

    private static TerminalBuildRootOwnerInspection LiveOwner(int _, DateTimeOffset? __) =>
        new(TerminalBuildRootOwnerLiveness.Live, "fixture owner lives");

    public void Dispose() => fixture.Delete(recursive: true);

    internal sealed class SweepClock : TimeProvider
    {
        private TimeSpan elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) + elapsed;
        internal void Advance(TimeSpan amount) => elapsed += amount;
    }
}
