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
        if (unresolved)
        {
            var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
            Assert.Equal("Resolve the evidence or ownership item named in the hold.",
                Assert.Single(hold.Decision!.Facts, fact => fact.Name == "nextAction").Value);
        }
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
        var nextAction = Assert.Single(hold.Decision!.Facts, fact => fact.Name == "nextAction").Value;
        Assert.Contains("resolve-attribution <goal-prefix> <inherited|introduced|retired>", nextAction);
        Assert.Contains("--text-file <path> --evidence <reference>", nextAction);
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
        Assert.Equal(1, SoloRepairReplaySupport.Count(
            Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName), "solo_repair_check"));
    }

    [Fact]
    public void Shared_focused_pass_accepts_the_older_finding_and_persists_the_unmoved_finding_escalation()
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        var current = scenario.Finding(scenario.Candidate, "current");
        var olderMain = new string('1', 40);
        var older = current with { Main = olderMain, Baseline = olderMain, Attempt = "older" };
        var goal = scenario.Goal.Id.Value;
        var olderPair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(older),
            scenario.Candidate, scenario.Main);
        var currentPair = olderPair with { FindingKey = SoloBaselineRepairStore.AttributionFindingKey(current) };

        scenario.Retain(older);
        scenario.Advance(pass: Guid.NewGuid());
        var request = Assert.Single(scenario.Launches);
        Assert.Equal(request.Key, SoloBaselineRepairStore.AttributionKey(goal, current, scenario.Candidate, scenario.Main));
        scenario.CompletePassingChecks();
        scenario.Advance(pass: Guid.NewGuid());
        var accepted = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, olderPair);
        Assert.Equal(State.AttributionAccepted, accepted.State);

        scenario.Retain(current);
        var tick = Guid.NewGuid();
        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: tick));
        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        var escalated = SoloBaselineRepairTransitions.ReadAttribution(reopened, currentPair);
        Assert.Equal(State.AttributionEscalated, escalated.State);
        Assert.Contains("FocusedPassedOnUnmovedPair", escalated.Detail);
        Assert.Equal(escalated.Detail, SoloBaselineRepairTransitions.ReadEscalatedAttribution(
            reopened, goal, scenario.Candidate, scenario.Main));
        Assert.Equal(accepted, SoloBaselineRepairTransitions.ReadAttribution(reopened, olderPair));
        Assert.Contains(reopened.ReadFindings(goal), finding => finding.Key == current.Key);
        Assert.Single(scenario.Launches);

        using var db = reopened.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT json_extract(evidence, '$.Proof.Sha256') FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
                AND request_key = $request AND first_tick = $tick AND last_tick = $tick
            """, ("$goal", goal), ("$finding", currentPair.FindingKey), ("$candidate", currentPair.Candidate),
            ("$main", currentPair.Main), ("$request", request.Key), ("$tick", tick.ToString("D")));
        var proof = Assert.IsType<string>(reopened.ReadVerifiedCheck(request.Key, request.ProofIdentity)?.Proof?.Sha256);
        Assert.Equal(proof, Assert.IsType<string>(command.ExecuteScalar()));
    }

    [Theory]
    [InlineData("introduced", false)]
    [InlineData("inherited", true)]
    public void Reconciled_classification_with_conflicting_proof_keeps_the_deadline(string outcome, bool expired)
    {
        using var scenario = new SoloRepairFindingRetirementTests.Scenario();
        var older = scenario.OlderFinding('1');
        var current = older with { Candidate = scenario.Candidate, Reason = null };
        scenario.Retain(older);
        Assert.NotEqual(older.Candidate, current.Candidate);
        var store = scenario.Store;
        var goal = scenario.Goal.Id.Value;
        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(older),
            scenario.Candidate, scenario.Main);
        var key = SoloBaselineRepairStore.AttributionKey(goal, older, pair.Candidate, pair.Main);
        var identity = SoloBaselineRepairStore.FocusedProofIdentity(key, older, pair.Candidate, pair.Main, true, true);
        var request = new SoloRepairAttributionRequest(key, identity, MovedPair: true);
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        clock.Advance(TimeProvider.System.GetUtcNow() - clock.GetUtcNow() - (expired ? TimeSpan.FromHours(2) : TimeSpan.Zero));
        var waiting = SoloBaselineRepairTransitions.Apply(store,
            new Attribution.WaitObserved(pair, Guid.NewGuid(), "Waiting for focused verifier", request), clock);
        Assert.Equal(State.AttributionWaiting, waiting.State);
        Assert.Equal(SoloRepairCheckState.Claimed,
            SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Claim(key), clock).State);
        var receipt = SoloBaselineRepairAttributionModelTests.WriteProof(store, request, outcome);
        if (expired)
            Assert.Equal(SoloRepairCheckState.ExecutionStaged,
                SoloBaselineRepairTransitions.Apply(store, new SoloRepairCheckEvent.Stage(key, receipt), clock).State);
        Assert.Null(store.ReadCheck(key));

        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(() =>
        {
            // Install the already-disputed selection after the coordinator snapshots its inputs.
            // The older finding is the only observation, independent of finding-key sort order.
            if (!store.HasConflictingProofs(goal, current))
            {
                store.Retain(goal, [current with { Inherited = true }, current]);
                Assert.True(store.HasConflictingProofs(goal, current));
            }
            return scenario.Pair;
        }, pass: Guid.NewGuid()));

        SoloRepairWorkflowTests.AssertHold(result, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Contains("Resolve conflicting verifier proofs", hold.Reason);
        var row = SoloBaselineRepairTransitions.ReadAttribution(store, pair);
        Assert.Equal(expired ? State.AttributionEscalated : State.ProofUnresolved, row.State);
        Assert.Equal(waiting.FirstWaitAt, row.FirstWaitAt);
        if (expired) Assert.Contains("60-minute deadline", hold.Reason);
        Assert.Equal(receipt.Proof, store.ReadVerifiedCheck(key, identity)?.Proof);
        Assert.True(store.HasConflictingProofs(goal, current));
        Assert.Equal(3, SoloRepairReplaySupport.Count(scenario.StorePath, "solo_repair_conflicting_proof"));
        Assert.Empty(scenario.Launches);
    }
}
