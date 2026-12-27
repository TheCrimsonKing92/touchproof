using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each scenario uses a private repository, state database and verifier.
public sealed class SoloRepairIntakeMainValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task BlankBaseline_RefusesIntakeWithoutReservationOrFiling(string? baseline)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: false);
        scenario.SetBaseline(baseline);

        var result = scenario.Advance();

        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, hold.Decision?.DiscriminatingEvidence);
        Assert.Contains("missing baseline revision", hold.Decision!.Reason);
        Assert.Empty(scenario.Verifier.FocusedRuns);
        Assert.Empty(scenario.Intake.Objectives);
        Assert.Equal(0, SoloRepairReplaySupport.Count(scenario.StorePath, "solo_repair_group"));
        Assert.Equal(fixture.Goal.Id, Assert.Single(fixture.Kernel.Goals).Id);
    }

    [Fact]
    public async Task PassingOnMain_FilesNoRepair()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: true);

        scenario.Advance();

        scenario.AssertMainValidation();
        Assert.Empty(scenario.Intake.Objectives);
        Assert.Equal(0, SoloRepairReplaySupport.Count(scenario.StorePath, "solo_repair_group"));
        Assert.Equal(fixture.Goal.Id, Assert.Single(fixture.Kernel.Goals).Id);
    }

    [Fact]
    public async Task FailingOnMain_FilesOneRepairWithRevision()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: false);

        scenario.Advance();

        scenario.AssertMainValidation();
        var objective = Assert.Single(scenario.Intake.Objectives);
        Assert.Contains($"on revision {fixture.Context.MainSha}.", objective);
        Assert.DoesNotContain("on revision .", objective);
        var repair = Assert.Single(fixture.Kernel.Goals.Where(goal => goal.Id != fixture.Goal.Id));
        Assert.Equal(objective, repair.AuthoritativeBrief.Text);
        Assert.Equal(repair.Id.Value, scenario.Store.ReadGroup(scenario.Finding.GroupKey)?.RepairGoal);
        Assert.Equal(1, SoloRepairReplaySupport.Count(scenario.StorePath, "solo_repair_group"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassingOnMovedMain_ContinuesWithoutMaintenanceEpic(bool escalatedLink)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: true, includeEpic: false, advanceMain: true);

        Assert.NotEqual(scenario.Finding.Baseline, scenario.Main);
        if (escalatedLink) scenario.SeedEscalatedLink();
        var result = scenario.Advance(owningTick: escalatedLink);

        scenario.AssertMainValidation();
        Assert.Equal("passed", scenario.Store.ReadRepairValidation(scenario.Finding, scenario.Main)?.Outcome);
        Assert.NotEqual(SoloHoldReasons.RepairEvidenceRequired,
            (result?.Outcome as ConductorAdvanceOutcome.Held)?.Decision?.DiscriminatingEvidence);
        if (escalatedLink)
        {
            Assert.Equal(SoloRepairLinkState.Withdrawn,
                scenario.Store.ReadDependencies(fixture.Goal.Id.Value)[scenario.Finding.GroupKey].State);
            Assert.Empty(scenario.Store.ReadFindings(fixture.Goal.Id.Value));
        }
        scenario.AssertNoRepair();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UnavailableValidation_PreservesEscalatedLinkHold(bool blankBaseline, bool escalatedLink)
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: false, validationSlotBusy: true);
        if (blankBaseline) scenario.SetBaseline("");
        if (escalatedLink) scenario.SeedEscalatedLink();

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.Advance(owningTick: escalatedLink)?.Outcome);

        if (escalatedLink)
        {
            Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, held.Decision?.DiscriminatingEvidence);
            Assert.Contains($"Escalated repair link for group {scenario.Finding.GroupKey}.", held.Decision!.Reason);
            Assert.Equal(SoloRepairLinkState.Escalated,
                scenario.Store.ReadDependencies(fixture.Goal.Id.Value)[scenario.Finding.GroupKey].State);
        }
        else
        {
            Assert.Equal(SoloHoldReasons.RepairPending, held.Decision?.DiscriminatingEvidence);
            Assert.Equal(scenario.Finding.Request, held.Decision?.Reason);
        }
        if (blankBaseline) Assert.Empty(scenario.SlotRequests);
        else Assert.Equal(SoloBaselineRepairStore.ValidationKey(scenario.Finding, scenario.Main), Assert.Single(scenario.SlotRequests));
        Assert.Empty(scenario.Verifier.FocusedRuns);
        scenario.AssertNoRepair();
    }

    [Fact]
    public async Task MissingExactRequest_HoldsForEvidenceWithoutReservation()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var scenario = await Arrange(fixture, validationPasses: false, hasExactRequest: false);

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(scenario.Advance()?.Outcome);

        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, held.Decision?.DiscriminatingEvidence);
        Assert.Contains("An exact focused verifier execution is required.", held.Decision!.Reason);
        Assert.Empty(scenario.SlotRequests);
        scenario.AssertNoRepair();
    }

    [Fact]
    public async Task FailedValidationWithRevisionMovement_RechecksWithoutReservation()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        var validationRan = false;
        var scenario = await Arrange(fixture, validationPasses: false, onValidation: () => validationRan = true);
        var movedMain = AdvanceMain(fixture);

        var result = scenario.Advance(_ => new(scenario.Finding.Candidate, validationRan ? movedMain : scenario.Main));

        scenario.AssertMainValidation();
        Assert.Equal("failed", scenario.Store.ReadRepairValidation(scenario.Finding, scenario.Main)?.Outcome);
        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result?.Outcome);
        Assert.Equal(SoloHoldReasons.RepairPending, held.Decision?.DiscriminatingEvidence);
        Assert.Equal("Rechecking a changed revision pair.", held.Decision?.Reason);
        scenario.AssertNoRepair();
    }

    private static async Task<Scenario> Arrange(SoloAttributedFailureRouteFixture fixture, bool validationPasses,
        bool includeEpic = true, bool advanceMain = false, bool validationSlotBusy = false, bool hasExactRequest = true,
        Action? onValidation = null)
    {
        await fixture.Produce(baselineFails: true, singleRow: true);
        fixture.Record(fixture.Summary);
        var original = Assert.Single(SoloRepairEvidenceTests.Read(fixture).Findings);
        var workspace = SoloRepairWorkflowTests.Workspace(fixture);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(fixture.Kernel);
        if (includeEpic) await new PortfolioStore(workspace.PortfolioStorePath).AddEpicAsync("baseline-maintenance");

        var storePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        var store = new SoloBaselineRepairStore(storePath);
        var goal = fixture.Goal.Id.Value;
        var unresolved = original with
        {
            Baseline = "", Inherited = false, Reason = "Missing baseline proof",
            Request = hasExactRequest ? original.Request : null,
            LegacyRequest = hasExactRequest ? original.LegacyRequest : original.RequestIdentity
        };
        store.Retain(goal, [unresolved]);
        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(unresolved),
            fixture.Context.CandidateSha, fixture.Context.MainSha);
        // Resolution creates a dependency whose deadline is checked against the system clock.
        var clock = TimeProvider.System;
        var observation = SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairAttributionEvent.Unresolved(pair, Guid.NewGuid(), "Missing baseline proof"), clock);
        Assert.Equal(SoloRepairAttributionState.ProofUnresolved, observation.State);
        var resolution = new AttributionResolutionOperatorIntentPayload(AttributionResolutionOperatorIntentPayload.Inherited,
            "The failure was inherited.", ["operator-decision"]);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied,
            store.ResolveUnresolvedAttribution(goal, pair.Candidate, pair.Main, resolution, "resolution", clock.GetUtcNow()));
        var main = pair.Main;
        if (advanceMain)
        {
            main = AdvanceMain(fixture);
            Assert.True(store.CarryOperatorResolution(Assert.Single(store.ReadFindings(goal)), pair, main));
        }
        var finding = Assert.Single(store.ReadFindings(goal));
        Assert.True(finding.Inherited);
        Assert.Equal(hasExactRequest, finding.Request is not null);
        Assert.Equal(pair with { Main = main }, finding.OperatorAttributionPair);

        var intake = new RecordingRepairIntake(new CliSoloBaselineRepairIntake(workspace));
        var verifier = new SoloRepairWorkflowTests.ControlledVerifier(fixture.Root)
        {
            Finding = finding,
            ValidationPass = (identity, revision) =>
            {
                Assert.Equal(finding.Identity, identity);
                Assert.Equal(main, revision);
                Assert.Equal(0, SoloRepairReplaySupport.Count(storePath, "solo_repair_group"));
                Assert.Empty(intake.Objectives);
                onValidation?.Invoke();
                return validationPasses;
            }
        };
        List<string> slotRequests = [];
        var coordinator = new SoloBaselineRepairCoordinator(workspace, fixture.Kernel, verifier,
            _ => new(pair.Candidate, main), _ => fixture.Context,
            () => throw new InvalidOperationException("Expected reconciliation of an inherited failure."),
            _ => new(true, false, false, false, false, false), (_, _, _, _) => new(0, "ok", 0, "ok"),
            (request, _) =>
            {
                slotRequests.Add(request);
                if (validationSlotBusy) throw new DotnetBuildSlotsBusyException(new("fixture-stable-slot", []));
                return AcceptanceStableSlotTestSupport.CreateFakeStableSlotLease(workspace.OrchestratorDirectory);
            },
            repairIntake: intake);
        return new(fixture, coordinator, store, storePath, finding, intake, verifier, main, slotRequests);
    }

    private static string AdvanceMain(SoloAttributedFailureRouteFixture fixture)
    {
        fixture.Git("checkout", "main");
        fixture.Git("commit", "--allow-empty", "-m", "Advance main independently of repair intake");
        return fixture.Git("rev-parse", "HEAD");
    }

    private sealed record Scenario(SoloAttributedFailureRouteFixture Fixture, SoloBaselineRepairCoordinator Coordinator,
        SoloBaselineRepairStore Store, string StorePath, SoloRepairFinding Finding, RecordingRepairIntake Intake,
        SoloRepairWorkflowTests.ControlledVerifier Verifier, string Main, List<string> SlotRequests)
    {
        internal ConductorAdvanceResult? Advance(Func<Goal, GateReadyCandidateRevisionPair?>? observeRevisions = null,
            bool owningTick = false) =>
            Coordinator.TryAdvance(Fixture.Goal, Fixture.Goal.Id.Value[..8], ConductorAutonomyPolicy.Permissive,
                pass: owningTick ? Guid.NewGuid() : null, readRevisionObservation: observeRevisions);

        internal void AssertMainValidation()
        {
            var run = Assert.Single(Verifier.FocusedRuns);
            Assert.Equal(Finding.Request, run.Request);
            Assert.Equal(Main, run.Sha);
        }

        internal void AssertNoRepair()
        {
            Assert.Empty(Intake.Objectives);
            Assert.Equal(0, SoloRepairReplaySupport.Count(StorePath, "solo_repair_group"));
            Assert.Equal(Fixture.Goal.Id, Assert.Single(Fixture.Kernel.Goals).Id);
        }

        internal void SetBaseline(string? baseline)
        {
            using var db = Store.Open();
            using var update = SoloBaselineRepairStore.Command(db, """
                UPDATE solo_repair_finding SET finding = json_set(finding, '$.Baseline', $baseline) WHERE goal = $goal
                """, ("$baseline", (object?)baseline ?? DBNull.Value), ("$goal", Fixture.Goal.Id.Value));
            Assert.Equal(1, update.ExecuteNonQuery());
        }

        internal void SeedEscalatedLink()
        {
            using var db = Store.Open();
            using var insert = SoloBaselineRepairStore.Command(db, """
                INSERT INTO solo_repair_dependency (goal, group_key, state, generation)
                VALUES ($goal, $group, 'Escalated', 1)
                ON CONFLICT (goal, group_key) DO UPDATE SET state = excluded.state
                """, ("$goal", Fixture.Goal.Id.Value), ("$group", Finding.GroupKey));
            Assert.Equal(1, insert.ExecuteNonQuery());
        }
    }

    private sealed class RecordingRepairIntake(ISoloBaselineRepairIntake inner) : ISoloBaselineRepairIntake
    {
        internal List<string> Objectives { get; } = [];

        public GoalCreationOperatorIntentPayload PrepareRepair(string requestKey, string objective, string epicId)
        {
            Objectives.Add(objective);
            return inner.PrepareRepair(requestKey, objective, epicId);
        }

        public void ApplyReservedRepair(AgentOrchestratorKernel kernel, GoalCreationOperatorIntentPayload payload) =>
            inner.ApplyReservedRepair(kernel, payload);
    }
}
