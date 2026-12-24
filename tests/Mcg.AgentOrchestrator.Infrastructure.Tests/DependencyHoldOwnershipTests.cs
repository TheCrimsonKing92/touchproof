using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

// Parallel-safe: each case owns its kernel, injected clock, writers and temporary root.
public sealed class DependencyHoldOwnershipTests
{
    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    [InlineData(GoalStatus.Draft)]
    [InlineData(GoalStatus.Active)]
    [InlineData(GoalStatus.Verifying)]
    [InlineData(GoalStatus.Verified)]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.AcceptanceFailed)]
    public void Tick_ProgressingDependencyPastThreshold_ClearsHold(GoalStatus status)
    {
        using var fixture = new DependencyFixture(status);
        fixture.Run();
        Assert.Null(fixture.Goal.CurrentHold);
        Assert.Empty(fixture.Events("goal-escalation"));
        Assert.Empty(fixture.Events("goal-stalled"));
        Assert.Empty(fixture.Escalations());
        Assert.DoesNotContain(fixture.Lines, line => line.StartsWith("GOAL_STALLED ", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void Tick_ParkedDependencyPastThreshold_OperatorOwnsWaitWithoutStall()
    {
        using var fixture = new DependencyFixture(GoalStatus.Parked);
        fixture.Run();
        var disposition = $"GOAL goal={fixture.Goal.Id.Value[..8]} result=held reason={ConductorBatchLoop.SanitizeReason(fixture.Blocker)}";
        Assert.Contains(fixture.Lines, line => line.StartsWith($"{disposition} ts=", StringComparison.Ordinal));
        fixture.AssertNoStall();
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void Tick_ParkedDependencyUnparked_ClearsHoldWithoutEscalation()
    {
        using var fixture = new DependencyFixture(GoalStatus.Parked);
        fixture.Run();
        fixture.AssertNoStall();
        fixture.SetStatus(GoalStatus.Active);
        fixture.Now = fixture.Now.AddMinutes(11);
        fixture.Run(ticks: 1);
        fixture.AssertNoStall();
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    [InlineData(GoalStatus.WaitingForHuman)]
    [InlineData(null)]
    [InlineData(GoalStatus.Parked, true)]
    public void Tick_HumanOrUnknownDependencyPastThreshold_EscalatesOnce(GoalStatus? status, bool additionalUnknown = false)
    {
        using var fixture = new DependencyFixture(status, additionalUnknown);
        fixture.Run();
        Assert.NotNull(fixture.Goal.CurrentHold?.StalledAt);
        var escalation = Assert.Single(fixture.Events("goal-escalation"));
        Assert.Contains("ownerless-hold-stalled", escalation.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        Assert.Contains(fixture.Blocker, escalation.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        Assert.Contains("ownerless-hold-stalled", Assert.Single(fixture.Escalations()).GetProperty("reason").GetString()!,
            StringComparison.Ordinal);
        Assert.Single(fixture.Events("goal-stalled"));
        Assert.Single(fixture.Lines, line => line.StartsWith("GOAL_STALLED ", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void Tick_DependencyResumes_ClearsPreviouslyTrackedHold()
    {
        using var fixture = new DependencyFixture(GoalStatus.WaitingForHuman);
        fixture.Run(ticks: 1);
        Assert.NotNull(fixture.Goal.CurrentHold);
        fixture.SetStatus(GoalStatus.Active);
        fixture.Now = fixture.Now.AddMinutes(11);
        fixture.Run(ticks: 1);
        Assert.Null(fixture.Goal.CurrentHold);
        Assert.Empty(fixture.Events("goal-escalation"));
        Assert.Empty(fixture.Escalations());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void SoloFallbackWidthDenied_PastThreshold_AcceptanceQueueOwnsHoldWhileOwnerlessHoldEscalates()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        var previousWriter = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        try
        {
            using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
            var now = DateTimeOffset.UnixEpoch;
            var conduct = new ConductEventLogWriter(Path.Combine(root, "conduct.log"), utcNow: () => now);
            var timeline = new GoalLifecycleEventWriter(Path.Combine(root, "timeline"));
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = conduct;

            var kernel = new AgentOrchestratorKernel();
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(root, "attempts"), TrunkBranchName.Default,
                isProcessAlive: _ => true,
                launchOwnedProcess: _ => new ConductorParallelAcceptanceOwnedProcessLaunchResult(9801));
            var driver = SoloFallbackFixture.CreateDriver(coordinator);
            driver.HoldEscalationEventWriter = timeline;
            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 1 };

            var occupant = SoloFallbackFixture.CreateVerifiedGoal(kernel, "Occupy the acceptance slot");
            driver.BeginTick(kernel, 0);
            var started = Assert.IsType<ConductorAdvanceOutcome.Held>(driver.AdvanceOnce(occupant, policy).Outcome);
            Assert.Equal(GoalLifecycleState.Verifying, started.State);
            Assert.Single(coordinator.GetCapacityReservingAttempts([occupant.Id.Value]));

            var waiter = SoloFallbackFixture.CreateVerifiedGoal(kernel, "Wait for the acceptance slot");
            var control = SoloFallbackFixture.CreateVerifiedGoal(kernel, "Track an ownerless acceptance hold");
            driver.BeginTick(kernel, 1);
            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(driver.AdvanceOnce(waiter, policy).Outcome);
            Assert.Equal(GoalLifecycleState.Verified, held.State);
            Assert.Equal(
                $"acceptance width 1 reached; live acceptance occupants goal:{occupant.Id.Value[..8]}; retry on next conduct tick",
                held.Reason);
            var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
            Assert.Equal(6, decision.Rung);
            Assert.Equal("acceptance-width-admission", decision.DiscriminatingEvidence);

            var ownerless = new ConductorAdvanceOutcome.Held(
                GoalLifecycleState.Verified, "acceptance capacity state unavailable; retry on next conduct tick: fixture");
            var threshold = TimeSpan.FromMinutes(10);
            var changed = new HashSet<GoalId>();
            var lines = new List<string>();
            var start = now;
            foreach (var minutes in new[] { 0, 11, 22 })
            {
                now = start.AddMinutes(minutes);
                ConductorBatchLoop.TrackGoalOutcome(kernel, driver, waiter, held, now, threshold, changed, lines, conduct);
                ConductorBatchLoop.TrackGoalOutcome(kernel, driver, control, ownerless, now, threshold, changed, lines, conduct);
            }

            Assert.Equal(ConductorHoldOwner.AcceptanceQueue, held.Owner);
            Assert.Null(waiter.CurrentHold);
            Assert.Empty(ReadEvents(timeline.EventFilePath(waiter.Id), "eventType", "GoalEscalated"));

            Assert.NotNull(control.CurrentHold?.StalledAt);
            var escalation = Assert.Single(ReadEvents(conduct.CurrentPath, "eventKind", "goal-escalation"));
            Assert.Equal(control.Id.Value, escalation.GetProperty("goalId").GetString());
            Assert.StartsWith("ownerless-hold-stalled ", escalation.GetProperty("detail").GetString()!);
            var timelineEscalation = Assert.Single(ReadEvents(timeline.EventFilePath(control.Id), "eventType", "GoalEscalated"));
            Assert.Equal(escalation.GetProperty("detail").GetString(), timelineEscalation.GetProperty("reason").GetString());
            var stalledEvent = Assert.Single(ReadEvents(conduct.CurrentPath, "eventKind", "goal-stalled"));
            Assert.Equal(control.Id.Value[..8], stalledEvent.GetProperty("goalId").GetString());
            Assert.StartsWith($"GOAL_STALLED goal={control.Id.Value[..8]} ",
                Assert.Single(lines, line => line.StartsWith("GOAL_STALLED ", StringComparison.Ordinal)));
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previousWriter;
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void SoloLanding_TrainWaitIsOwnedAndMutationBlockerStalls()
    {
        var root = ConductorDriverTests.CreateTempDirectory();
        var previousWriter = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        try
        {
            var start = DateTimeOffset.UnixEpoch;
            var now = start;
            var conduct = new ConductEventLogWriter(Path.Combine(root, "conduct.log"), utcNow: () => now);
            var timeline = new GoalLifecycleEventWriter(Path.Combine(root, "timeline"));
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = conduct;
            var policy = ConductorAutonomyPolicy.Conservative;

            var (trainKernel, trainGoal) = SimpleGoal();
            PassVerification(trainKernel, trainGoal, trainGoal.Tasks.Single());
            var trainDriver = MakeDriver(
                runAcceptanceSummary: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                land: _ => throw new InvalidOperationException("An active merge train must hold solo landing."));
            trainDriver.HoldEscalationEventWriter = timeline;
            var members = new HashSet<string>(StringComparer.Ordinal) { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
            var trainKey = "train:" + string.Join('+', members.OrderBy(id => id, StringComparer.Ordinal));
            var runsField = typeof(ConductorDriver).GetField("_cohortGateRuns", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(runsField);
            var runs = Assert.IsType<ConcurrentDictionary<string, CohortGateRun>>(runsField.GetValue(trainDriver));
            Assert.True(runs.TryAdd(trainKey, new CohortGateRun(start, members, trainKey, new TaskCompletionSource())));
            Assert.Equal(trainKey, Assert.Single(trainDriver.GetActiveAcceptanceCohortCapacity().ActiveRoots).Key);

            var trainHold = Assert.IsType<ConductorAdvanceOutcome.Held>(trainDriver.AdvanceOnce(trainGoal, policy).Outcome);
            Assert.Equal(GoalLifecycleState.Verified, trainHold.State);
            var trainReason = $"merge train {trainKey} is in flight and goal {trainGoal.Id.Value[..8]} is not a member; landing waits for the train to settle";
            var expectedReason = $"Landing held at mutation boundary: {trainReason}";
            Assert.Equal(expectedReason, trainHold.Reason);
            var decision = ConductorDriverTestsLandingCompletionDecision.AssertDecisionAndPayload(
                trainHold, "landing-completion", "Hold", 8, "landing-mutation-boundary-hold", expectedReason, "Verified", null);
            ConductorDriverTestsLandingCompletionDecision.AssertFact(decision, "mutationBlockReason", trainReason);

            var (blockedKernel, blockedGoal) = SimpleGoal();
            PassVerification(blockedKernel, blockedGoal, blockedGoal.Tasks.Single());
            var blockedDriver = MakeDriver(
                runAcceptanceSummary: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                land: _ => throw new InvalidOperationException("A mutation blocker must hold solo landing."));
            blockedDriver.LandingMutationBlocker = () => "acceptance engine circuit is Pending";
            blockedDriver.HoldEscalationEventWriter = timeline;
            var blockedHold = Assert.IsType<ConductorAdvanceOutcome.Held>(blockedDriver.AdvanceOnce(blockedGoal, policy).Outcome);
            Assert.Equal(GoalLifecycleState.Verified, blockedHold.State);
            Assert.Equal("Landing held at mutation boundary: acceptance engine circuit is Pending", blockedHold.Reason);
            Assert.Equal(ConductorHoldOwner.None, blockedHold.Owner);

            var threshold = TimeSpan.FromMinutes(10);
            var changed = new HashSet<GoalId>();
            var lines = new List<string>();
            foreach (var minutes in new[] { 0, 11, 22 })
            {
                now = start.AddMinutes(minutes);
                ConductorBatchLoop.TrackGoalOutcome(trainKernel, trainDriver, trainGoal, trainHold, now, threshold, changed, lines, conduct);
                ConductorBatchLoop.TrackGoalOutcome(blockedKernel, blockedDriver, blockedGoal, blockedHold, now, threshold, changed, lines, conduct);
                Assert.Null(trainGoal.CurrentHold);
            }

            Assert.Equal(ConductorHoldOwner.AcceptanceQueue, trainHold.Owner);
            Assert.Empty(ReadEvents(timeline.EventFilePath(trainGoal.Id), "eventType", "GoalEscalated"));
            Assert.NotNull(blockedGoal.CurrentHold?.StalledAt);
            var escalation = Assert.Single(ReadEvents(conduct.CurrentPath, "eventKind", "goal-escalation"));
            Assert.Equal(blockedGoal.Id.Value, escalation.GetProperty("goalId").GetString());
            Assert.StartsWith("ownerless-hold-stalled ", escalation.GetProperty("detail").GetString()!);
            var timelineEscalation = Assert.Single(ReadEvents(timeline.EventFilePath(blockedGoal.Id), "eventType", "GoalEscalated"));
            Assert.Equal(escalation.GetProperty("detail").GetString(), timelineEscalation.GetProperty("reason").GetString());
            var stalled = Assert.Single(ReadEvents(conduct.CurrentPath, "eventKind", "goal-stalled"));
            Assert.Equal(blockedGoal.Id.Value[..8], stalled.GetProperty("goalId").GetString());
            Assert.StartsWith($"GOAL_STALLED goal={blockedGoal.Id.Value[..8]} ",
                Assert.Single(lines, line => line.StartsWith("GOAL_STALLED ", StringComparison.Ordinal)));
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previousWriter;
            Directory.Delete(root, recursive: true);
        }
    }

    private abstract class SoloFallbackFixture(ITestOutputHelper output) : ConductorBatchLoopTests(output)
    {
        internal static ConductorDriver CreateDriver(ConductorParallelAcceptanceAttemptCoordinator coordinator) =>
            MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                getLandingFileScopes: _ => ["docs/test-audit/critical-lanes-2026-10.md"],
                parallelAcceptanceAttemptCoordinator: coordinator);

        internal static Goal CreateVerifiedGoal(AgentOrchestratorKernel kernel, string objective) =>
            CreateVerifiedSimpleGoal(kernel, objective);
    }

    private sealed class DependencyFixture : IDisposable
    {
        private readonly string _root = ConductorDriverTests.CreateTempDirectory();
        private readonly AgentOrchestratorKernel _kernel;
        private readonly GoalId _dependency = GoalId.New();
        private readonly ConductorDriver _driver;
        private readonly ConductEventLogWriter _conduct;
        private readonly GoalLifecycleEventWriter _timeline;
        internal DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);
        internal Goal Goal { get; }
        internal string Blocker => $"waiting on dependency {_dependency.Value[..8]}";
        internal List<string> Lines { get; } = [];

        internal DependencyFixture(GoalStatus? status, bool additionalUnknown = false)
        {
            var (kernel, goal) = SimpleGoal();
            var snapshot = kernel.ExportSnapshot();
            kernel.ReplaceWithSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(item => item.Id == goal.Id.Value
                    ? item with { DependsOn = additionalUnknown ? [_dependency.Value, GoalId.New().Value] : [_dependency.Value] }
                    : item).ToArray()
            });
            _kernel = kernel;
            Goal = kernel.GetGoal(goal.Id);
            if (status is { } known) SetStatus(known);
            _driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true));
            _conduct = new ConductEventLogWriter(Path.Combine(_root, "conduct.log"), utcNow: () => Now);
            _timeline = new GoalLifecycleEventWriter(Path.Combine(_root, "timeline"), new FixtureClock(this),
                sessionRetentionOptions: new DispatchProviderSessionRetentionOptions(TimeSpan.Zero));
            _driver.HoldEscalationEventWriter = _timeline;
        }

        internal void SetStatus(GoalStatus status) => _kernel.MarkKnownDependencyGoalStatuses(
            [new KeyValuePair<GoalId, string>(_dependency, status.ToString())]);

        internal void Run(int ticks = 3)
        {
            var summary = new ConductorBatchLoop(conductEventLogWriter: _conduct, utcNow: () => Now).Run(
                _kernel, _driver, ConductorAutonomyPolicy.Conservative, Path.Combine(_root, "stop"),
                maxIterations: ticks, watchInterval: TimeSpan.FromSeconds(1),
                onTick: tick => Lines.AddRange(tick.ProgressLines ?? []),
                sleepFunc: _ => { Now = Now.AddMinutes(11); return false; },
                goalStallThreshold: TimeSpan.FromMinutes(10));
            Assert.Equal(ticks, summary.Ticks);
            Assert.True(summary.Held >= 1);
            Assert.Contains(Goal.Timeline, item => item.Message.Contains(Blocker, StringComparison.Ordinal));
        }

        internal void AssertNoStall()
        {
            Assert.Null(Goal.CurrentHold);
            Assert.Empty(Events("goal-escalation"));
            Assert.Empty(Events("goal-stalled"));
            Assert.Empty(Escalations());
            Assert.DoesNotContain(Lines, line => line.StartsWith("GOAL_STALLED ", StringComparison.Ordinal));
        }

        internal List<JsonElement> Events(string kind) => ReadEvents(_conduct.CurrentPath, "eventKind", kind);
        internal List<JsonElement> Escalations() => ReadEvents(_timeline.EventFilePath(Goal.Id), "eventType", "GoalEscalated");
        public void Dispose() => Directory.Delete(_root, recursive: true);

        private sealed class FixtureClock(DependencyFixture fixture) : IClock
        {
            public DateTimeOffset UtcNow => fixture.Now;
        }
    }

    private static List<JsonElement> ReadEvents(string path, string key, string value)
    {
        if (!File.Exists(path)) return [];
        var events = new List<JsonElement>();
        foreach (var line in File.ReadAllLines(path))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.GetProperty(key).GetString() == value)
                events.Add(document.RootElement.Clone());
        }
        return events;
    }
}
