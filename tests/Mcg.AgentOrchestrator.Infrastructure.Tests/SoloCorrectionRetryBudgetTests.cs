using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

// Parallel-safe: in-memory goals and unique temporary TRX files.
public sealed class SoloCorrectionRetryBudgetTests
{
    [Fact]
    public void CappedFirstSignature_DifferentSignatureStillRoutes()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.Correct("Tests.First", "second-candidate");
        fixture.Correct("Tests.First", "third-candidate");
        fixture.Record();
        fixture.Trx("Tests.Second");
        Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Route().Outcome);
        Assert.Equal(3, fixture.Routes.Count);
        Assert.Equal(3, fixture.RetryCalls);
        Assert.Equal(3, fixture.Goal.AutomaticAcceptanceRetryCount);
        Assert.Empty(fixture.Holds);
    }

    [Fact]
    public void CappedSignature_RepeatAcrossCandidatesHoldsWithoutChargingRetry()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.Correct("Tests.First", "second-candidate");
        fixture.Correct("Tests.First", "third-candidate");
        fixture.Restart();
        fixture.Record();
        fixture.Trx("Tests.First");
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Route().Outcome);
        Assert.Equal(SoloHoldReasons.RetryCap, held.Decision?.DiscriminatingEvidence);
        Assert.Contains("owner: operator", held.Reason);
        Assert.Equal(2, fixture.Routes.Count);
        Assert.Equal(2, fixture.RetryCalls);
        Assert.Equal(2, fixture.Goal.AutomaticAcceptanceRetryCount);
        Assert.Single(fixture.Holds);
    }

    [Fact]
    public void OverallCeiling_HoldsNewSignatureWithOperatorAndEvidence()
    {
        using var fixture = new SoloCorrectionTestFixture();
        for (var i = 0; i < 4; i++) fixture.Correct($"Tests.Failure{i}", $"candidate-{i}");
        fixture.Record();
        fixture.Trx("Tests.Unseen");
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Route().Outcome);
        Assert.Equal(SoloHoldReasons.CorrectionCeiling, held.Decision?.DiscriminatingEvidence);
        Assert.Contains("owner: operator", held.Reason);
        Assert.Contains("attempt=attempt", held.Reason);
        Assert.Contains("evidence=absent", held.Reason);
        Assert.Equal(4, fixture.Routes.Count);
        Assert.Equal(4, fixture.RetryCalls);
        Assert.Equal(4, fixture.Goal.AutomaticAcceptanceRetryCount);
        Assert.Single(fixture.Holds);
    }

    [Fact]
    public void OverallCeiling_VerifiedStoredStatus_HoldReportsResolvedLifecycleState()
    {
        using var fixture = new SoloCorrectionTestFixture();
        var held = fixture.ReachVerifiedCeiling();

        Assert.True(SoloAcceptanceCorrectionHold.IsHeld(fixture.Goal));
        var projected = GoalLifecycle.ResolveState(fixture.Goal);
        Assert.Equal(GoalLifecycleState.Verified, projected);
        Assert.Equal(projected, held.State);
        Assert.Equal(projected, Assert.Single(fixture.Holds).State);
    }

    [Fact]
    public void OverallCeiling_VerifiedHold_AcceptanceRetryClearsFailureWithoutWorkerRound()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.ReachVerifiedCeiling();
        var goal = fixture.Goal;
        var tasksBefore = goal.Tasks.Select(task => (task.Id, task.Status, task.LastDispatch)).ToArray();
        var workerEventsBefore = goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray();
        Assert.NotNull(goal.LatestAcceptanceFailure);
        Assert.Equal(4, goal.AutomaticAcceptanceRetryCount);
        fixture.AllowRoute = false;

        const string reason = "operator reviewed the solo correction evidence";
        fixture.Kernel.ValidateAcceptanceGateRetry(goal.Id, reason);
        fixture.Kernel.RetryAcceptanceGate(goal.Id, reason);

        Assert.Null(goal.LatestAcceptanceFailure);
        Assert.Null(goal.RetainedAcceptanceFailure);
        Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Equal(tasksBefore, goal.Tasks.Select(task => (task.Id, task.Status, task.LastDispatch)).ToArray());
        Assert.Equal(workerEventsBefore, goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray());
        Assert.Equal(4, fixture.Routes.Count);
        Assert.Equal(4, fixture.RetryCalls);
    }

    [Fact]
    public void VerifiedReceiptOnlyHold_AcceptsAcceptanceRetry()
    {
        using var fixture = new SoloCorrectionTestFixture();
        var goal = fixture.Goal;
        fixture.Kernel.RecordAcceptanceFailure(goal.Id, ["solo tests"], soloFailureReceipt: fixture.StaleReceipt());
        var failure = Assert.IsType<AcceptanceFailureSummary>(goal.LatestAcceptanceFailure);
        Assert.Null(failure.AttemptId);
        Assert.NotNull(failure.SoloFailureReceipt);

        Assert.True(SoloAcceptanceCorrectionHold.IsHeld(goal));
        fixture.Kernel.ValidateAcceptanceGateRetry(goal.Id, "operator reviewed the solo receipt");
    }

    [Fact]
    public void OverallCeiling_NextActionNamesReopenRegateAndAcceptanceRetry()
    {
        using var fixture = new SoloCorrectionTestFixture();
        var held = fixture.ReachVerifiedCeiling();

        Assert.Contains("next action: run adjudicate --goal <goal-prefix> <task-number> " +
            "reopen-regate --text-file <note> --evidence <reference>", held.Reason);
        Assert.Contains("acceptance-retry <goal-prefix> <reason> --confirm-acceptance-retry", held.Reason);
    }

    [Fact]
    public void SignatureUsesWholeSortedSetIncludingTheoryCommas()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.Record();
        fixture.Trx("Tests.Theory(a: 1, b: 2)", "Tests.Other");
        fixture.Route();
        fixture.CompleteCorrection("second");
        fixture.Record();
        fixture.Trx("Tests.Other", "Tests.Theory(a: 1, b: 2)");
        fixture.Route();
        fixture.CompleteCorrection("third");
        fixture.Record();
        fixture.Trx("Tests.Theory(a: 1, b: 2)", "Tests.Other");
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Route().Outcome);
        Assert.Equal(SoloHoldReasons.RetryCap, held.Decision?.DiscriminatingEvidence);
        Assert.Equal(2, fixture.Routes.Count);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void OperatorRegate_AfterCapOrCeiling_RestoresCorrectionBudget(int priorCount)
    {
        using var fixture = new SoloCorrectionTestFixture();
        for (var i = 0; i < priorCount; i++)
            fixture.Correct(priorCount == 2 ? "Tests.First" : $"Tests.Failure{i}", $"candidate-{i}");
        fixture.Record();
        fixture.Trx(priorCount == 2 ? "Tests.First" : "Tests.Unseen");
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Route().Outcome);
        Assert.Equal(priorCount == 2 ? SoloHoldReasons.RetryCap : SoloHoldReasons.CorrectionCeiling,
            held.Decision?.DiscriminatingEvidence);

        fixture.Kernel.RetryAcceptanceGate(fixture.Goal.Id, "operator reviewed the evidence");
        fixture.Restart();
        Assert.Equal(0, fixture.Goal.AutomaticAcceptanceRetryCount);
        fixture.Record();
        fixture.Trx("Tests.First");
        Assert.IsType<ConductorAdvanceOutcome.Executed>(fixture.Route().Outcome);
        Assert.Equal(priorCount + 1, fixture.Routes.Count);
        Assert.Equal(1, fixture.Goal.AutomaticAcceptanceRetryCount);
    }
}
