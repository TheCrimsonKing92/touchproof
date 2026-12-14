using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each scenario uses a private Git repository and stores.
public sealed class SoloBaselineRepairBindingCoordinatorTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("landed")]
    public async Task Owning_tick_retires_missing_and_abandoned_bindings_and_preserves_a_landed_terminal_repair(string scenario)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var storePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(storePath);
        var dependent = fixture.Goal;
        store.Retain(dependent.Id.Value, [finding]);

        var repairId = GoalId.New();
        if (scenario == "cancelled")
        {
            var repair = fixture.Kernel.CreateGoal("Abandoned canonical repair");
            fixture.Kernel.CancelGoal(repair.Id, "Fixture abandoned repair");
            repairId = repair.Id;
        }
        else if (scenario == "landed")
        {
            var main = fixture.Context.MainSha;
            repairId = RecordLandedRepair(fixture, workspace, main);
            Assert.Equal(main, SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repairId, main));
            SoloRepairWorkflowTests.RecordPassedValidation(store, finding, main);
        }
        store.ReserveGroup(finding.GroupKey, "{}");
        store.AcknowledgeRepair(finding.GroupKey, repairId.Value);

        var deliveries = new List<string>();
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(fixture.Context.CandidateSha, fixture.Context.MainSha), _ => fixture.Context,
            () => throw new InvalidOperationException("The fixture has inherited proof only."),
            _ => new(true, false, false, false, false, false),
            (_, _, detail, _) =>
            {
                deliveries.Add(detail);
                return LandingEscalationWriteResult.CompletedWithoutExternalSinks;
            },
            (_, _) => throw new InvalidOperationException("Only retained validation is expected."));
        var policy = ConductorAutonomyPolicy.Permissive;
        var result = coordinator.TryAdvance(dependent, dependent.Id.Value[..8], policy, pass: Guid.NewGuid());
        var binding = Assert.IsType<SoloRepairGroup>(new SoloBaselineRepairStore(storePath).ReadGroup(finding.GroupKey));
        Assert.Equal(repairId.Value, binding.RepairGoal);
        if (scenario == "landed")
        {
            Assert.Equal(SoloRepairGroupState.Bound, binding.State);
            Assert.True(store.IsEvidenceCurrent(dependent.Id.Value, [finding], finding.Candidate, finding.Main));
            Assert.Empty(deliveries);
            return;
        }

        Assert.Equal(SoloRepairGroupState.Retired, binding.State);
        Assert.False(binding.SuppliesLandingEvidence);
        Assert.Equal(scenario == "cancelled" ? SoloRepairLinkState.Withdrawn : SoloRepairLinkState.Linked,
            store.ReadDependencies(dependent.Id.Value)[finding.GroupKey].State);
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
        Assert.Contains("Retired repair", hold.Reason);
        Assert.Contains("Rebind to a validated successor under a new intake identity", hold.Reason);
        Assert.Contains("Retired repair", Assert.Single(deliveries));

        var next = coordinator.TryAdvance(dependent, dependent.Id.Value[..8], policy, pass: Guid.NewGuid());
        if (scenario == "cancelled")
        {
            var evidenceHold = Assert.IsType<ConductorAdvanceOutcome.Held>(next?.Outcome);
            Assert.DoesNotContain("Escalated repair link", evidenceHold.Reason, StringComparison.Ordinal);
            Assert.DoesNotContain("Retired repair", evidenceHold.Reason, StringComparison.Ordinal);
            Assert.Equal(SoloRepairLinkState.Withdrawn, store.ReadDependencies(dependent.Id.Value)[finding.GroupKey].State);
            return;
        }
        var escalatedLink = Assert.IsType<ConductorAdvanceOutcome.Held>(next?.Outcome);
        Assert.Contains("Escalated repair link", escalatedLink.Reason);
        Assert.Equal(SoloRepairLinkState.Escalated, store.ReadDependencies(dependent.Id.Value)[finding.GroupKey].State);
    }

    [Fact]
    public async Task Abandoned_repair_withdraws_both_linked_dependents_and_observation_keeps_them_withdrawn()
    {
        using var scenario = new SharedRepairScenario();
        await scenario.Arrange();
        var group = Assert.IsType<SoloRepairGroup>(scenario.Store.ReadGroup(scenario.Finding.GroupKey));
        var originalLinks = scenario.Dependents.Select(scenario.ReadLinkDisposition).ToArray();
        scenario.Kernel.CancelGoal(scenario.Repair.Id, "Abandon the canonical repair");
        var invalid = new SoloRepairBindingEvent.RepairGoalInvalid(group.Key, scenario.Repair.Id.Value,
            group.IntakeIdentity, SoloRepairGoalFault.Abandoned);

        var retired = SoloBaselineRepairTransitions.Apply(scenario.Store, invalid, TimeProvider.System);

        Assert.Equal(SoloRepairGroupState.Retired, retired.Group);
        foreach (var (goal, original) in scenario.Dependents.Zip(originalLinks))
        {
            Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.ReadLink(goal).State);
            var withdrawal = scenario.ReadLinkDisposition(goal);
            Assert.Equal(original.Generation + 1, withdrawal.Generation);
            Assert.Contains("Retired (Abandoned)", withdrawal.Detail, StringComparison.Ordinal);
            Assert.Contains(scenario.Repair.Id.Value, withdrawal.Detail, StringComparison.Ordinal);
            for (var i = 0; i < 2; i++)
            {
                var observation = new SoloRepairBindingEvent.DeadlineObserved(group.Key, Guid.NewGuid(),
                    TimeProvider.System.GetUtcNow().UtcTicks, SoloRepairGroupState.Retired, group.IntakeIdentity,
                    goal.Id.Value, LinkGeneration: null);
                var observed = SoloBaselineRepairTransitions.Apply(scenario.Store, observation, TimeProvider.System);
                Assert.Equal(SoloRepairCheckTransitionKind.Replayed, observed.Kind);
                Assert.Equal(SoloRepairLinkState.Withdrawn, observed.Link);
                Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.ReadLink(goal).State);
                Assert.Equal(withdrawal, scenario.ReadLinkDisposition(goal));
            }
        }
    }

    [Fact]
    public async Task Withdrawn_dependents_of_an_abandoned_repair_are_not_held_by_its_group_on_the_next_pass()
    {
        using var scenario = new SharedRepairScenario();
        await scenario.Arrange();
        scenario.Kernel.CancelGoal(scenario.Repair.Id, "Abandon the canonical repair");
        scenario.Tick(scenario.Dependents[0]);
        Assert.Equal(SoloRepairGroupState.Retired, scenario.Store.ReadGroup(scenario.Finding.GroupKey)?.State);
        Assert.All(scenario.Dependents, goal => Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.ReadLink(goal).State));
        scenario.AdvanceMain();
        SoloRepairWorkflowTests.RecordPassedValidation(scenario.Store, scenario.Finding, scenario.Main);

        foreach (var goal in scenario.Dependents)
        {
            Assert.True(scenario.DeclinesAdmission(goal));
            Assert.Null(scenario.Tick(goal));
            Assert.Equal(SoloRepairLinkState.Withdrawn, scenario.ReadLink(goal).State);
            Assert.Empty(scenario.Store.ReadFindings(goal.Id.Value));
            Assert.False(scenario.DeclinesAdmission(goal));
        }
    }

    [Fact]
    public async Task Active_repair_goal_keeps_both_dependents_linked_across_observation_passes()
    {
        using var scenario = new SharedRepairScenario();
        await scenario.Arrange();
        Assert.Equal(GoalStatus.Active, scenario.Repair.Status);
        var before = scenario.Dependents.Select(scenario.ReadLink).ToArray();

        for (var i = 0; i < 2; i++)
        {
            foreach (var goal in scenario.Dependents)
            {
                var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.Tick(goal)?.Outcome);
                Assert.Contains($"Waiting for repair {scenario.Repair.Id.Value} to land", hold.Reason, StringComparison.Ordinal);
            }
            Assert.Equal(SoloRepairGroupState.Bound, scenario.Store.ReadGroup(scenario.Finding.GroupKey)?.State);
            Assert.Equal(before, scenario.Dependents.Select(scenario.ReadLink).ToArray());
        }
    }

    [Fact]
    public async Task Width_held_goal_with_an_escalated_repair_link_reports_the_solo_hold_on_its_goal_line()
    {
        using var scenario = new SoloBaselineRepairEscalatedLinkRecoveryTests.Scenario();
        await scenario.ArrangeEscalatedLink();
        var goal = scenario.Goal;
        var policy = ConductorAutonomyPolicy.Permissive;
        var prefix = goal.Id.Value[..8];
        var scope = RepositoryLandingScopeNormalization.Normalize(["README.md"]);
        var ready = new GateReadyCandidateProjectionResult.Ready(new GateReadyCandidateProjection(
            goal.Id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior,
            ConductorTransitionDecision.Auto, scope.Paths, scope.ResourceKeys, new GateReadyMergeEvidence(
                scenario.Finding.Candidate, scenario.Main, GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
        var coordinator = new SoloBaselineRepairCoordinator(scenario.Workspace, scenario.Kernel, scenario.Verifier,
            _ => scenario.CurrentPair, _ => null, () => throw new InvalidOperationException("Admission only."),
            _ => GoalLifecycleFacts.None, (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
            (_, _) => throw new InvalidOperationException("Admission only."));
        var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(
            GateReadyCandidateProjector.ApplyBaselineRepairHold(ready, goal, coordinator));
        Assert.Equal(GateReadyCandidateExclusionReason.LandingHeld, excluded.Reason);
        Assert.Equal(SoloHoldReasons.RepairPending, excluded.SoloHoldReason);
        var width = ConductorBatchLoop.DecideLiveAcceptanceAdmission(new(["other attempt"]), 1);
        Assert.False(width.IsAdmitted);
        var widthOnly = ConductorBatchLoop.AdmissionDeniedHeld(goal, policy, width);
        Assert.Contains("reason=acceptance_width_1_reached", ConductorBatchLoop.FormatGoalProgressLine(prefix, widthOnly.Outcome),
            StringComparison.Ordinal);

        var projectedHolds = new ProjectedSoloAcceptanceHolds([new(goal.Id, excluded)]);
        var combined = projectedHolds.PreferSoloHold(
            goal.Id, new(ConductorBatchLoop.SoloAcceptanceAdmissionKind.Capacity, CapacityDecision: width));
        var result = ConductorBatchLoop.AdmissionDeniedHeld(goal, policy, combined.CapacityDecision!);
        var line = ConductorBatchLoop.FormatGoalProgressLine(prefix, result.Outcome);
        Assert.Contains("reason=solo-baseline-repair-pending", line, StringComparison.Ordinal);
        Assert.DoesNotContain("reason=acceptance_width_1_reached", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_move_after_deadline_requires_fresh_validation_without_escalating()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var dependent = fixture.Goal;
        var dependentId = dependent.Id.Value;
        var groupKey = finding.GroupKey;
        var originalMain = fixture.Context.MainSha;
        var repairId = RecordLandedRepair(fixture, workspace, originalMain);

        // Arrange timely evidence on a lifecycle that is already past its deadlines.
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        clock.Advance(TimeProvider.System.GetUtcNow().AddDays(-8) - clock.GetUtcNow());
        var tick = Guid.NewGuid();
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.Reserve(groupKey, "{}", tick), clock);
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.Acknowledge(groupKey, repairId.Value, tick), clock);
        SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.Link(groupKey, dependentId), clock);
        store.Retain(dependentId, [finding]);
        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, originalMain);
        var link = store.ReadDependencies(dependentId)[groupKey];
        var timely = SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.DeadlineObserved(
            groupKey, tick, clock.GetUtcNow().UtcTicks, SoloRepairGroupState.Bound, groupKey, dependentId,
            link.LinkedGeneration, Validated: true), clock);
        Assert.True(timely.Satisfied);
        Assert.True(store.IsEvidenceCurrent(dependentId, [finding], finding.Candidate, originalMain));

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main after repair validation");
        var movedMain = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(originalMain, movedMain);
        Assert.Equal(originalMain, SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repairId, movedMain));
        Assert.Null(store.ReadRepairValidation(finding, movedMain));

        var checkRequests = new List<string>();
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(finding.Candidate, movedMain), _ => fixture.Context,
            () => throw new InvalidOperationException("The fixture has inherited proof only."),
            _ => new(true, false, false, false, false, false),
            (_, _, detail, _) => throw new InvalidOperationException($"Unexpected escalation: {detail}"),
            (key, _) =>
            {
                checkRequests.Add(key);
                throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
            });
        var policy = ConductorAutonomyPolicy.Permissive;
        var result = coordinator.TryAdvance(dependent, dependentId[..8], policy, pass: Guid.NewGuid());
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairPending, hold.Decision?.DiscriminatingEvidence);
        Assert.Equal(SoloBaselineRepairStore.ValidationKey(finding, movedMain), Assert.Single(checkRequests));
        Assert.Equal(SoloRepairGroupState.Bound, store.ReadGroup(groupKey)?.State);
        Assert.Equal(SoloRepairLinkState.Linked, store.ReadDependencies(dependentId)[groupKey].State);
        Assert.False(store.IsEvidenceCurrent(dependentId, [finding], finding.Candidate, movedMain));

        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, movedMain);
        coordinator.TryAdvance(dependent, dependentId[..8], policy, pass: Guid.NewGuid());
        Assert.Single(checkRequests);
        Assert.True(store.IsEvidenceCurrent(dependentId, [finding], finding.Candidate, movedMain));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("pending")]
    [InlineData("unresolved")]
    public async Task Unlanded_repair_keeps_existing_hold_when_validation_does_not_pass(string outcome)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var dependent = fixture.Goal;
        var repair = fixture.Kernel.CreateGoal("Running canonical repair");
        store.ReserveGroup(finding.GroupKey, "{}");
        store.AcknowledgeRepair(finding.GroupKey, repair.Id.Value);
        store.Retain(dependent.Id.Value, [finding]);

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main independently of the repair");
        var main = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(finding.Baseline, main);
        Assert.Null(SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, repair.Id, main));
        var key = SoloBaselineRepairStore.ValidationKey(finding, main);
        if (outcome == "unresolved")
        {
            Assert.True(store.TryClaimCheck(key));
            store.CompleteCheck(key, new("unresolved", "The focused verifier did not execute the original row.", []));
        }

        var checkRequests = new List<string>();
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root) { Finding = finding, RefreshedBaselinePass = false };
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(finding.Candidate, main), _ => fixture.Context,
            () => throw new InvalidOperationException("The fixture has inherited proof only."),
            _ => new(true, false, false, false, false, false),
            (_, _, detail, _) => throw new InvalidOperationException($"Unexpected escalation: {detail}"),
            (request, _) =>
            {
                checkRequests.Add(request);
                if (outcome == "pending") throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
                return AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);
            });
        var result = coordinator.TryAdvance(dependent, dependent.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairPending, hold.Decision?.DiscriminatingEvidence);
        Assert.Equal($"Waiting for repair {repair.Id.Value} to land for {finding.Identity}.", hold.Decision?.Reason);
        Assert.Equal(outcome == "unresolved" ? Array.Empty<string>() : new[] { key }, checkRequests);
        Assert.Equal(outcome == "pending" ? null : outcome, store.ReadRepairValidation(finding, main)?.Outcome);
        Assert.False(store.IsEvidenceCurrent(dependent.Id.Value, [finding], finding.Candidate, main));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Passed_validation_is_current_before_a_repair_is_bound(bool reserved)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var dependent = fixture.Goal.Id.Value;
        if (reserved)
            Assert.Equal(SoloRepairGroupState.Reserved, store.ReserveGroup(finding.GroupKey, "{}").State);

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main before a repair is bound");
        var main = fixture.Git("rev-parse", "HEAD");
        Assert.False(store.IsEvidenceCurrent(dependent, [finding], finding.Candidate, main));
        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, main);
        Assert.True(store.IsEvidenceCurrent(dependent, [finding], finding.Candidate, main));
        Assert.False(store.IsEvidenceCurrent(dependent, [finding], finding.Candidate, finding.Baseline));
    }

    [Fact]
    public async Task Passed_validation_for_rebound_repair_waits_for_owning_reconciliation()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var finding = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        Assert.True(finding.Inherited, finding.Reason);
        var dependent = fixture.Goal;
        Assert.Equal(GoalStatus.AcceptanceFailed, dependent.Status);
        var dependentId = dependent.Id.Value;
        var prefix = dependentId[..8];
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
        var groupKey = finding.GroupKey;
        var priorRepair = fixture.Kernel.CreateGoal("Original repair");
        var successor = fixture.Kernel.CreateGoal("Successor repair");
        store.ReserveGroup(groupKey, "{}");
        store.AcknowledgeRepair(groupKey, priorRepair.Id.Value);
        store.Retain(dependentId, [finding]);
        fixture.Kernel.CancelGoal(priorRepair.Id, "Replace the original repair");
        var retired = SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.RepairGoalInvalid(
            groupKey, priorRepair.Id.Value, groupKey, SoloRepairGoalFault.Abandoned), TimeProvider.System);
        Assert.Equal(SoloRepairGroupState.Retired, retired.Group);
        const string successorIntake = "successor-intake";
        var rebound = SoloBaselineRepairTransitions.Apply(store, new SoloRepairBindingEvent.Rebind(
            groupKey, groupKey, successorIntake, successor.Id.Value), TimeProvider.System);
        Assert.Equal(SoloRepairGroupState.Bound, rebound.Group);
        var binding = Assert.IsType<SoloRepairGroup>(store.ReadGroup(groupKey));
        Assert.Equal(successorIntake, binding.IntakeIdentity);
        Assert.Null(binding.ValidatedAt);

        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main while the successor runs");
        var main = fixture.Git("rev-parse", "HEAD");
        Assert.NotEqual(finding.Baseline, main);
        Assert.Null(SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, successor.Id, main));
        var successorStatus = successor.Status;
        SoloRepairWorkflowTests.RecordPassedValidation(store, finding, main);
        Assert.Equal("passed", store.ReadRepairValidation(finding, main)?.Outcome);

        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel,
            new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root),
            _ => new(finding.Candidate, main), _ => fixture.Context,
            () => throw new InvalidOperationException("The fixture has inherited proof only."),
            _ => new(true, false, false, false, false, false),
            (_, _, detail, _) => throw new InvalidOperationException($"Unexpected escalation: {detail}"),
            (_, _) => throw new InvalidOperationException("Only retained validation is expected."));
        var policy = ConductorAutonomyPolicy.Permissive;
        SoloRepairWorkflowTests.AssertHold(
            Assert.IsType<ConductorAdvanceResult>(coordinator.HoldIfUnprepared(dependent, prefix, policy)),
            SoloHoldReasons.RepairPending);
        SoloRepairWorkflowTests.AssertHold(
            Assert.IsType<ConductorAdvanceResult>(coordinator.TryAdvance(dependent, prefix, policy)),
            SoloHoldReasons.RepairPending);
        Assert.Equal(GoalStatus.AcceptanceFailed, dependent.Status);
        Assert.Equal(binding, store.ReadGroup(groupKey));

        var result = coordinator.TryAdvance(dependent, prefix, policy, pass: Guid.NewGuid());
        var resumed = Assert.IsType<ConductorAdvanceOutcome.Executed>(result?.Outcome);
        Assert.Equal("FreshGate", resumed.Decision?.Action);
        Assert.Equal(SoloHoldReasons.RepairValidated, resumed.Decision?.DiscriminatingEvidence);
        Assert.Contains(new PolicyDecisionFact("mainSha", main), resumed.Decision!.Facts);
        Assert.Equal(GoalStatus.Verified, dependent.Status);
        Assert.NotNull(store.ReadGroup(groupKey)?.ValidatedAt);
        Assert.Null(coordinator.HoldIfUnprepared(dependent, prefix, policy));
        Assert.Equal(successorStatus, successor.Status);
        Assert.Null(SoloBaselineRepairCoordinator.ResolveSoloRepairLanding(workspace, successor.Id, main));
    }

    private static GoalId RecordLandedRepair(SoloAttributedFailureRouteFixture fixture, OrchestratorWorkspace workspace, string main)
    {
        var repair = AttributedFailureDeveloperRouteTests.CompletedGoal(fixture.Kernel);
        var branch = GoalWorktrees.BranchName(repair.Id);
        GoalOperationJournal.RecordLandingIntent(fixture.Repo, repair, branch, "main", main, "fixture landing intent");
        new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory).AppendGoalLanded(repair.Id, "main",
            branch, LandingAdmissionReceipt.Recovered(main));
        fixture.Kernel.CompleteGoalFromMergeEvidence(repair.Id, main, "Fixture reached the integration branch.");
        Assert.Equal(GoalStatus.Completed, repair.Status);
        return repair.Id;
    }

    private sealed class SharedRepairScenario : IDisposable
    {
        private readonly SoloAttributedFailureRouteFixture _fixture = new();
        private SoloBaselineRepairCoordinator _coordinator = null!;
        internal AgentOrchestratorKernel Kernel { get; private set; } = null!;
        internal Goal Repair { get; private set; } = null!;
        internal Goal[] Dependents { get; private set; } = [];
        internal SoloBaselineRepairStore Store { get; private set; } = null!;
        internal SoloRepairFinding Finding { get; private set; } = null!;
        internal string Main { get; private set; } = null!;

        internal async Task Arrange()
        {
            var second = AttributedFailureDeveloperRouteTests.CompletedGoal(_fixture.Kernel);
            await _fixture.Produce(baselineFails: true, singleRow: true);
            _fixture.Record(_fixture.Summary);
            Finding = Assert.Single(SoloRepairEvidenceTests.Read(_fixture).Findings);
            // Acceptance proofs are goal-bound, even when both goals share the same failing selection.
            await _fixture.Produce(baselineFails: true, singleRow: true, attemptId: "second-dependent", goal: second);
            var summary = _fixture.Summary;
            _fixture.Kernel.RecordAcceptanceFailure(second.Id, summary.FailedChecks!, summary.BranchHeadSha, summary.MainHeadSha,
                summary.CheckAttributions, summary.BaselineAttestation, summary.AttemptId, summary.SoloFailureReceipt);
            var partition = Assert.IsType<SoloRepairPartition>(
                SoloAcceptanceFailureReceiptReader.ReadRepairPartition(second, _fixture.Context));
            var secondFinding = Assert.Single(partition.Findings);
            Assert.True(Finding.Inherited, Finding.Reason);
            Assert.True(secondFinding.Inherited, secondFinding.Reason);
            Assert.Equal(Finding.GroupKey, secondFinding.GroupKey);

            var snapshot = _fixture.Kernel.ExportSnapshot();
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Verified }).ToArray()
            });
            Dependents = [Kernel.GetGoal(_fixture.Goal.Id), Kernel.GetGoal(second.Id)];
            Main = _fixture.Context.MainSha;
            var workspace = SoloRepairWorkflowTests.Workspace(_fixture);
            await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");
            Store = new(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            Repair = Kernel.CreateGoal("Canonical repair", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
            Kernel.ActivateGoal(Repair.Id, AgentCatalog.Default().Agents);
            Store.ReserveGroup(Finding.GroupKey, "{}");
            Store.AcknowledgeRepair(Finding.GroupKey, Repair.Id.Value);
            Store.Retain(Dependents[0].Id.Value, [Finding]);
            Store.Retain(Dependents[1].Id.Value, [secondFinding]);
            Assert.All(Dependents, goal =>
            {
                Assert.Equal(GoalStatus.Verified, goal.Status);
                Assert.Equal(SoloRepairLinkState.Linked, ReadLink(goal).State);
            });
            _coordinator = new(workspace, Kernel, new SoloRepairWorkflowTests.ControlledVerifier(_fixture.Root),
                _ => new(Finding.Candidate, Main), _ => _fixture.Context,
                () => throw new InvalidOperationException("The fixture has inherited proof only."), _ => GoalLifecycleFacts.None,
                (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Only retained validation is expected."));
        }

        internal ConductorAdvanceResult? Tick(Goal goal) =>
            _coordinator.TryAdvance(goal, goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive, pass: Guid.NewGuid());

        internal bool DeclinesAdmission(Goal goal) =>
            _coordinator.TryDeclineAdmission(goal, Finding.Candidate, Main, out _);

        internal SoloRepairDependency ReadLink(Goal goal) => Store.ReadDependencies(goal.Id.Value)[Finding.GroupKey];

        internal (long Generation, string? Detail) ReadLinkDisposition(Goal goal)
        {
            using var db = Store.Open();
            using var command = SoloBaselineRepairStore.Command(db, """
                SELECT COALESCE(generation, 0), disposition_detail FROM solo_repair_dependency WHERE goal = $goal AND group_key = $key
                """, ("$goal", goal.Id.Value), ("$key", Finding.GroupKey));
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            return (row.GetInt64(0), row.IsDBNull(1) ? null : row.GetString(1));
        }

        internal void AdvanceMain()
        {
            _fixture.Git("checkout", "main");
            _fixture.Git("commit", "--allow-empty", "-m", "Advance main independently of the repair");
            Main = _fixture.Git("rev-parse", "HEAD");
            Assert.NotEqual(Finding.Baseline, Main);
        }

        public void Dispose() => _fixture.Dispose();
    }
}
