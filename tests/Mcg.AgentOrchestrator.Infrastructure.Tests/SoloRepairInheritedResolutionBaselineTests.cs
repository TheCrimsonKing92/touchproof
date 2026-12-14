using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the store and clock are private to the test.
public sealed class SoloRepairInheritedResolutionBaselineTests
{
    [Fact]
    public void InheritedResolution_RecordsPairMainAsBaseline()
    {
        using var database = new SoloRepairCheckTestDatabase();
        var store = database.Store;
        var goal = GoalId.New().Value;
        var candidate = new string('a', 40);
        var main = new string('b', 40);
        var finding = new SoloRepairFinding(candidate, main, "", "tests", "Sample.Tests.ExactCase", null, null, null,
            false, "unresolved-attempt", null, [], [], "Missing baseline proof");
        store.Retain(goal, [finding]);
        Assert.Empty(Assert.Single(store.ReadFindings(goal)).Baseline);

        var pair = new SoloRepairAttributionPair(goal, SoloBaselineRepairStore.AttributionFindingKey(finding), candidate, main);
        var observation = SoloBaselineRepairTransitions.Apply(store,
            new SoloRepairAttributionEvent.Unresolved(pair, Guid.NewGuid(), "Missing baseline proof"), database.Clock);
        Assert.Equal(SoloRepairAttributionState.ProofUnresolved, observation.State);

        var resolution = new AttributionResolutionOperatorIntentPayload(AttributionResolutionOperatorIntentPayload.Inherited,
            "The failure was inherited.", ["operator-decision"]);
        Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied,
            store.ResolveUnresolvedAttribution(goal, pair.Candidate, pair.Main, resolution, "resolution", database.Clock.GetUtcNow()));

        var stored = Assert.Single(store.ReadFindings(goal));
        Assert.True(stored.Inherited);
        Assert.Equal(pair.Main, stored.Baseline);
        Assert.False(string.IsNullOrWhiteSpace(stored.Baseline));
    }
}
