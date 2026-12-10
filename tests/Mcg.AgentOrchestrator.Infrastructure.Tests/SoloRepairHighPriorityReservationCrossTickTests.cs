using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorCrossTickTests;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Category", "CrossTick")]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class SoloRepairHighPriorityReservationCrossTickTests
{
    private const int Bound = ConductorBatchLoop.SoloRepairBypassSeniorityMaxTicks;
    private const string Hold = "result=held reason=solo-baseline-repair-reservation-held";
    private const string Expiry = "result=expired reason=solo-baseline-repair-reservation-expired";
    private const string Release = "result=released reason=solo-baseline-repair-reservation-released";

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task HoldsLowerPriorityGoalOnEveryTickBeforeTheBound()
    {
        await using var scenario = new Scenario();

        for (var age = 0; age < Bound; age++)
        {
            var lines = scenario.Tick();
            Assert.Contains(lines, line => IsAdmission(line,
                $"{Hold} goal={Prefix(scenario.Competitor)} reserved={Prefix(scenario.Waiter)} age={age}/{Bound}"));
            Assert.Empty(StartedGoals(lines));
            Assert.Equal(0, scenario.Attempts.HeldAttemptCount);
            scenario.MoveMain();
        }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ExpiresAtTheBoundAndAdmitsTheLowerGoalOnTheDeadlineTick()
    {
        await using var scenario = new Scenario(inFlight: false);
        Assert.Equal([Prefix(scenario.Competitor)], StartedGoals(scenario.Tick()));
        scenario.Attempts.RequiredHandleForTests(scenario.Competitor).CompleteForTests();
        var lower = scenario.NewReadyGoal(GoalPriority.Normal);
        scenario.InFlight = true;

        for (var age = 0; age < Bound; age++)
            Assert.Empty(StartedGoals(scenario.Tick()));

        var deadline = scenario.Tick();
        var expiry = Array.FindIndex(deadline, line => IsAdmission(line,
            $"{Expiry} reserved={Prefix(scenario.Waiter)} age={Bound}/{Bound}"));
        var bypass = Array.FindIndex(deadline, line => IsAdmission(line,
            $"result=admitted reason=parallel-acceptance-stalled-oldest-bypass goal={Prefix(lower)} bypassedOldest={Prefix(scenario.Waiter)}"));
        var started = Array.FindIndex(deadline, IsStarted);
        Assert.True(expiry >= 0 && expiry < started && expiry < bypass, string.Join(Environment.NewLine, deadline));
        Assert.DoesNotContain(deadline, line => IsAdmission(line, Hold));
        Assert.Equal([Prefix(lower)], StartedGoals(deadline));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ExpiredReservationDoesNotRearmAfterTheSlotFills()
    {
        await using var scenario = new Scenario();
        for (var age = 0; age < Bound; age++)
            Assert.Contains(scenario.Tick(), line => IsAdmission(line, Hold));

        var deadline = scenario.Tick();
        Assert.Contains(deadline, line => IsAdmission(line, Expiry));
        Assert.Equal([Prefix(scenario.Competitor)], StartedGoals(deadline));
        Assert.Empty(StartedGoals(scenario.Tick()));

        scenario.Attempts.RequiredHandleForTests(scenario.Competitor).CompleteForTests();
        var next = scenario.NewReadyGoal(GoalPriority.Normal);
        var available = scenario.Tick();
        Assert.Equal([Prefix(next)], StartedGoals(available));
        Assert.DoesNotContain(available, line => IsAdmission(line, Hold));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task AdmitsTheWaiterFirstOnTheTickAfterRechecksFinish()
    {
        await using var scenario = new Scenario();
        Assert.Contains(scenario.Tick(), line => IsAdmission(line, Hold));

        scenario.FinishRechecks();

        var ready = scenario.Tick();
        Assert.Contains(ready, line => IsAdmission(line,
            $"{Release} cause=rechecks-finished reserved={Prefix(scenario.Waiter)} age=1/{Bound}"));
        Assert.Equal([Prefix(scenario.Waiter)], StartedGoals(ready));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ReleasesWhenRechecksStopButRepairRemainsPending()
    {
        await using var scenario = new Scenario();
        Assert.Contains(scenario.Tick(), line => IsAdmission(line, Hold));

        scenario.InFlight = false;

        var released = scenario.Tick();
        Assert.Contains(released, line => IsAdmission(line,
            $"{Release} cause=rechecks-not-in-flight reserved={Prefix(scenario.Waiter)} age=1/{Bound}"));
        Assert.Equal([Prefix(scenario.Competitor)], StartedGoals(released));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void LiveRecheckLookupRequiresTheCurrentGoalRevisionAndOwner()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var ownerStatus = SpawnTrackedProcessStatus.LiveMatch;
        var attempts = new SoloRepairCheckAttemptCoordinator(workspace,
            new(Path.Combine(workspace.OrchestratorDirectory, "build")),
            (_, _) => new SpawnProcessIdentity(1234, DateTimeOffset.UtcNow, "fixture.exe"), _ => ownerStatus);
        var candidate = fixture.Context.CandidateSha;
        var main = fixture.Context.MainSha;
        var currentMain = main;
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root), _ => new(candidate, currentMain),
            _ => fixture.Context, () => throw new InvalidOperationException("Lookup cannot route a failure."),
            _ => new GoalLifecycleFacts(WorkspaceExists: true),
            (_, _, _, _) => throw new InvalidOperationException("Lookup cannot escalate."),
            (_, _) => throw new InvalidOperationException("Lookup cannot start a check."), checkAttempts: attempts);
        var finding = SoloRepairReplayTests.Finding() with { Inherited = false, Reason = "Needs focused attribution." };
        var other = fixture.Kernel.CreateGoal("Independent acceptance waiter");
        store.Retain(fixture.Goal.Id.Value, [finding]);
        store.Retain(other.Id.Value, [finding]);
        var key = SoloBaselineRepairStore.AttributionKey(fixture.Goal.Id.Value, finding, candidate, main);
        var proof = SoloBaselineRepairStore.FocusedProofIdentity(key, finding, candidate, main,
            runBaseline: true, allowCandidatePass: true);
        Assert.False(coordinator.HasLiveRechecks(fixture.Goal));

        attempts.StartOrObserve(store, new SoloRepairCheckRequest(key, finding, candidate, main, true, true, proof),
            maxConcurrentChecks: 1, goalId: fixture.Goal.Id);
        Assert.True(coordinator.HasLiveRechecks(fixture.Goal));
        Assert.False(coordinator.HasLiveRechecks(other));

        currentMain = candidate;
        Assert.False(coordinator.HasLiveRechecks(fixture.Goal));
        currentMain = main;
        ownerStatus = SpawnTrackedProcessStatus.DeadOrRecycled;
        Assert.False(coordinator.HasLiveRechecks(fixture.Goal));
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.InlineData(GoalPriority.Normal, GoalPriority.Low, true, true)]
    [Xunit.InlineData(GoalPriority.High, GoalPriority.Normal, false, true)]
    [Xunit.InlineData(GoalPriority.High, GoalPriority.Normal, true, false)]
    [Xunit.InlineData(GoalPriority.High, GoalPriority.High, true, true)]
    [Xunit.InlineData(GoalPriority.High, GoalPriority.Critical, true, true)]
    public async Task AdmitsLowerGoalWithoutReservationWhenIneligible(GoalPriority waiterPriority,
        GoalPriority competitorPriority, bool repairPending, bool inFlight)
    {
        await using (var eligible = new Scenario())
        {
            Assert.Contains(eligible.Tick(), line => IsAdmission(line,
                $"{Hold} goal={Prefix(eligible.Competitor)} reserved={Prefix(eligible.Waiter)} age=0/{Bound}"));
        }

        await using var scenario = new Scenario(waiterPriority, competitorPriority, repairPending, inFlight);
        var lines = scenario.Tick();

        Assert.Equal([Prefix(scenario.Competitor)], StartedGoals(lines));
        Assert.DoesNotContain(lines, line => IsAdmission(line, "solo-baseline-repair-reservation-"));
        if (waiterPriority >= competitorPriority)
        {
            var waiterHeld = Array.FindIndex(lines, line => IsAdmission(line,
                $"result=held reason=parallel-acceptance-candidate goal={Prefix(scenario.Waiter)}"));
            Assert.True(waiterHeld >= 0 && waiterHeld < Array.FindIndex(lines, IsStarted), string.Join(Environment.NewLine, lines));
        }
    }

    private static bool IsAdmission(string line, string detail) =>
        line.StartsWith("ADMISSION ", StringComparison.Ordinal) && line.Contains(detail, StringComparison.Ordinal);

    private static string Prefix(Goal goal) => goal.Id.Value[..8];

    private static bool IsStarted(string line) =>
        line.StartsWith("ACCEPTANCE goal=", StringComparison.Ordinal) && line.Contains("result=started", StringComparison.Ordinal);

    private static string[] StartedGoals(IEnumerable<string> lines) => lines
        .Where(IsStarted)
        .Select(line => line.Substring("ACCEPTANCE goal=".Length, 8))
        .ToArray();

    private sealed class ScenarioClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly ManualConductorTimeProviderForTests _time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mcg-repair-reservation-");
        private readonly AgentOrchestratorKernel _kernel;
        private readonly ConductorBatchLoop _loop;
        private readonly ConductorDriver _driver;
        private bool _waiterBlocked = true;
        private int _created;
        private int _mainVersion = 1;

        internal Scenario(GoalPriority waiterPriority = GoalPriority.High, GoalPriority competitorPriority = GoalPriority.Normal,
            bool repairPending = true, bool inFlight = true)
        {
            InFlight = inFlight;
            RepairPending = repairPending;
            Attempts = new(_time);
            _kernel = new(new ScenarioClock(_time));
            Waiter = NewReadyGoal(waiterPriority);
            Competitor = NewReadyGoal(competitorPriority);
            _loop = new(utcNow: _time.GetUtcNow)
            {
                BypassSeniority = new((goal, _) => goal.Id == Waiter.Id && RepairPending,
                    goal => goal.Id == Waiter.Id && InFlight)
            };
            _driver = new ConductorDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningPaidWorkerCount: () => 0,
                createWorkspace: _ => "/tmp/workspace",
                dispatchAndStart: _ => throw new InvalidOperationException("This fixture uses already-verified goals."),
                startRecordedDispatches: null,
                buildServerShutdown: null,
                runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                runAdvisorySemanticAcceptance: null,
                retryTask: null,
                recordTaskNote: null,
                recordCriterionRetryFeedback: null,
                clearCriterionRetryFeedback: null,
                rebaseOntoMain: _ => new GoalWorktreeRebaseResult(
                    GoalWorktreeRebaseStatus.AlreadyFastForwardable, "goal/test", "OK", [], null),
                land: (goal, _) => new LandingResult(goal.Id.Value, Prefix(goal), new LandingDecision.Promote(), "integration", true, "ok"),
                afterSuccessfulLanding: (goal, _) => _kernel.CompleteGoal(goal.Id, "Fixture landing finished."),
                record: _ => { },
                cleanup: _ => new GoalWorktreeRemoveResult("Workspace cleaned up.", null, [], null),
                writeEscalation: (_, _, _) => { },
                classifyChangeRisk: _ => null,
                getLandingFileScopes: goal => goal.Id == Waiter.Id && _waiterBlocked
                    ? throw new IOException("Waiter candidate preparation unavailable.")
                    : [$"src/{goal.Id.Value}.cs"],
                runAcceptanceVerificationWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                parallelAcceptanceAttemptCoordinator: Attempts.AttemptCoordinator,
                getAcceptanceSlotCount: _ => 1,
                resolveAcceptanceHeads: goal => (goal.Id.Value.PadRight(40, 'f'), $"{_mainVersion:x40}"),
                isVerificationGateSatisfied: _ => true,
                utcNow: _time.GetUtcNow);
        }

        internal Goal Waiter { get; }
        internal Goal Competitor { get; }
        internal HoldingAcceptanceAttemptsAcrossTicksFixture Attempts { get; }
        internal bool InFlight { get; set; }
        private bool RepairPending { get; set; }

        internal void MoveMain() => _mainVersion++;

        internal void FinishRechecks()
        {
            InFlight = false;
            RepairPending = false;
            _waiterBlocked = false;
        }

        internal Goal NewReadyGoal(GoalPriority priority)
        {
            _time.AdvanceForTests(TimeSpan.FromSeconds(1));
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(_kernel, AgentCatalog.Default().Agents,
                $"Update src/ReservationWaiter{++_created}.cs");
            var completedAt = _time.GetUtcNow();
            var task = goal.Tasks.Single();
            _kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("test-worker", "test.exe", "C:\\tmp", completedAt));
            _kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("test.exe", "C:\\tmp", 0, "ok", string.Empty, completedAt));
            _kernel.RecordGoalPolicyDecision(goal.Id, "Verified before acceptance admission.");
            _kernel.SetGoalPriority(goal.Id, priority, "test", "Set acceptance order for the scenario.");
            return _kernel.GetGoal(goal.Id);
        }

        internal string[] Tick()
        {
            Attempts.AdvanceTimeForTests(TimeSpan.FromSeconds(1));
            BatchTickSummary? summary = null;
            _loop.Run(_kernel, _driver, ConductorAutonomyPolicy.Conservative,
                Path.Combine(_directory.FullName, "stop.txt"), maxIterations: 1, onTick: tick => summary = tick);
            Assert.Equal(0, Attempts.ProcessSpawnCount);
            return Assert.IsType<BatchTickSummary>(summary).ProgressLines!.ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            try { await Attempts.DisposeAsync(); }
            finally { _directory.Delete(recursive: true); }
        }
    }
}
