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
        Assert.Equal(1, SoloRepairReplayTests.Count(path, "solo_repair_dependency"));
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.NotEqual(ConductorHoldOwner.BackgroundAttempt, hold.Owner);
        Assert.DoesNotContain(hold.Decision!.Facts, fact => fact.Name == "deadline");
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
