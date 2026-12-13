using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static AttributedFailureDeveloperRouteTests;

// Parallel-safe: the kernel, snapshot database, and gate callback belong to this test.
public sealed class RecordedCohortAttributionFailureOrdinaryRoutingTests
{
    private const string Check = "Tests.Fails";
    private const string OrdinaryEvidence = "Tests.Fails reproduced on the candidate.";
    private const string CohortEvidence = "cohort-attribution=combined-red cohort-partition=partition-1 reproduced=Tests.Fails";

    [Fact]
    public async Task RecordedFailure_ProducesTheOrdinarySnapshotDecision()
    {
        using var directory = new DecisionSnapshotTestDirectory();
        var stateDirectory = Directory.CreateDirectory(Path.Combine(directory.Path, "copy")).FullName;
        var dbPath = Path.Combine(stateDirectory, "state.db");
        var (kernel, ordinary, historical) = CreateGoals();

        StateDbMigrations.EnsureUpToDate(dbPath);
        await new SqliteOrchestratorStateRepository(dbPath).SaveAsync(kernel);
        var output = Path.Combine(directory.Path, "snapshot.json");
        await DecisionSnapshotWriter.WriteAsync(stateDirectory, output, new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));
        var snapshot = DecisionSnapshot.Read(output);
        var ordinarySnapshot = ReadCandidateDecision(snapshot, ordinary);
        var historicalSnapshot = ReadCandidateDecision(snapshot, historical);
        Assert.Equal(ordinarySnapshot.DeclineReason, historicalSnapshot.DeclineReason);
        Assert.Equal(ordinarySnapshot.Status, historicalSnapshot.Status);
        Assert.Equal(ordinarySnapshot.HoldState, historicalSnapshot.HoldState);
        Assert.Empty(ordinarySnapshot.DispatchReadyTaskIds);
        Assert.Equal(ordinarySnapshot.DispatchReadyTaskIds, historicalSnapshot.DispatchReadyTaskIds);
    }

    [Fact]
    public void RecordedFailure_EntersTheOrdinaryLandingGateAndFailureRoute()
    {
        var (kernel, ordinary, historical) = CreateGoals();
        var gateInputs = new List<(GoalId Goal, string Evidence)>();
        var driver = ConductorDriverTests.MakeDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            resolveAcceptanceHeads: _ => (Candidate, Main),
            runAcceptanceSummary: goal =>
            {
                var recorded = Assert.IsType<AcceptanceFailureSummary>(goal.LatestAcceptanceFailure);
                gateInputs.Add((goal.Id, Assert.Single(recorded.CheckAttributions!).Evidence));
                return new(false, [], FailureDetail: "Fixture gate reproduced the failing check.",
                    FailedChecks: [Check], BranchHeadSha: Candidate, MainHeadSha: Main);
            });
        driver.CohortAttributionRevisionReader = _ => new(Candidate, Main);
        driver.BeginTick(kernel, 1);

        var ordinaryResult = Assert.IsType<ConductorAdvanceOutcome.Escalated>(
            driver.AdvanceOnce(ordinary, ConductorAutonomyPolicy.Permissive).Outcome);
        var historicalResult = Assert.IsType<ConductorAdvanceOutcome.Escalated>(
            driver.AdvanceOnce(historical, ConductorAutonomyPolicy.Permissive).Outcome);

        Assert.Equal(new[] { (ordinary.Id, OrdinaryEvidence), (historical.Id, CohortEvidence) }, gateInputs);
        Assert.Equal(ConductorEscalationKind.AcceptanceVerificationFailed, ordinaryResult.Kind);
        Assert.Equal(ordinaryResult.Kind, historicalResult.Kind);
        Assert.Equal(ordinaryResult.State, historicalResult.State);
        Assert.Equal(ordinaryResult.Reason, historicalResult.Reason);
        var ordinaryDecision = Assert.IsType<PolicyDecisionRecord>(ordinaryResult.Decision);
        var historicalDecision = Assert.IsType<PolicyDecisionRecord>(historicalResult.Decision);
        Assert.Equal(ordinaryDecision.Stage, historicalDecision.Stage);
        Assert.Equal(ordinaryDecision.Action, historicalDecision.Action);
        Assert.Equal(ordinaryDecision.DiscriminatingEvidence, historicalDecision.DiscriminatingEvidence);
        Assert.Equal(ordinary.Status, historical.Status);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Ordinary, Goal Historical) CreateGoals()
    {
        var kernel = new AgentOrchestratorKernel();
        var ordinary = CompletedGoal(kernel);
        var historical = CompletedGoal(kernel);
        kernel.RecordAcceptanceFailure(ordinary.Id, [Check], Candidate, Main,
            [new(Check, AcceptanceFailureOrigin.Introduced, OrdinaryEvidence)]);
        kernel.RecordAcceptanceFailure(historical.Id, [Check], Candidate, Main,
            [new(Check, AcceptanceFailureOrigin.Introduced, CohortEvidence)]);
        Assert.Equal(GoalStatus.Verified, ordinary.Status);
        Assert.Equal(GoalStatus.Verified, historical.Status);
        return (kernel, ordinary, historical);
    }

    private static DecisionSnapshotDecision ReadCandidateDecision(DecisionSnapshot snapshot, Goal goal)
    {
        var row = Assert.Single(snapshot.Goals, entry => entry.GoalId == goal.Id.Value);
        Assert.Null(row.Exception);
        var decision = Assert.IsType<DecisionSnapshotDecision>(row.Decision);
        Assert.Equal(DecisionSnapshotDecision.CandidateBuilt, decision.GateOutcome);
        Assert.True(decision.CountsAsPassed[goal.Tasks.Single().Id.Value]);
        return decision;
    }
}
