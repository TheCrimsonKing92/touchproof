using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using AdmissionKind = Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop.SoloAcceptanceAdmissionKind;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsParallelLandingAcceptanceEscalationDecisionTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Conservative;
    private const string Scope = "src/acceptance.cs";

    [Xunit.Theory]
    [Xunit.InlineData(true, null)]
    [Xunit.InlineData(false, null)]
    [Xunit.InlineData(true, ConductorEscalationKind.BackgroundAcceptanceFailed)]
    [Xunit.InlineData(false, ConductorEscalationKind.BackgroundAcceptanceFailed)]
    public void EscalateOverloads_RetainSuppliedDecisionReasonAndKind(
        bool useCandidate, ConductorEscalationKind? kind)
    {
        var (_, goal) = SimpleGoal();
        var driver = MakeDriver();
        const string reason = "  Supplied reason: Mixed Case  ";
        var supplied = new PolicyDecisionRecord("caller-stage", "Escalate", 42, "caller-evidence", reason, []);

        var result = useCandidate
            ? driver.EscalateParallelLandingAcceptance(Candidate(goal), Policy, reason, supplied, kind)
            : driver.EscalateParallelLandingAcceptance(goal, Policy, reason, supplied, kind);

        var escalated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        Assert.Same(supplied, escalated.Decision);
        Assert.Equal(reason, escalated.Reason);
        Assert.Equal(kind, escalated.Kind);
        Assert.Equal(GoalLifecycleState.Verified, escalated.State);
    }

    [Xunit.Fact]
    public void CompleteRun_GateEngineFaultAtCap_RecordsRetryEvidence()
    {
        var (_, goal) = SimpleGoal();
        var candidate = Candidate(goal);
        var fault = AcceptanceGateEngineException.Capture(new InvalidOperationException("test fault"), new(null, null));
        var run = ConductorParallelAcceptanceRunResult.Fault(candidate, fault);
        var attempt = FailedAttempt(goal, retryCount: ConductorBatchLoop.ParallelAcceptanceTransientFailureCap);

        var result = ConductorBatchLoop.CompleteParallelAcceptanceRun(MakeDriver(), Policy, run, attempt, out _);

        var facts = AssertDecision(result, 1, "gate-engine-fault-retry-cap-reached");
        Assert.Equal(attempt.AttemptId, facts.AttemptId);
        Assert.Equal(attempt.TransientFailureCount, facts.RetryCount);
        Assert.Equal(ConductorBatchLoop.ParallelAcceptanceTransientFailureCap, facts.RetryCap);
    }

    [Xunit.Fact]
    public void TerminalAttempt_Failed_RecordsActualOutcome()
    {
        var (_, goal) = SimpleGoal();
        var attempt = FailedAttempt(goal);

        var result = ConductorBatchLoop.ParallelAcceptanceTerminal(MakeDriver(), Candidate(goal), Policy, attempt);

        var facts = AssertDecision(result, 4, "terminal-attempt-outcome");
        Assert.Equal(attempt.Outcome.ToString(), facts.AttemptOutcome);
    }

    [Xunit.Fact]
    public void WorkspaceProbeFault_AtCap_RecordsRetryEvidence()
    {
        var (_, goal) = SimpleGoal();
        var attempt = FailedAttempt(goal, retryCount: ConductorBatchLoop.ParallelAcceptanceTransientFailureCap);

        var result = ParallelAcceptanceFaultCompletion.WorkspaceProbe(
            MakeDriver(), Candidate(goal), Policy, attempt, "probe timed out");

        var facts = AssertDecision(result, 10, "workspace-probe-timeout-retry-cap-reached");
        Assert.Equal(attempt.TransientFailureCount, facts.RetryCount);
        Assert.Equal(ConductorBatchLoop.ParallelAcceptanceTransientFailureCap, facts.RetryCap);
    }

    [Xunit.Fact]
    public void CompleteRun_ThirdStaleResult_RecordsConsecutiveCountAndCap()
    {
        var (kernel, goal) = SimpleGoal();
        PassVerification(kernel, goal, goal.Tasks.Single());
        var candidate = Candidate(goal);
        var run = ConductorParallelAcceptanceRunResult.Fault(
            candidate, new AcceptanceExecutionIdentityChangedException("main moved", isChangedIdentity: true));
        var driver = MakeDriver();

        for (var count = 1; count <= 2; count++)
        {
            var priorAttempt = FailedAttempt(goal, $"stale-{count}");
            driver.BeginTick(kernel, count);
            ConductorBatchLoop.ReconcileParallelAcceptanceTerminalState(kernel, goal, run, priorAttempt);
            var held = ConductorBatchLoop.CompleteParallelAcceptanceRun(driver, Policy, run, priorAttempt, out _);
            Assert.IsType<ConductorAdvanceOutcome.Held>(held.Outcome);
        }

        var attempt = FailedAttempt(goal, "stale-3");
        driver.BeginTick(kernel, 3);
        ConductorBatchLoop.ReconcileParallelAcceptanceTerminalState(kernel, goal, run, attempt);
        var result = ConductorBatchLoop.CompleteParallelAcceptanceRun(driver, Policy, run, attempt, out _);

        var facts = AssertDecision(result, 6, "identity-stale-regate-cap-exceeded");
        Assert.Equal(attempt.AttemptId, facts.AttemptId);
        Assert.Equal(3, facts.RetryCount);
        Assert.Equal(2, facts.RetryCap);
    }

    [Xunit.Fact]
    public void SoloAdmission_InvalidSlotSettings_RecordsSlotSettingsDecision()
    {
        var (_, goal) = SimpleGoal();

        var result = ConductorBatchLoop.ApplySoloAcceptanceHold(
            new(AdmissionKind.SlotSettings, Reason: "invalid slot settings"), MakeDriver(), goal, Policy, []);

        AssertDecision(Assert.IsType<ParallelLandingOutcome>(result).Result, 7, "invalid-acceptance-slot-settings");
    }

    [Xunit.Fact]
    public void SoloAdmission_UnsatisfiedVerificationGate_ForwardsDecisionThroughWrapper()
    {
        var (_, goal) = SimpleGoal();

        var result = ConductorBatchLoop.ApplySoloAcceptanceHold(
            new(AdmissionKind.VerificationGate, Reason: "verification gate unsatisfied"), MakeDriver(), goal, Policy, []);

        var facts = AssertDecision(
            Assert.IsType<ParallelLandingOutcome>(result).Result, 8, "verification-gate-unsatisfied");
        Assert.Equal("solo", facts.AdmissionPath);
    }

    [Xunit.Fact]
    public void ReconcileAdmission_UnsatisfiedVerificationGate_PersistsDecision()
    {
        using var paths = new ConductorVerbStartTests.Fixture();
        var (kernel, goal, _) = SeedInconsistentVerifiedGoalWithHealthyNeighbor();
        Assert.True(AcceptancePrecheck.HasCompletedPassedVerificationForAllTasks(goal));
        Assert.False(kernel.BuildVerificationGate(goal.Id).IsSatisfied);
        var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
            Path.Combine(paths.Workspace.OrchestratorDirectory, "acceptance-attempts"),
            TrunkBranchName.Default,
            launchOwnedProcess: _ => throw new InvalidOperationException("seed terminal attempt"));
        var terminal = coordinator.Evaluate(Candidate(goal), Policy, PassingRun);
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, terminal.Kind);
        Assert.Equal(terminal.Attempt.AttemptId,
            Assert.Single(coordinator.GetUnreconciledAttempts([goal.Id.Value])).AttemptId);
        var driver = MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            dispatchAndStart: _ => DispatchStartOutcome.Started(),
            runAcceptanceWithSlot: (_, _) => throw new InvalidOperationException("Unexpected acceptance run."),
            parallelAcceptanceAttemptCoordinator: coordinator);

        var summary = new ConductorBatchLoop().Run(
            kernel, driver, Policy, paths.Workspace.ConductorStopFilePath, maxIterations: 1);

        Assert.Equal(1, summary.Escalated);
        var tickOutcome = Assert.Single(kernel.GetGoal(goal.Id).Timeline
            .Where(item => item.Kind == ProgressKind.GoalPolicyDecision && item.TickOutcome?.OutcomeKind == "Escalated"))
            .TickOutcome!;
        var decision = Assert.IsType<PolicyDecisionRecord>(tickOutcome.Decision);
        Assert.Equal(ParallelLandingAcceptanceEscalationPolicy.StageName, decision.Stage);
        Assert.Equal(8, decision.Rung);
        Assert.Equal("verification-gate-unsatisfied", decision.DiscriminatingEvidence);
        Assert.Contains(new PolicyDecisionFact("admissionPath", "reconciliation"), decision.Facts);
    }

    private static ParallelLandingAcceptanceEscalationFacts AssertDecision(
        ConductorAdvanceResult result, int rung, string evidence)
    {
        var escalated = Assert.IsType<ConductorAdvanceOutcome.Escalated>(result.Outcome);
        var decision = Assert.IsType<PolicyDecisionRecord>(escalated.Decision);
        Assert.Equal(ParallelLandingAcceptanceEscalationPolicy.StageName, decision.Stage);
        Assert.Equal(rung, decision.Rung);
        Assert.Equal(evidence, decision.DiscriminatingEvidence);
        Assert.Equal(escalated.Reason, decision.Reason);
        var facts = ParallelLandingAcceptanceEscalationFacts.FromRecordedFacts(decision.Facts);
        Assert.Equal(escalated.Kind, facts.EscalationKind);
        return facts;
    }

    private static ConductorParallelAcceptanceCandidate Candidate(Goal goal) =>
        ConductorParallelAcceptanceCandidate.Create(goal, 0, [Scope], "branch", "main");

    private static ConductorParallelAcceptanceAttempt FailedAttempt(Goal goal, string id = "attempt", int retryCount = 0) =>
        new(id, goal.Id.Value, goal.Id.Value[..8], 0, "branch", "main",
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1,
            ConductorParallelAcceptanceAttemptOutcome.Failed, "stdout", "stderr", "exit", "heartbeat",
            "result", "metadata", TransientFailureCount: retryCount);
}
