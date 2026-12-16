using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static SoloRepairWorkflowTests;
using ManualClock = SoloRepairCheckTestDatabase.ManualClock;
using Scenario = SoloRepairFindingRetirementTests.Scenario;
using State = Mcg.AgentOrchestrator.Infrastructure.SoloRepairAttributionState;

public sealed class SoloRepairUnresolvableFindingEscalationTests
{
    [Fact]
    public void Assembly_cleanup_finding_escalates_on_its_first_owning_tick()
    {
        var clock = new ManualClock();
        var deliveries = new List<string>();
        using var scenario = new Scenario(clock, deliveries.Add);
        var finding = scenario.OlderFinding('1') with
        {
            Identity = "Sample [Test Assembly Cleanup Failure (Sample.Tests)]"
        };
        scenario.Retain(finding);

        var hold = ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        Assert.Contains(finding.Identity, hold.Reason);
        Assert.Contains(SoloBaselineRepairStore.AttributionFindingKey(finding), hold.Reason);
        Assert.Contains("escalated immediately on detection", hold.Reason);
        Assert.Contains("60-minute maximum wait", hold.Reason);
        Assert.Empty(scenario.Launches);
        Assert.Equal(State.Absent, ReadAttribution(scenario, finding).State);

        for (var move = 0; move < 2; move++)
        {
            scenario.MoveMain();
            Assert.Equal(hold.StableIdentity, ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid())).StableIdentity);
            Assert.Equal(State.Absent, ReadAttribution(scenario, finding).State);
        }
        Assert.Empty(scenario.Launches);
        AssertPublishedOnce(scenario, hold, deliveries);

        Assert.True(scenario.Store.Retire(scenario.Goal.Id.Value, finding, "operator-decision"));
        var otherFinding = scenario.OlderFinding('2') with { Identity = "[Class cleanup failure]" };
        scenario.Retain(otherFinding);
        var otherHold = ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        Assert.Contains(otherFinding.Identity, otherHold.Reason);
        Assert.NotEqual(hold.StableIdentity, otherHold.StableIdentity);
        Assert.Collection(deliveries, first => Assert.NotEqual(first, deliveries[1]),
            second => Assert.Equal(SoloBaselineRepairStore.Key("escalation", scenario.Goal.Id.Value, otherHold.StableIdentity), second));
    }

    [Fact]
    public void Retained_synthetic_finding_takes_precedence_over_pending_attribution()
    {
        using var scenario = new Scenario(new ManualClock());
        var pending = scenario.OlderFinding('1');
        scenario.Retain(pending);
        AssertHold(Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid())), SoloHoldReasons.RepairPending);
        Assert.Single(scenario.Launches);

        var synthetic = scenario.OlderFinding('2') with { Identity = "[Class cleanup failure]" };
        scenario.Retain(synthetic);
        var hold = ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        Assert.Contains(synthetic.Identity, hold.Reason);
        Assert.Single(scenario.Launches);
        Assert.Equal(State.Absent, ReadAttribution(scenario, synthetic).State);
    }

    [Fact]
    public void Unresolved_finding_reaches_the_deadline_across_main_moves()
    {
        var clock = new ManualClock();
        var deliveries = new List<string>();
        using var scenario = new Scenario(clock, deliveries.Add);
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        var firstWait = clock.GetUtcNow().UtcTicks;

        AssertWaiting();
        foreach (var minutes in new[] { 20, 20, 19 })
        {
            scenario.MoveMain();
            clock.Advance(TimeSpan.FromMinutes(minutes));
            AssertWaiting();
        }
        Assert.Empty(deliveries);
        var launchesBeforeDeadline = scenario.Launches.Count;

        clock.Advance(TimeSpan.FromMinutes(1));
        var hold = ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        var escalated = ReadAttribution(scenario, finding);
        Assert.Equal(State.AttributionEscalated, escalated.State);
        Assert.Equal(firstWait, escalated.FirstWaitAt);
        Assert.Contains("60-minute deadline", hold.Reason);
        Assert.Contains(finding.Identity, hold.Reason);
        Assert.Contains(SoloBaselineRepairStore.AttributionFindingKey(finding), hold.Reason);
        Assert.True(scenario.AdmissionDeclined());
        Assert.Equal(launchesBeforeDeadline, scenario.Launches.Count);

        Assert.Equal(hold.StableIdentity, ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid())).StableIdentity);
        var movedFirstWait = clock.GetUtcNow().UtcTicks;
        var movedHold = MoveMainAndReachAttributionDeadline(scenario, clock);
        Assert.Equal(hold.StableIdentity, movedHold.StableIdentity);
        var moved = ReadAttribution(scenario, finding);
        Assert.Equal(State.AttributionEscalated, moved.State);
        Assert.Equal(movedFirstWait, moved.FirstWaitAt);
        Assert.Single(scenario.Launches.Skip(launchesBeforeDeadline));
        AssertPublishedOnce(scenario, hold, deliveries);

        void AssertWaiting()
        {
            AssertHold(Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid())), SoloHoldReasons.RepairPending);
            var row = ReadAttribution(scenario, finding);
            Assert.Equal(State.AttributionWaiting, row.State);
            Assert.Equal(firstWait, row.FirstWaitAt);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_escalation_acknowledgment_suppresses_delivery_after_reopen(bool moveMainBeforeReconcile)
    {
        var clock = new ManualClock();
        var deliveries = new List<string>();
        using var scenario = new Scenario(clock, deliveries.Add);
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        var goal = scenario.Goal.Id.Value;
        var findingKey = SoloBaselineRepairStore.AttributionFindingKey(finding);
        var pair = new SoloRepairAttributionPair(goal, findingKey, scenario.Candidate, scenario.Main);
        var requestKey = SoloBaselineRepairStore.AttributionKey(goal, finding, pair.Candidate, pair.Main);
        var waitDetail = $"Waiting for focused attribution of check {finding.Check}, test {finding.Identity}, request {requestKey}.";
        SoloBaselineRepairTransitions.Apply(scenario.Store, new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), waitDetail), clock);
        clock.Advance(TimeSpan.FromMinutes(60));
        var escalated = SoloBaselineRepairTransitions.Apply(scenario.Store,
            new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), waitDetail), clock);
        Assert.Equal(State.AttributionEscalated, escalated.State);

        // Recreate the persisted disposition and delivery key from before finding-scoped escalation.
        var legacyDetail = $"AttributionEscalated at the 60-minute deadline: {waitDetail}";
        WriteLegacyDisposition(scenario.Store, pair, legacyDetail);
        var reason = SoloHoldReasons.RepairEvidenceRequired;
        var legacyKey = SoloBaselineRepairStore.Key("escalation", goal, SoloBaselineRepairStore.Key(reason, legacyDetail));
        var legacyMessage = $"{reason}. {legacyDetail} {SoloHoldNextAction.For(reason, escalatedAttribution: true).NextAction}";
        scenario.Store.AcknowledgeEffect(legacyKey, legacyMessage);
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        Assert.Equal(legacyMessage, reopened.ReadCheck(legacyKey)?.Detail);

        var hold = moveMainBeforeReconcile
            ? MoveMainAndReachAttributionDeadline(scenario, clock)
            : ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        Assert.Empty(deliveries);
        var goalIdentity = SoloBaselineRepairStore.Key(reason, "attribution", goal);
        Assert.Equal(goalIdentity, hold.StableIdentity);
        Assert.Equal(legacyMessage, reopened.ReadCheck(SoloBaselineRepairStore.Key("escalation", goal, goalIdentity))?.Detail);

        Assert.Equal(goalIdentity, MoveMainAndReachAttributionDeadline(scenario, clock).StableIdentity);
        Assert.Empty(deliveries);
    }

    [Fact]
    public void Shared_legacy_acknowledgment_does_not_suppress_delivery_for_remaining_finding()
    {
        var clock = new ManualClock();
        var deliveries = new List<string>();
        using var scenario = new Scenario(clock, deliveries.Add);
        scenario.Retain(scenario.OlderFinding('1') with { Identity = "legacy-first-test" },
            scenario.OlderFinding('2') with { Identity = "legacy-second-test" });
        var goal = scenario.Goal.Id.Value;
        var pairs = scenario.Store.ReadRepairCandidates(goal).Active
            .Select(finding => new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(finding),
                scenario.Candidate, scenario.Main))
            .OrderBy(pair => pair.FindingKey, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, pairs.Length);
        var first = pairs[0];
        var second = pairs[1];
        const string waitDetail = "Preparing the candidate for focused attribution on current main.";
        const string legacyDetail = "AttributionEscalated at the 60-minute deadline: " + waitDetail;
        foreach (var pair in pairs)
            Assert.Equal(State.AttributionWaiting, ObserveWait(pair).State);
        clock.Advance(TimeSpan.FromMinutes(60));
        foreach (var pair in pairs)
        {
            Assert.Equal(State.AttributionEscalated, ObserveWait(pair).State);
            WriteLegacyDisposition(scenario.Store, pair, legacyDetail);
        }

        var reason = SoloHoldReasons.RepairEvidenceRequired;
        var legacyKey = SoloBaselineRepairStore.Key("escalation", goal, SoloBaselineRepairStore.Key(reason, legacyDetail));
        scenario.Store.AcknowledgeEffect(legacyKey,
            $"{reason}. {legacyDetail} {SoloHoldNextAction.For(reason, escalatedAttribution: true).NextAction}");

        var resolution = new AttributionResolutionOperatorIntentPayload(
            AttributionResolutionOperatorIntentPayload.Retired, "The first finding has been resolved.", ["operator-decision"]);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, scenario.Store.ResolveUnresolvedAttribution(
            goal, first.Candidate, first.Main, resolution, "retire-first", clock.GetUtcNow()));
        var resolved = SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, first);
        Assert.Equal(State.AttributionAccepted, resolved.State);
        Assert.Equal(legacyDetail, resolved.Detail);
        Assert.Equal(State.AttributionEscalated, SoloBaselineRepairTransitions.ReadAttribution(scenario.Store, second).State);

        var goalIdentity = SoloBaselineRepairStore.Key(reason, "attribution", goal);
        var hold = ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
        Assert.Equal(goalIdentity, hold.StableIdentity);
        AssertPublishedOnce(scenario, hold, deliveries);

        Assert.Equal(goalIdentity, ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid())).StableIdentity);
        Assert.Equal(goalIdentity, MoveMainAndReachAttributionDeadline(scenario, clock).StableIdentity);
        AssertPublishedOnce(scenario, hold, deliveries);

        SoloRepairAttributionTransitionOutcome ObserveWait(SoloRepairAttributionPair pair) =>
            SoloBaselineRepairTransitions.Apply(scenario.Store,
                new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), waitDetail), clock);
    }

    [Theory]
    [InlineData(59)]
    [InlineData(60)]
    public void Available_moved_pair_pass_is_accepted_and_admission_proceeds(int elapsedMinutes)
    {
        var clock = new ManualClock();
        var deliveries = new List<string>();
        using var scenario = new Scenario(clock, deliveries.Add);
        var finding = scenario.OlderFinding('1');
        scenario.Retain(finding);
        var firstWait = clock.GetUtcNow().UtcTicks;

        AssertHold(Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid())), SoloHoldReasons.RepairPending);
        scenario.MoveMain();
        clock.Advance(TimeSpan.FromMinutes(30));
        AssertHold(Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid())), SoloHoldReasons.RepairPending);
        scenario.CompletePassingChecks();

        clock.Advance(TimeSpan.FromMinutes(elapsedMinutes - 30));
        Assert.Null(scenario.Advance(pass: Guid.NewGuid()));
        var accepted = ReadAttribution(scenario, finding);
        Assert.Equal(State.AttributionAccepted, accepted.State);
        Assert.Equal(firstWait, accepted.FirstWaitAt);
        Assert.False(scenario.AdmissionDeclined());
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(scenario.Advance(pass: Guid.NewGuid()));
        Assert.False(scenario.AdmissionDeclined());
        Assert.Empty(deliveries);
    }

    private static ConductorAdvanceOutcome.Held MoveMainAndReachAttributionDeadline(Scenario scenario, ManualClock clock)
    {
        scenario.MoveMain();
        var waiting = Assert.IsType<ConductorAdvanceResult>(scenario.Advance(pass: Guid.NewGuid()));
        AssertHold(waiting, SoloHoldReasons.RepairPending);
        clock.Advance(TimeSpan.FromMinutes(60));
        return ReadOperatorHold(scenario.Advance(pass: Guid.NewGuid()));
    }

    private static ConductorAdvanceOutcome.Held ReadOperatorHold(ConductorAdvanceResult? result)
    {
        var held = Assert.IsType<ConductorAdvanceResult>(result);
        AssertHold(held, SoloHoldReasons.RepairEvidenceRequired, "operator");
        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(held.Outcome);
        Assert.Equal(ConductorHoldOwner.Operator, outcome.Owner);
        return outcome;
    }

    private static SoloRepairAttributionTransitionOutcome ReadAttribution(Scenario scenario, SoloRepairFinding finding) =>
        SoloBaselineRepairTransitions.ReadAttribution(new SoloBaselineRepairStore(scenario.StorePath),
            new(scenario.Goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding), scenario.Candidate, scenario.Main));

    private static void WriteLegacyDisposition(SoloBaselineRepairStore store, SoloRepairAttributionPair pair, string detail)
    {
        using var db = store.Open();
        using var update = SoloBaselineRepairStore.Command(db, """
            UPDATE solo_repair_attribution_wait SET disposition_detail = $detail
            WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
            """, ("$detail", detail), ("$goal", pair.Goal), ("$finding", pair.FindingKey),
            ("$candidate", pair.Candidate), ("$main", pair.Main));
        Assert.Equal(1, update.ExecuteNonQuery());
    }

    private static void AssertPublishedOnce(Scenario scenario, ConductorAdvanceOutcome.Held hold, List<string> deliveries)
    {
        Assert.NotNull(hold.StableIdentity);
        var key = SoloBaselineRepairStore.Key("escalation", scenario.Goal.Id.Value, hold.StableIdentity);
        Assert.Equal(key, Assert.Single(deliveries));
        var reopened = new SoloBaselineRepairStore(scenario.StorePath);
        Assert.Equal(hold.Reason, reopened.ReadCheck(key)?.Detail);
    }
}
