using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AcceptanceSelectedExecutionFixture;

public sealed class AcceptanceSelectedLaneRepackTests
{
    [Fact]
    public void OverTargetPoolPreservesExactSelectionCollectionExclusionsResourcesAndObligation()
    {
        var plan = AcceptanceSelectedExecutionPlan.Create(Changes,
            ReverseDependencyTestSelection.Resolved(["A", "B", "C"]),
            [
                new("Balanced 1", "(FullyQualifiedName=Candidate.A|FullyQualifiedName=Candidate.B|FullyQualifiedName=Candidate.C|FullyQualifiedName=Candidate.Unselected)&Category!=External")
                    { ExclusiveResourceKeys = ["common", "left"] },
                new("Balanced 2", "FullyQualifiedName=Candidate.D&Category!=External")
                    { ExclusiveResourceKeys = ["common", "right"] }
            ],
            [new("Candidate.A", "serial"), new("Candidate.B", "serial"), new("Candidate.C", null),
                new("Candidate.D", null), new("Candidate.Unselected", "serial")],
            [], [], obligationSelectors: ["Candidate.D.Required"],
            costInputs: Costs(new() { ["Candidate.A"] = 180, ["Candidate.B"] = 150, ["Candidate.C"] = 200, ["Candidate.D"] = 130 }));

        var checks = BuildChecks(plan.ExecutionLanes);
        Assert.Equal(2, checks.Count);
        Assert.All(checks, check =>
        {
            Assert.InRange(AcceptanceLaneDurationStore.ResolveSortSeconds(check), 1, 360);
            Assert.False(check.SelectedCosts!.Indivisible);
            Assert.Contains(FilterArguments(check).Chunk(2),
                pair => pair.SequenceEqual(new[] { "--filter-not-trait", "Category=External" }));
        });
        Assert.Equal(new[] { "Candidate.A", "Candidate.B", "Candidate.C", "Candidate.D" },
            checks.SelectMany(SelectedClasses).Order(StringComparer.Ordinal));
        var collection = Assert.Single(checks, check => SelectedClasses(check).Contains("Candidate.A"));
        Assert.Equal(new[] { "Candidate.A", "Candidate.B" }, SelectedClasses(collection));
        Assert.Equal(new[] { "common", "left" }, collection.ExclusiveResourceKeys);
        var obligationLane = Assert.Single(checks, check => SelectedClasses(check).Contains("Candidate.D"));
        Assert.Equal(new[] { "common", "left", "right" }, obligationLane.ExclusiveResourceKeys.Order(StringComparer.Ordinal));
        Assert.Equal("Candidate.D.Required", Assert.Single(plan.MethodFormResolutions).Selector);
        Assert.Equal("Candidate.D", Assert.Single(plan.ObligationClasses));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedMeasuredClassOrCollectionGetsItsOwnIndivisibleLaneAlongsideMixedCosts(bool collection)
    {
        var classes = new[]
        {
            new AcceptanceTestClassDescriptor("Candidate.A", collection ? "serial" : null),
            new AcceptanceTestClassDescriptor("Candidate.B", collection ? "serial" : null),
            new AcceptanceTestClassDescriptor("Candidate.C", null)
        };
        var plan = AcceptanceSelectedExecutionPlan.Create(Changes,
            ReverseDependencyTestSelection.Resolved(["A", "B", "C"]),
            [new("Balanced 1", string.Join('|', classes.Select(item => "FullyQualifiedName=" + item.FullName)), 300)],
            classes, [], [], costInputs: Costs(new()
            {
                ["Candidate.A"] = collection ? 250 : 500, ["Candidate.B"] = collection ? 250 : 100
            }));

        var checks = BuildChecks(plan.ExecutionLanes);
        var oversized = Assert.Single(checks, check => check.SelectedCosts!.Indivisible);
        Assert.Equal(500, AcceptanceLaneDurationStore.ResolveSortSeconds(oversized));
        Assert.Equal(collection ? new[] { "Candidate.A", "Candidate.B" } : new[] { "Candidate.A" }, SelectedClasses(oversized));
        var remainder = Assert.Single(checks, check => !ReferenceEquals(check, oversized));
        Assert.Equal(collection ? 100 : 200, AcceptanceLaneDurationStore.ResolveSortSeconds(remainder));
        Assert.InRange(AcceptanceLaneDurationStore.ResolveSortSeconds(remainder), 0, 360);
        Assert.False(remainder.SelectedCosts!.Indivisible);
        Assert.False(remainder.SelectedCosts.FallbackOversized);
        Assert.Equal(new[] { "Candidate.A", "Candidate.B", "Candidate.C" },
            checks.SelectMany(SelectedClasses).Order(StringComparer.Ordinal));
    }

    private static AcceptanceSelectedLaneCostInputs Costs(Dictionary<string, double> medians) =>
        new(medians, lane => lane.EstimatedSerialSeconds, new AcceptanceBalancedLanePoolSettings());

    private static IEnumerable<string> FilterArguments(GoalAcceptanceVerifier.AcceptanceManifestCheck check) =>
        AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(check.Arguments[^1]);

    private static IEnumerable<string> SelectedClasses(GoalAcceptanceVerifier.AcceptanceManifestCheck check) =>
        FilterArguments(check).Chunk(2).Where(pair => pair[0] == "--filter-class").Select(pair => pair[1]);
}
