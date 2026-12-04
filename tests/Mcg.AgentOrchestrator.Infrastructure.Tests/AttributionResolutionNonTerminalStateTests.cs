using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = AttributionResolutionIntentTests.Fixture;

// Parallel-safe: each case owns its repository and databases.
public sealed class AttributionResolutionNonTerminalStateTests
{
    private const string NoUnresolvedAttributionOutcome =
        "Rejected resolve-attribution: no-unresolved-attribution-at-current-pair";

    [Fact]
    public async Task ProofUnresolvedCurrentPair_RetiredResolutionApplies()
    {
        using var fixture = new Fixture(escalate: false);
        SeedProofUnresolved(fixture);
        var intent = await fixture.Enqueue("retired", Fixture.Explanation, Fixture.Evidence);

        await fixture.ApplyTick(intent, OperatorIntentStatus.Applied);

        var retirement = Assert.Single(fixture.Store.ReadRetiredFindings(fixture.Goal.Id.Value));
        Assert.Equal(fixture.Finding.Key, retirement.Finding.Key);
        Assert.Equal($"operator-resolution:{intent.Id}", retirement.SupersedingAttempt);
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, fixture.ReadAttribution().State);
        var resolution = Assert.IsType<SoloRepairOperatorResolution>(fixture.ReadResolution());
        Assert.Equal("retired", resolution.Resolution);
        Assert.Equal(Fixture.Explanation, resolution.Explanation);
        Assert.Equal(Fixture.Evidence, resolution.Evidence);
        Assert.Equal(intent.Id, resolution.IntentId);
        Assert.Equal(Fixture.Now.UtcTicks, resolution.AtUtcTicks);

