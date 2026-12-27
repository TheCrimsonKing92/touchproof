using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairWorkflowTests;
using Scenario = SoloRepairFindingRetirementTests.Scenario;

// Parallel-safe: each scenario owns its repository, clock and stores.
public sealed class SoloRepairAttributionHoldOwnerTests
{
    [Fact]
    public void Pending_focused_attribution_hold_names_owner_and_deadline()
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        var pair = RetainFinding(scenario);

        var hold = AdvancePending(scenario);

        var recorded = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair);
        Assert.Equal(clock.GetUtcNow().UtcTicks, recorded.FirstWaitAt);
        var deadline = new DateTimeOffset(recorded.FirstWaitAt!.Value, TimeSpan.Zero) + SoloBaselineRepairTransitions.AttributionBudget;
        Assert.Equal(deadline.ToString("O", CultureInfo.InvariantCulture), Deadline(hold));
        Assert.Equal(ConductorHoldOwner.BackgroundAttempt, hold.Owner);
        Assert.Contains(new PolicyDecisionFact("owner", "conductor"), hold.Decision!.Facts);
        var action = Assert.Single(hold.Decision.Facts, fact => fact.Name == "nextAction").Value;
        Assert.Contains("Run the failing tests once on the goal's merge base", action);
        Assert.Contains("candidate finding and a baseline repair", action);
        Assert.Contains(action, hold.Reason);
        Assert.Single(scenario.Launches);
    }

    [Fact]
    public void Deadline_stays_fixed_across_ticks_for_the_same_pair()
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        var pair = RetainFinding(scenario);
        var firstWait = clock.GetUtcNow().UtcTicks;
        var firstDeadline = Deadline(AdvancePending(scenario));

        clock.Advance(TimeSpan.FromMinutes(10));
        var secondDeadline = Deadline(AdvancePending(scenario));

        Assert.Equal(firstDeadline, secondDeadline);
        var recorded = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, pair);
        Assert.Equal(firstWait, recorded.FirstWaitAt);
        Assert.Equal(SoloRepairAttributionState.AttributionWaiting, recorded.State);
        Assert.Single(scenario.Launches);
    }

    [Fact]
    public async Task Inherited_focused_attribution_keeps_the_baseline_repair_path()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var (goal, finding, context) = await RecordUnmovedPairFailure(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
        var verifier = new ControlledVerifier(fixture.Root)
        {
            Finding = finding, AttributionCandidatePass = false, AttributionBaselinePass = false
        };
        // The fixture throws if the coordinator tries to route to the Developer.
        var coordinator = UnmovedPairCoordinator(fixture, workspace, verifier, context);
        var policy = ConductorAutonomyPolicy.Permissive with { MaxCriterionRetries = 0 };

        var result = Assert.IsType<ConductorAdvanceResult>(coordinator.TryAdvance(goal, goal.Id.Value[..8], policy));

        AssertHold(result, SoloHoldReasons.RepairPending);
        Assert.Equal((finding.Request!, finding.Candidate), Assert.Single(verifier.FocusedRuns));
        Assert.Equal(GoalStatus.AcceptanceFailed, goal.Status);
        var path = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(path);
        Assert.Contains(store.ReadFindings(goal.Id.Value), row => row.Inherited && row.Identity == finding.Identity);
        Assert.Equal(1, SoloRepairReplaySupport.Count(path, "solo_repair_dependency"));
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(ConductorHoldOwner.BackgroundAttempt, hold.Owner);
        Assert.Single(hold.Decision!.Facts, fact => fact.Name == "deadline");
    }

    [Fact]
    public void Missing_required_receipt_uses_the_driver_pending_hold()
    {
        using var scenario = AcceptanceCohortWorkflowTestsSoloMainSuspect.CreateScenario();
        var summary = scenario.Summary(0, [AcceptanceCohortWorkflowTestsSoloMainSuspect.TestA]) with
        {
            RequiresSoloFailureReceipt = true
        };
        Pending(scenario.Complete(0, summary, expectLegacyHold: false), "required solo evidence receipt is missing");
    }

    [Fact]
    public void Preparation_before_focused_attribution_has_a_deadline()
    {
        using var scenario = new Scenario();
        var finding = scenario.Finding(scenario.Candidate, "unprepared");
        scenario.Retain(finding);
        scenario.MoveMain();
        Pending(scenario.Advance(() => new(finding.Candidate, scenario.Main)), "Preparing the candidate for focused attribution");
    }

    [Fact]
    public void Unrecorded_wait_keeps_the_first_deadline_even_after_expiry()
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        RetainFinding(scenario);
        var expected = clock.GetUtcNow() + SoloBaselineRepairTransitions.AttributionBudget;
        var first = Pending(scenario.Advance(), "FullyQualifiedName");
        clock.Advance(TimeSpan.FromMinutes(70));
        var second = Pending(scenario.Advance(), "FullyQualifiedName");
        Assert.Equal(expected.ToString("O", CultureInfo.InvariantCulture), first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Changed_revisions_before_reactivation_and_pending_scope_include_deadlines()
    {
        using var scenario = new Scenario();
        scenario.Scope = new(true, ["src/Changed.cs"], ReverseDependencyTestSelection.Resolved([]),
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
            }) { Reason = "resolved" };
        var resolved = scenario.Scope;
        scenario.Retain(scenario.OlderFinding('1'));
        scenario.Advance();
        scenario.CompletePassingChecks();
        scenario.Advance();
        Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
        scenario.MoveMain();
        scenario.Scope = SoloRepairRecheckScope.Unknown with { Reason = SoloRepairRecheckScopeReader.BaseDiffPendingReason };
        Pending(scenario.Advance(), "Waiting for the candidate scope read.");
        scenario.Scope = resolved with { Selection = ReverseDependencyTestSelection.Resolved(["SoloTests"]) };
        var reads = 0;
        Pending(scenario.Advance(() => ++reads == 1 ? scenario.Pair : null), "Rechecking a changed revision pair.");
        Assert.Single(scenario.Store.ReadRetiredFindings(scenario.Goal.Id.Value));
    }

    [Fact]
    public void Main_move_rechecks_operator_resolution_before_carrying_it()
    {
        using var scenario = new Scenario();
        var finding = scenario.Finding(scenario.Candidate, "resolved") with { Reason = null, Inherited = true };
        var source = new SoloRepairAttributionPair(scenario.Goal.Id.Value,
            SoloBaselineRepairStore.AttributionFindingKey(finding), scenario.Candidate, scenario.Main);
        scenario.Retain(finding with { OperatorAttributionPair = source });
        var moved = new GateReadyCandidateRevisionPair(scenario.Candidate, new string('2', 40));
        var reads = 0;
        Pending(scenario.Advance(() => ++reads == 1 ? moved : scenario.Pair), "Rechecking a changed revision pair.");
    }

    [Fact]
    public void Changed_pair_after_focused_validation_rechecks_before_the_normal_gate()
    {
        using var scenario = new Scenario();
        scenario.Retain(scenario.OlderFinding('1'));
        scenario.Advance();
        scenario.CompletePassingChecks();
        var reads = 0;
        Pending(scenario.Advance(() => ++reads == 1 ? scenario.Pair : null), "Rechecking a changed revision pair.");
    }

    [Fact]
    public void Sibling_checks_preserve_the_receipt_deadline_until_acceptance_resolves_the_wait()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var goal = fixture.Goal;
        var prefix = goal.Id.Value[..8];
        var policy = ConductorAutonomyPolicy.Permissive;
        var pair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, fixture.Context.MainSha);
        var coordinator = new SoloBaselineRepairCoordinator(Workspace(fixture), fixture.Kernel, new ControlledVerifier(fixture.Root),
            _ => pair, _ => null, () => throw new InvalidOperationException(),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException(), clock: clock);
        string ReceiptDeadline() => Deadline(SoloBaselineRepairCoordinator.MissingReceiptHold(goal.Id, pair, coordinator));

        var first = ReceiptDeadline();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(coordinator.TryAdvance(goal, prefix, policy));
        Assert.Null(coordinator.HoldIfUnprepared(goal, prefix, policy));
        var failed = new AcceptanceVerificationSummary(false, [], BranchHeadSha: pair.BranchRevision, MainHeadSha: pair.MainRevision);
        Assert.Null(coordinator.ObserveAcceptedPair(goal, prefix, policy, failed));
        Assert.Equal(first, ReceiptDeadline());

        var accepted = failed with { Passed = true };
        Assert.Null(coordinator.ObserveAcceptedPair(goal, prefix, policy, accepted));
        Assert.NotEqual(first, ReceiptDeadline());
    }

    [Fact]
    public void Revalidation_and_uncovered_acceptance_share_an_episode_across_ticks()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var workspace = Workspace(fixture);
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        var goal = fixture.Goal;
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [SoloRepairReplaySupport.Finding()]);
        var pair = new GateReadyCandidateRevisionPair(fixture.Context.CandidateSha, fixture.Context.MainSha);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, new ControlledVerifier(fixture.Root),
            _ => pair, _ => null, () => throw new InvalidOperationException(),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException(), clock: clock);
        var policy = ConductorAutonomyPolicy.Permissive;
        string Tick() => Pending(coordinator.HoldIfUnprepared(goal, goal.Id.Value[..8], policy), "Revalidating");
        var expected = clock.GetUtcNow() + SoloBaselineRepairTransitions.AttributionBudget;
        var first = Tick();
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(expected.ToString("O", CultureInfo.InvariantCulture), first);
        Assert.Equal(first, Tick());
        var accepted = new AcceptanceVerificationSummary(true, [], BranchHeadSha: pair.BranchRevision, MainHeadSha: pair.MainRevision);
        Assert.Equal(first, Pending(coordinator.ObserveAcceptedPair(goal, goal.Id.Value[..8], policy, accepted),
            "does not cover the current candidate"));
        pair = pair with { MainRevision = new string('3', 40) };
        Assert.NotEqual(first, Tick());
    }

    [Fact]
    public async Task Validated_repair_waits_for_normal_acceptance_and_rejected_acknowledgment()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var workspace = Workspace(fixture);
        var goal = fixture.Goal;
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        store.Retain(goal.Id.Value, [finding]);
        store.ReserveGroup(finding.GroupKey, "{}");
        store.AcknowledgeRepair(finding.GroupKey, Guid.NewGuid().ToString("N"));
        RecordPassedValidation(store, finding, finding.Main);
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, new ControlledVerifier(fixture.Root),
            _ => new(finding.Candidate, finding.Main), _ => null, () => throw new InvalidOperationException(),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException());
        var policy = ConductorAutonomyPolicy.Permissive;
        var prefix = goal.Id.Value[..8];
        Assert.True(store.TryClaimCheck(SoloBaselineRepairStore.NormalGateKey(goal.Id.Value,
            finding.Candidate, finding.Main)));
        var accepted = new AcceptanceVerificationSummary(true, [], BranchHeadSha: finding.Candidate, MainHeadSha: finding.Main);
        Pending(coordinator.ObserveAcceptedPair(goal, prefix, policy, accepted), "Normal acceptance acknowledgment rejected");

        // A replay of this admission on the same pair must wait for the normal gate.
        fixture.Kernel.RecordGoalPolicyDecision(goal.Id,
            $"SOLO_FRESH_GATE cause={SoloHoldReasons.RepairValidated} candidate_sha={finding.Candidate} main_sha={finding.Main} attempt=prior");
        Pending(coordinator.TryAdvance(goal, prefix, policy), "Waiting for readiness to run normal acceptance.");
    }

    private static string Pending(ConductorAdvanceResult? result, string detail)
    {
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairPending, hold.Decision?.DiscriminatingEvidence);
        Assert.Contains(detail, hold.Reason);
        Assert.Equal(ConductorHoldOwner.BackgroundAttempt, hold.Owner);
        Assert.Contains("background attempt", hold.Reason);
        Assert.Contains("deadline", hold.Reason);
        return Deadline(hold);
    }

    private static SoloRepairAttributionPair RetainFinding(Scenario scenario)
    {
        var finding = scenario.Finding(scenario.Candidate, "current");
        scenario.Retain(finding);
        return new(scenario.Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
            scenario.Candidate, scenario.Main);
    }

    private static ConductorAdvanceOutcome.Held AdvancePending(Scenario scenario)
    {
        var result = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid()));
        AssertHold(result, SoloHoldReasons.RepairPending);
        return Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
    }

    private static string Deadline(ConductorAdvanceOutcome.Held hold) =>
        Assert.Single(hold.Decision!.Facts, fact => fact.Name == "deadline").Value;
}
