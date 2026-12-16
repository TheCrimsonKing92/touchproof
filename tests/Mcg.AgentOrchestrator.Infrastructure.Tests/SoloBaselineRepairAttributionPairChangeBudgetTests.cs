using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Attribution = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionEvent;
using Model = SoloBaselineRepairAttributionModelTests;
using Scenario = SoloRepairFindingRetirementTests.Scenario;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;
using Transition = Mcg.AgentOrchestrator.Infrastructure.SoloRepairCheckTransitionKind;

// Parallel-safe: each test owns its clock, store, and any Git repository.
public sealed class SoloBaselineRepairAttributionPairChangeBudgetTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan OneTick = TimeSpan.FromTicks(1);

    [Fact]
    public void Expired_carried_wait_allows_one_launch_and_a_moved_pass_retires_the_finding()
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        scenario.Scope = new(true, ["src/Sample.cs"], ReverseDependencyTestSelection.Resolved([]),
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["Sample.Tests.SoloTests"] = ["tests/Sample.Tests/SoloTests.cs"]
            }) { Reason = "resolved" };
        var finding = SeedCarriedFinding(scenario, clock, out var originalFirstWait);
        var pair = PairFor(scenario, finding, scenario.Main);
        var expectedKey = scenario.Store.ResolveAttributionRequest(pair.Goal, finding, pair.Candidate, pair.Main).Key;
        var firstObservation = clock.GetUtcNow().UtcTicks;

        scenario.Advance(pass: Guid.NewGuid());
        Assert.Equal(expectedKey, Assert.Single(scenario.Launches).Key);
        Assert.Equal(firstObservation, AssertWaiting(scenario.Store, pair).FirstWaitAt);
        AssertOriginalWait(scenario.Store, pair, originalFirstWait);
        scenario.Advance(pass: Guid.NewGuid());
        Assert.Single(scenario.Launches);
        AssertWaiting(scenario.Store, pair);

        clock.Advance(Bound);
        scenario.CompletePassingChecks();
        scenario.Advance(pass: Guid.NewGuid());

        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        Assert.Equal(State.AttributionAccepted, SoloBaselineRepairTransitions.ReadAttribution(reopened, pair).State);
        Assert.Null(SoloBaselineRepairTransitions.ReadOperatorResolution(reopened, pair));
        var retired = Assert.Single(reopened.ReadRetiredFindings(pair.Goal));
        Assert.Equal(finding.Key, retired.Finding.Key);
        Assert.Equal(expectedKey, retired.SupersedingAttempt);
        Assert.Empty(reopened.ReadFindings(pair.Goal));
        Assert.Single(scenario.Launches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_or_stalled_focused_run_escalates_with_its_request_key(bool failed)
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        var finding = SeedCarriedFinding(scenario, clock, out _);
        var pair = PairFor(scenario, finding, scenario.Main);

        scenario.Advance(pass: Guid.NewGuid());
        var launch = Assert.Single(scenario.Launches);
        AssertWaiting(scenario.Store, pair);
        if (failed)
        {
            var receipt = Model.WriteProof(scenario.Store, new(launch.Key, launch.ProofIdentity, MovedPair: true), "failed");
            Assert.True(scenario.Store.TryClaimCheck(launch.Key));
            scenario.Store.CompleteCheck(launch.Key, receipt);
            Assert.Equal("failed", scenario.Store.ReadVerifiedCheck(launch.Key, launch.ProofIdentity)?.Outcome);
        }
        else
        {
            clock.Advance(Bound - OneTick);
            scenario.Advance(pass: Guid.NewGuid());
            AssertWaiting(scenario.Store, pair);
            clock.Advance(OneTick);
        }

        var outcome = scenario.Advance(pass: Guid.NewGuid());
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(outcome?.Outcome);
        var disposition = AssertEscalated(scenario.Store, pair);
        Assert.Contains($"focused request {launch.Key}", disposition);
        Assert.Contains(failed ? "inconclusive focused result" : "60-minute deadline", disposition);
        Assert.Contains(disposition, hold.Reason);
        Assert.Single(scenario.Launches);
    }

    [Fact]
    public void Stalled_preparation_names_the_pair_and_escalates_at_its_bound_without_a_launch()
    {
        var clock = new SoloRepairCheckTestDatabase.ManualClock();
        using var scenario = new Scenario(clock);
        var finding = SeedCarriedFinding(scenario, clock, out _);
        var repository = Path.Combine(scenario.Root, "repo");
        var commit = InfrastructureTestSupport.RunFixtureGit(repository,
            ["commit-tree", $"{scenario.Main}^{{tree}}", "-p", scenario.Main, "-m", "Advance main without preparing candidate"]);
        Assert.True(commit.Succeeded, commit.Error);
        var main = commit.Output.Trim();
        Assert.Equal(false, SoloRepairMainMergeBaseMemo.CheckWithGit(repository, scenario.Candidate, main));
        var pair = PairFor(scenario, finding, main);
        GateReadyCandidateRevisionPair ReadPair() => new(pair.Candidate, pair.Main);

        var firstObservation = clock.GetUtcNow().UtcTicks;
        scenario.Advance(ReadPair, Guid.NewGuid());
        Assert.Equal(firstObservation, AssertWaiting(scenario.Store, pair).FirstWaitAt);
        clock.Advance(Bound - OneTick);
        scenario.Advance(ReadPair, Guid.NewGuid());
        AssertWaiting(scenario.Store, pair);

        clock.Advance(OneTick);
        var outcome = scenario.Advance(ReadPair, Guid.NewGuid());
        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(outcome?.Outcome);
        var disposition = AssertEscalated(scenario.Store, pair);
        Assert.Contains($"Revision pair {pair.Candidate} / {pair.Main}", disposition);
        Assert.Contains("Preparation for focused attribution did not complete", disposition);
        Assert.Contains("60-minute deadline", disposition);
        Assert.DoesNotContain("focused request", disposition);
        Assert.Contains(disposition, hold.Reason);
        Assert.Empty(scenario.Launches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fresh_deadline_survives_replay_reopen_and_return_to_pair(bool unresolvedFirst)
    {
        using var model = new SoloRepairCheckTestDatabase();
        var original = Model.Pair;
        var originalFirstWait = SeedExpiredWait(model.Store, model.Clock, original, Bound);
        var moved = original with { Main = "next-main" };
        var tick = Guid.NewGuid();
        Attribution first = unresolvedFirst
            ? new Attribution.Unresolved(moved, tick, "Evidence is unresolved.")
            : new Attribution.WaitObserved(moved, tick, "Preparing candidate.");
        var movedFirstWait = model.Clock.GetUtcNow().UtcTicks;
        var waitingState = unresolvedFirst ? State.ProofUnresolved : State.AttributionWaiting;
        Assert.Equal(new(Transition.Applied, waitingState, FirstWaitAt: movedFirstWait), Model.Apply(model, first));

        model.Clock.Advance(TimeSpan.FromMinutes(20));
        model.Reopen();
        Assert.Equal(new(Transition.Replayed, waitingState, FirstWaitAt: movedFirstWait),
            Model.Apply(model, new Attribution.CurrentPairObserved(first)));
        AssertOriginalWait(model.Store, moved, originalFirstWait);

        var request = Model.Request with { Key = "new-pair-request", MovedPair = true };
        var waitingForRun = new Attribution.WaitObserved(moved, Guid.NewGuid(), "Waiting for focused result.", request);
        Assert.Equal(movedFirstWait, Model.Apply(model, waitingForRun).FirstWaitAt);
        var third = moved with { Main = "third-main" };
        var thirdFirstWait = model.Clock.GetUtcNow().UtcTicks;
        Assert.Equal(thirdFirstWait, Model.Apply(model, new Attribution.WaitObserved(
            third, Guid.NewGuid(), "Preparing candidate.")).FirstWaitAt);
        AssertOriginalWait(model.Store, third, originalFirstWait);
        Assert.Equal(State.Superseded, SoloBaselineRepairTransitions.ReadAttribution(model.Store, moved).State);

        model.Clock.Advance(Bound - TimeSpan.FromMinutes(20));
        var returned = Model.Apply(model, waitingForRun with { Tick = Guid.NewGuid() });
        Assert.Equal(State.AttributionEscalated, returned.State);
        Assert.Equal(movedFirstWait, returned.FirstWaitAt);
        Assert.Contains($"focused request {request.Key}", returned.Detail);
        AssertOriginalWait(model.Store, moved, originalFirstWait);
    }

    private static SoloRepairFinding SeedCarriedFinding(Scenario scenario, SoloRepairCheckTestDatabase.ManualClock clock,
        out long originalFirstWait)
    {
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        var original = new SoloRepairAttributionPair(scenario.Goal.Id.Value,
            SoloBaselineRepairStore.AttributionFindingKey(finding), finding.Candidate, finding.Main);
        originalFirstWait = SeedExpiredWait(scenario.Store, clock, original, Bound + OneTick);
        return finding;
    }

    private static long SeedExpiredWait(SoloBaselineRepairStore store, SoloRepairCheckTestDatabase.ManualClock clock,
        SoloRepairAttributionPair pair, TimeSpan elapsed)
    {
        var first = clock.GetUtcNow().UtcTicks;
        var wait = new Attribution.WaitObserved(pair, Guid.NewGuid(), "Waiting on the original pair.");
        Assert.Equal(new(Transition.Applied, State.AttributionWaiting, FirstWaitAt: first),
            SoloBaselineRepairTransitions.Apply(store, wait, clock));
        clock.Advance(elapsed);
        Assert.Equal(State.AttributionEscalated,
            SoloBaselineRepairTransitions.Apply(store, wait with { Tick = Guid.NewGuid() }, clock).State);
        return first;
    }

    private static SoloRepairAttributionPair PairFor(Scenario scenario, SoloRepairFinding finding, string main) =>
        new(scenario.Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding), scenario.Candidate, main);

    private static SoloRepairAttributionTransitionOutcome AssertWaiting(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        var observation = SoloBaselineRepairTransitions.ReadAttribution(store, pair);
        Assert.Equal(State.AttributionWaiting, observation.State);
        Assert.Null(observation.Detail);
        return observation;
    }

    private static string AssertEscalated(SoloBaselineRepairStore store, SoloRepairAttributionPair pair)
    {
        var observation = SoloBaselineRepairTransitions.ReadAttribution(store, pair);
        Assert.Equal(State.AttributionEscalated, observation.State);
        return Assert.IsType<string>(observation.Detail);
    }

    private static void AssertOriginalWait(SoloBaselineRepairStore store, SoloRepairAttributionPair pair, long expected) =>
        Assert.Equal(expected, Model.ReadEvidence(store, pair).GetProperty("OriginalFirstWaitAt").GetInt64());
}
