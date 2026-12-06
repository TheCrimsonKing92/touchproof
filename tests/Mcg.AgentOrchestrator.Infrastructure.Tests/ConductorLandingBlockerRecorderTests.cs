using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// Parallel-safe: all state is owned by the individual test kernel.
public sealed class ConductorLandingBlockerRecorderTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [Fact]
    public void ReconcilerWait_ReplaysPersistedClock_AndStartsNewClockForNextDependency()
    {
        var original = new AgentOrchestratorKernel();
        var first = original.CreateGoal("first dependency").Id;
        var second = original.CreateGoal("second dependency").Id;
        var id = original.CreateGoal("verified dependent").Id;
        var snapshot = original.ExportSnapshot();
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id == id.Value
                ? goal with { Status = GoalStatus.Verified, DependsOn = [first.Value, second.Value] }
                : goal).ToArray()
        });
        HashSet<GoalId> changed = [];
        var kind = $"dependency:{first.Value}/dependency-wait";

        Evaluate(Start);

        var blocker = new GoalLandingBlocker(kind, $"waiting on dependency {first.Value[..8]}",
            $"{kind}:{first.Value}", Start, "conductor", "next-tick");
        Assert.Equal(blocker, kernel.GetGoal(id).LandingBlocker);
        Assert.Equal(id, Assert.Single(changed));
        kernel = AgentOrchestratorKernel.FromSnapshot(kernel.ExportSnapshot());
        changed.Clear();
        var restarted = kernel.GetGoal(id);
        ConductorLandingBlockerRecorder.Observe(kernel, restarted, TypedHold("criterion-evidence-hold"),
            Start.AddHours(1), changed);
        ConductorLandingBlockerRecorder.Observe(kernel, restarted,
            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "advance"), Start.AddHours(1), changed);
        Evaluate(Start.AddHours(1));
        Assert.Equal(blocker, restarted.LandingBlocker);
        Assert.Empty(changed);

        kernel.MarkKnownCompletedDependencyGoals([first]);
        Evaluate(Start.AddHours(2));

        Assert.Equal(id, Assert.Single(changed));
        var replacement = Assert.IsType<GoalLandingBlocker>(restarted.LandingBlocker);
        Assert.Equal($"dependency:{second.Value}/dependency-wait", replacement.Kind);
        Assert.Equal(Start.AddHours(2), replacement.Since);

        void Evaluate(DateTimeOffset now) => ConductorDependencyEdgeReconciler.Evaluate(
            kernel.GetGoal(id), [], [], kernel, out _, new HashSet<string>(), changed, now);
    }

    [Fact]
    public void ReconcilerWait_VerifiedDependent_RecordsDependencyWaitBlocker()
    {
        var original = new AgentOrchestratorKernel();
        var dependency = original.CreateGoal("active dependency");
        var dependentId = original.CreateGoal("verified dependent").Id;
        var snapshot = original.ExportSnapshot();
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id == dependentId.Value
                ? goal with { Status = GoalStatus.Verified, DependsOn = [dependency.Id.Value] }
                : goal).ToArray()
        });
        var goal = kernel.GetGoal(dependentId);
        goal.ObserveLandingBlocker(new("untyped/None", "old hold", "old", Start.AddHours(-1), "unmapped", "unmapped"));
        HashSet<GoalId> changed = [];

        var reason = ConductorDependencyEdgeReconciler.Evaluate(goal, [], [], kernel, out var requiresPerson,
            new HashSet<string>(), changed, observedAt: Start);

        Assert.Equal($"waiting on dependency {dependency.Id.Value[..8]}", reason);
        Assert.False(requiresPerson);
        var blocker = Assert.IsType<GoalLandingBlocker>(goal.LandingBlocker);
        Assert.Equal($"dependency:{dependency.Id.Value}/dependency-wait", blocker.Kind);
        Assert.Equal(reason, blocker.Detail);
        Assert.Equal(Start, blocker.Since);
        Assert.Equal(dependentId, Assert.Single(changed));

        changed.Clear();
        Assert.Null(ConductorDependencyEdgeReconciler.Evaluate(goal, [dependency.Id.Value], [], kernel,
            out _, new HashSet<string>(), changed, observedAt: Start.AddMinutes(1)));
        Assert.Null(goal.LandingBlocker);
        Assert.Equal(dependentId, Assert.Single(changed));
    }

    [Fact]
    public void LandingSideWait_UsesPersistedClockAtDeadline()
    {
        var original = new AgentOrchestratorKernel();
        var dependency = original.CreateGoal("active dependency").Id;
        var dependent = original.CreateGoal("verified dependent").Id;
        var snapshot = original.ExportSnapshot();
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal.Id == dependent.Value
                ? goal with { Status = GoalStatus.Verified, DependsOn = [dependency.Value] }
                : goal).ToArray()
        });
        kernel.GetGoal(dependency).ObserveLandingBlocker(
            new("landing/review", "proof missing", "review", Start, "operator", "review"));
        var goal = kernel.GetGoal(dependent);
        ConductorDependencyEdgeReconciler.Evaluate(goal, [], [], kernel, out _, new HashSet<string>(), [],
            observedAt: Start);
        var wait = Assert.IsType<GoalLandingBlocker>(goal.LandingBlocker);
        Assert.Equal(Start, wait.Since);

        var deadline = Start.AddHours(24);
        var beforeDeadline = ConductorDependencyHoldEvaluator.Evaluate(goal, [], [], kernel,
            out var requiredBeforeDeadline, observedAt: deadline.AddTicks(-1));
        Assert.Equal($"waiting on dependency {dependency.Value[..8]}", beforeDeadline);
        Assert.False(requiredBeforeDeadline);

        var atDeadline = ConductorDependencyHoldEvaluator.Evaluate(goal, [], [], kernel,
            out var requiredAtDeadline, observedAt: deadline);
        Assert.True(requiredAtDeadline);
        Assert.Equal($"dependency escalated: {dependency.Value[..8]} dependency-wait-aged-out after 24h; " +
            $"dependency={dependency.Value}; blocker=landing/review: proof missing", atDeadline);
        Assert.Equal(wait, goal.LandingBlocker);

        Assert.Null(ConductorDependencyHoldEvaluator.Evaluate(goal, [dependency.Value], [], kernel,
            out var requiredAfterLanding, observedAt: deadline));
        Assert.False(requiredAfterLanding);
    }

    [Fact]
    public void Observe_EscalatedPostPassLanding_PreservesFullReasonAndSinceUntilExecution()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("post-pass landing blocker");
        HashSet<GoalId> changed = [];
        const string reason = "acceptance passed at 62f41de0; landing held\r\ngate test obligation: selector-not-found";
        var outcome = new ConductorAdvanceOutcome.Escalated(GoalLifecycleState.Verified, reason)
        {
            Decision = new PolicyDecisionRecord("landing", "escalate", 2, "acceptance-not-accepted", reason, [])
        };

        ConductorLandingBlockerRecorder.Observe(kernel, goal, outcome, Start, changed);

        Assert.Equal(new GoalLandingBlocker("landing/landing-held-after-pass", reason,
            "landing/landing-held-after-pass:62f41de0", Start, "unmapped", "unmapped"), goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
        changed.Clear();
        ConductorLandingBlockerRecorder.Observe(kernel, goal, outcome, Start.AddMinutes(10), changed);
        Assert.Empty(changed);
        Assert.Equal(Start, goal.LandingBlocker!.Since);

        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "landed"), Start.AddMinutes(20), changed);
        Assert.Null(goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
    }

    [Theory]
    [InlineData("no passed acceptance outcome for candidate 62f41de0", "landing", "acceptance-not-accepted", GoalLifecycleState.Verified)]
    [InlineData("acceptance passed at 62f41de0", "other", "acceptance-not-accepted", GoalLifecycleState.Verified)]
    [InlineData("acceptance passed at 62f41de0", "landing", "other", GoalLifecycleState.Verified)]
    [InlineData("acceptance passed at 62f41de0", "landing", "acceptance-not-accepted", GoalLifecycleState.WorkspaceReady)]
    public void Observe_UnrelatedEscalation_ClearsBlocker(string reason, string stage, string evidence, GoalLifecycleState state)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("unrelated escalation");
        ConductorLandingBlockerRecorder.Observe(kernel, goal, TypedHold("criterion-evidence-hold"), Start, []);
        Assert.NotNull(goal.LandingBlocker);
        HashSet<GoalId> changed = [];

        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Escalated(state, reason)
            {
                Decision = new PolicyDecisionRecord(stage, "escalate", 2, evidence, reason, [])
            }, Start.AddMinutes(1), changed);

        Assert.Null(goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
    }

    [Fact]
    public void Observe_TypedHold_PreservesSinceWithoutRepeatedWritesAndClearsOnExecution()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("record landing blocker");
        HashSet<GoalId> changed = [];
        var held = TypedHold("evidence-mutation-lease-hold") with
        {
            Reason = "lease\r\nunavailable", StableIdentity = "lease-1"
        };

        ConductorLandingBlockerRecorder.Observe(kernel, goal, held, Start, changed);

        Assert.Equal(new GoalLandingBlocker("verified-admission/evidence-mutation-lease-hold",
            "lease  unavailable", "verified-admission/evidence-mutation-lease-hold:lease-1",
            Start, "conductor", "next-tick"), goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
        changed.Clear();

        ConductorLandingBlockerRecorder.Observe(kernel, goal, held, Start.AddMinutes(10), changed);
        Assert.Equal(Start, goal.LandingBlocker!.Since);
        Assert.Empty(changed);

        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "landed"),
            Start.AddMinutes(11), changed);
        Assert.Null(goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
    }

    [Fact]
    public void Observe_UntypedQueueHold_RecordsConductorNextTick()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("queue blocker");
        HashSet<GoalId> changed = [];
        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, "queue")
                { Owner = ConductorHoldOwner.AcceptanceQueue }, Start, changed);

        Assert.Equal(new GoalLandingBlocker("untyped/AcceptanceQueue", "queue",
            "untyped/AcceptanceQueue:", Start, "conductor", "next-tick"), goal.LandingBlocker);
        Assert.Equal(goal.Id, Assert.Single(changed));
    }

    [Fact]
    public void Observe_IneligibleOrMissingGoal_LeavesRecordAndChangedSetEmpty()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("negative controls");
        Assert.NotEqual(GoalStatus.Verified, goal.Status);
        HashSet<GoalId> changed = [];
        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.WorkspaceReady, "advanced"), Start, changed);
        Assert.Null(goal.LandingBlocker);
        Assert.Empty(changed);
        ConductorLandingBlockerRecorder.Observe(kernel, goal,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.WorkspaceReady, "unrelated"), Start, changed);
        Assert.Null(goal.LandingBlocker);
        Assert.Empty(changed);

        var absent = new AgentOrchestratorKernel().CreateGoal("absent");
        Assert.Null(Record.Exception(() => ConductorLandingBlockerRecorder.Observe(
            kernel, absent, TypedHold("criterion-evidence-hold"), Start, changed)));
        Assert.Null(absent.LandingBlocker);
        Assert.Empty(changed);
    }

    [Theory]
    [InlineData("criterion-evidence-hold", "evidence-owner", "criterion-evidence-record")]
    [InlineData("acceptance-apparatus-hold", "operator", "acceptance-retry")]
    [InlineData("environmental-apparatus-hold", "operator", "acceptance-retry")]
    [InlineData("replacement-evidence-mutation-lease", "conductor", "next-tick")]
    [InlineData("acceptance-width-admission", "conductor", "next-tick")]
    [InlineData("gate-start-infrastructure-deferred", "conductor", "next-tick")]
    [InlineData("gate-start-build-slots-busy", "conductor", "next-tick")]
    [InlineData("gate-start-build-lock-blocked", "conductor", "next-tick")]
    [InlineData("attempt-running-in-background", "conductor", "gate-reconciliation")]
    [InlineData("gate-start-attempt-cancelled", "unmapped", "unmapped")]
    [InlineData("Criterion-evidence-hold", "unmapped", "unmapped")]
    public void Observe_DecisionEvidence_MapsOnlyExactListedActions(string evidence, string actor, string verb)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("mapping");
        ConductorLandingBlockerRecorder.Observe(kernel, goal, TypedHold(evidence), Start, []);
        Assert.Equal(actor, goal.LandingBlocker!.NextActor);
        Assert.Equal(verb, goal.LandingBlocker.NextVerb);
    }

    [Fact]
    public void Observe_StaleGoalInstance_MutatesAndReadsStatusFromKernelGoal()
    {
        var original = new AgentOrchestratorKernel();
        var stale = original.CreateGoal("authoritative status");
        var snapshot = original.ExportSnapshot();
        var kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [snapshot.Goals.Single() with { Status = GoalStatus.Verified }]
        });
        HashSet<GoalId> changed = [];
        ConductorLandingBlockerRecorder.Observe(kernel, stale,
            new ConductorAdvanceOutcome.Held(GoalLifecycleState.WorkspaceReady, "held"), Start, changed);
        Assert.NotNull(kernel.GetGoal(stale.Id).LandingBlocker);
        Assert.Null(stale.LandingBlocker);
        Assert.Equal(stale.Id, Assert.Single(changed));
    }

    [Fact]
    public void ObserveLandingBlocker_DetailOrIdentityChanges_UsesContinuityContract()
    {
        var goal = new AgentOrchestratorKernel().CreateGoal("continuity");
        var first = new GoalLandingBlocker("kind", "detail", "identity", Start, "actor", "verb");
        Assert.True(goal.ObserveLandingBlocker(first));
        Assert.True(goal.ObserveLandingBlocker(first with { Detail = "new detail", Since = Start.AddMinutes(1) }));
        Assert.Equal(Start, goal.LandingBlocker!.Since);
        Assert.False(goal.ObserveLandingBlocker(goal.LandingBlocker with
            { NextActor = "new actor", NextVerb = "new verb", Since = Start.AddMinutes(2) }));
        Assert.Equal("new actor", goal.LandingBlocker.NextActor);
        Assert.Equal("new verb", goal.LandingBlocker.NextVerb);
        Assert.Equal(Start, goal.LandingBlocker.Since);
        Assert.True(goal.ObserveLandingBlocker(first with { Identity = "Identity", Since = Start.AddMinutes(3) }));
        Assert.Equal(Start.AddMinutes(3), goal.LandingBlocker.Since);
        Assert.True(goal.ObserveLandingBlocker(first with { Kind = "Kind", Since = Start.AddMinutes(4) }));
        Assert.Equal(Start.AddMinutes(4), goal.LandingBlocker.Since);
        Assert.True(goal.ClearLandingBlocker());
        Assert.False(goal.ClearLandingBlocker());
    }

    private static ConductorAdvanceOutcome.Held TypedHold(string evidence) =>
        new(GoalLifecycleState.Verified, "held")
        {
            Decision = new PolicyDecisionRecord("verified-admission", "hold", 4, evidence, "held", [])
        };
}
