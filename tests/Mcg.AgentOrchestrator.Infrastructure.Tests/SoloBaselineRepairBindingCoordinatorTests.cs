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
        Assert.Equal(SoloRepairLinkState.Linked, store.ReadDependencies(dependent.Id.Value)[finding.GroupKey].State);
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
        Assert.Contains("Retired repair", hold.Reason);
        Assert.Contains("Rebind to a validated successor under a new intake identity", hold.Reason);
        Assert.Contains("Retired repair", Assert.Single(deliveries));

        var next = coordinator.TryAdvance(dependent, dependent.Id.Value[..8], policy, pass: Guid.NewGuid());
        var escalatedLink = Assert.IsType<ConductorAdvanceOutcome.Held>(next?.Outcome);
        Assert.Contains("Escalated repair link", escalatedLink.Reason);
        Assert.Equal(SoloRepairLinkState.Escalated, store.ReadDependencies(dependent.Id.Value)[finding.GroupKey].State);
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
}
