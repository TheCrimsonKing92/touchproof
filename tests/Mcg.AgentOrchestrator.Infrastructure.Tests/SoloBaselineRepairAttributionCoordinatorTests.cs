using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;

public sealed class SoloBaselineRepairAttributionCoordinatorTests
{
    private static readonly ConductorAutonomyPolicy Policy = ConductorAutonomyPolicy.Permissive;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owning_tick_persists_verifier_deferral_and_unresolved_evidence(bool unresolved)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var (goal, finding, context) = await SoloRepairWorkflowTests.RecordUnmovedPairFailure(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var pair = new SoloRepairAttributionPair(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            Finding = finding, UnresolvedAttributionRequests = unresolved ? [finding.Request!] : []
        };
        var coordinator = SoloRepairWorkflowTests.UnmovedPairCoordinator(fixture, workspace, verifier, context, (_, _) =>
        {
            if (!unresolved) throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
            return AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);
        });
        var result = Assert.IsType<ConductorAdvanceResult>(
            coordinator.TryAdvance(goal, goal.Id.Value[..8], Policy, pass: Guid.NewGuid()));

        SoloRepairWorkflowTests.AssertHold(result,
            unresolved ? SoloHoldReasons.RepairEvidenceRequired : SoloHoldReasons.RepairPending,
            unresolved ? "operator" : "conductor");
        var row = SoloBaselineRepairTransitions.ReadAttribution(store, pair);
        Assert.Equal(unresolved ? State.ProofUnresolved : State.AttributionWaiting, row.State);
        Assert.NotNull(row.FirstWaitAt);
    }

    [Fact]
    public async Task Expired_pair_holds_goal_walk_and_all_coordinator_admission_surfaces()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var (goal, finding, context) = await SoloRepairWorkflowTests.RecordUnmovedPairFailure(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var pair = new SoloRepairAttributionPair(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
            finding.Candidate, finding.Main);
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        clock.Advance(TimeProvider.System.GetUtcNow() - clock.GetUtcNow() - TimeSpan.FromHours(2));
        Assert.Equal(State.AttributionWaiting, SoloBaselineRepairTransitions.Apply(store,
            new Attribution.WaitObserved(pair, Guid.NewGuid(), "Waiting for focused verifier"), clock).State);
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root);
        var coordinator = SoloRepairWorkflowTests.UnmovedPairCoordinator(fixture, workspace, verifier, context);
        var prefix = goal.Id.Value[..8];

        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.TryAdvance(goal, prefix, Policy, pass: Guid.NewGuid()));
        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Contains("60-minute deadline", hold.Reason);
        Assert.Equal(State.AttributionEscalated, SoloBaselineRepairTransitions.ReadAttribution(store, pair).State);
        Assert.True(coordinator.HasObligations(goal));
        Assert.True(coordinator.TryDeclineAdmission(goal, pair.Candidate, pair.Main, out var reason));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, reason);
        Assert.Null(coordinator.ReadCurrentPassedRetainedFindingPair(goal, _ => pair.Main));
        SoloRepairWorkflowTests.AssertHold(Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(goal, prefix, Policy)),
            SoloHoldReasons.RepairEvidenceRequired, "operator");
        var accepted = AcceptanceVerificationSummary.PassedWithNoUnmetCriteria with
        {
            BranchHeadSha = pair.Candidate, MainHeadSha = pair.Main
        };
        SoloRepairWorkflowTests.AssertHold(Assert.IsType<ConductorAdvanceResult>(
            coordinator.ObserveAcceptedPair(goal, prefix, Policy, accepted)), SoloHoldReasons.RepairEvidenceRequired, "operator");
        Assert.Empty(verifier.FocusedRuns);
        Assert.Empty(verifier.NormalRuns);
        var acknowledgmentKey = SoloBaselineRepairStore.Key("escalation", goal.Id.Value, hold.StableIdentity!);
        var acknowledgment = Assert.IsType<SoloRepairCheckReceipt>(store.ReadCheck(acknowledgmentKey));
        Assert.Equal("passed", acknowledgment.Outcome);
        Assert.Equal(hold.Reason, acknowledgment.Detail);
        // The acknowledgment is the only check row, so no focused request was claimed.
        Assert.Equal(1, SoloRepairReplayTests.Count(
            Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName), "solo_repair_check"));
    }
}