        using var storeFixture = new Fixture(escalate: false);
        SeedProofUnresolved(storeFixture);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, ResolveInStore(storeFixture, intent.Id));
    }

    [Fact]
    public async Task CurrentPairState_AppliesOnlyForNonTerminalStatesAndReplays()
    {
        var states = Enum.GetValues<SoloRepairAttributionState>().Select(state => (SoloRepairAttributionState?)state);
        foreach (var state in states.Append(null))
        {
            using var fixture = new Fixture(escalate: false);
            if (state is { } persistedState)
                SeedAttribution(fixture.Store, fixture.EscalatedPair, persistedState);
            var before = fixture.ReadAttribution();
            Assert.Equal(state ?? SoloRepairAttributionState.Absent, before.State);
            Assert.Equal(state.HasValue ? Fixture.Now.UtcTicks : (long?)null, before.FirstWaitAt);
            var intent = await fixture.Enqueue("retired", Fixture.Explanation, Fixture.Evidence);

            if (state is SoloRepairAttributionState.AttributionWaiting or SoloRepairAttributionState.ProofUnresolved
                or SoloRepairAttributionState.AttributionEscalated)
            {
                await fixture.ApplyTick(intent, OperatorIntentStatus.Applied);
                Assert.Equal(SoloRepairAttributionState.AttributionAccepted, fixture.ReadAttribution().State);
                Assert.Equal(intent.Id, Assert.IsType<SoloRepairOperatorResolution>(fixture.ReadResolution()).IntentId);
                Assert.Equal(SoloRepairOperatorResolutionOutcome.Replayed, ResolveInStore(fixture, intent.Id));
            }
            else
            {
                Assert.Equal(SoloRepairOperatorResolutionOutcome.NoUnresolvedAttribution, ResolveInStore(fixture, intent.Id));
                var rejected = await fixture.ApplyTick(intent, OperatorIntentStatus.Rejected);
                Assert.Equal(NoUnresolvedAttributionOutcome, rejected.Outcome);
                Assert.Equal(before, fixture.ReadAttribution());
                Assert.Null(fixture.ReadResolution());
                Assert.Empty(fixture.Store.ReadRetiredFindings(fixture.Goal.Id.Value));
            }
        }
    }

    [Fact]
    public async Task NonCurrentPairProofUnresolvedRows_AreNotResolved()
    {
        using var fixture = new Fixture(escalate: false);
        var current = fixture.EscalatedPair;
        var otherCandidate = new string('1', 40);
        var otherMain = new string('2', 40);
        var nonCurrentPairs = new[]
        {
            current with { Candidate = otherCandidate },
            current with { Main = otherMain },
            current with { Candidate = otherCandidate, Main = otherMain }
        };
        foreach (var pair in nonCurrentPairs)
            SeedAttribution(fixture.Store, pair, SoloRepairAttributionState.ProofUnresolved);

        var missing = await fixture.Enqueue("retired", Fixture.Explanation, Fixture.Evidence);
        var rejected = await fixture.ApplyTick(missing, OperatorIntentStatus.Rejected);
        Assert.Equal(NoUnresolvedAttributionOutcome, rejected.Outcome);
        AssertUnresolvedRows(fixture.Store, nonCurrentPairs);

        SeedAttribution(fixture.Store, current, SoloRepairAttributionState.ProofUnresolved);
        var intent = await fixture.Enqueue("retired", Fixture.Explanation, Fixture.Evidence);
        await fixture.ApplyTick(intent, OperatorIntentStatus.Applied);
        Assert.Equal(SoloRepairAttributionState.AttributionAccepted, fixture.ReadAttribution().State);
        Assert.Equal(intent.Id, Assert.IsType<SoloRepairOperatorResolution>(fixture.ReadResolution()).IntentId);
        AssertUnresolvedRows(fixture.Store, nonCurrentPairs);
    }

    private static SoloRepairOperatorResolutionOutcome ResolveInStore(Fixture fixture, string intentId)
    {
        var pair = fixture.LivePair!;
        return fixture.Store.ResolveUnresolvedAttribution(fixture.Goal.Id.Value, pair.BranchRevision, pair.MainRevision,
            new("retired", Fixture.Explanation, Fixture.Evidence), intentId, Fixture.Now);
    }

    private static void SeedProofUnresolved(Fixture fixture)
    {
        var transition = SoloBaselineRepairTransitions.Apply(fixture.Store,
            new SoloRepairAttributionEvent.Unresolved(fixture.EscalatedPair, Guid.NewGuid(), "No focused proof"),
            new SoloRepairCheckTestDatabase.ManualClock());
        Assert.Equal(SoloRepairAttributionState.ProofUnresolved, transition.State);
    }

    private static void SeedAttribution(SoloBaselineRepairStore store, SoloRepairAttributionPair pair,
        SoloRepairAttributionState state)
    {
        using var db = store.Open();
        using var insert = SoloBaselineRepairStore.Command(db, """
            INSERT INTO solo_repair_attribution_wait
                (goal, finding_key, candidate, main, state, first_wait_at_utc_ticks, first_tick, last_tick,
                 observation_id, evidence)
            VALUES ($goal, $finding, $candidate, $main, $state, $firstWaitAt, $tick, $tick, 'seed', '{}')
            """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main),
            ("$state", state.ToString()), ("$firstWaitAt", Fixture.Now.UtcTicks), ("$tick", Guid.Empty.ToString("D")));
        Assert.Equal(1, insert.ExecuteNonQuery());
    }

    private static void AssertUnresolvedRows(SoloBaselineRepairStore store, IReadOnlyList<SoloRepairAttributionPair> pairs)
    {
        using var db = store.Open();
        foreach (var pair in pairs)
        {
            using var command = SoloBaselineRepairStore.Command(db, """
                SELECT state, resolution, resolution_intent FROM solo_repair_attribution_wait
                WHERE goal = $goal AND finding_key = $finding AND candidate = $candidate AND main = $main
                """, ("$goal", pair.Goal), ("$finding", pair.FindingKey), ("$candidate", pair.Candidate), ("$main", pair.Main));
            using var row = command.ExecuteReader();
            Assert.True(row.Read(), $"Missing attribution for {pair.Candidate}/{pair.Main}");
            Assert.Equal(nameof(SoloRepairAttributionState.ProofUnresolved), row.GetString(0));
            Assert.True(row.IsDBNull(1));
            Assert.True(row.IsDBNull(2));
        }
    }
}
