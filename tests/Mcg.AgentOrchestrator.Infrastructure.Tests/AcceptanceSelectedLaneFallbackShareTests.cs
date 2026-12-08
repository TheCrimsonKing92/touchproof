using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AcceptanceSelectedExecutionFixture;

public sealed class AcceptanceSelectedLaneFallbackShareTests
{
    [Fact]
    public void TwentyUnmeasuredClassesShareTheFortyClassSourceLaneEstimate()
    {
        var classes = Enumerable.Range(1, 40)
            .Select(index => new AcceptanceTestClassDescriptor($"Candidate.C{index:00}", null)).ToArray();
        var selected = classes.Take(20).Select(item => item.FullName).ToArray();
        var plan = CreatePlan(classes, selected, 756.5, new());

        Assert.Equal(new[] { "Balanced 1" }, plan.RepackedSourceLanes);
        var checks = BuildChecks(plan.ExecutionLanes);
        Assert.InRange(checks.Count, 2, 3);
        Assert.Equal(selected, checks.SelectMany(SelectedClasses).Order(StringComparer.Ordinal));
        Assert.All(checks, check =>
        {
            var costs = Assert.IsType<AcceptanceSelectedLaneCosts>(check.SelectedCosts);
            Assert.InRange(costs.Seconds, 0, 360);
            Assert.False(costs.Indivisible);
            Assert.False(costs.FallbackOversized);
            Assert.All(SelectedClasses(check), name =>
            {
                Assert.Equal(756.5 / 40, costs.ClassSeconds[name]);
                Assert.True(costs.IsFallback(name));
            });
        });
    }

    [Theory]
    [InlineData(false, 0, 400, false)]
    [InlineData(true, 360, 400, false)]
    [InlineData(true, 361, 401, true)]
    public void OversizedGroupStaysWholeAndOnlyMeasuredSecondsCanMakeItIndivisible(
        bool collection, double measuredSeconds, double expectedSeconds, bool indivisible)
    {
        AcceptanceTestClassDescriptor[] classes =
        [new("Candidate.A", collection ? "serial" : null), new("Candidate.B", collection ? "serial" : null),
            new("Candidate.Other", null)];
        var medians = new Dictionary<string, double> { ["Candidate.Other"] = 1 };
        if (collection) medians.Add("Candidate.B", measuredSeconds);
        else medians.Add("Candidate.B", 1);

        var plan = CreatePlan(classes, classes.Select(item => item.FullName).ToArray(), collection ? 120 : 1200, medians);
        var checks = BuildChecks(plan.ExecutionLanes);
        Assert.Equal(2, checks.Count);
        var oversized = Assert.Single(checks, check => SelectedClasses(check).Contains("Candidate.A"));
        Assert.Equal(collection ? new[] { "Candidate.A", "Candidate.B" } : ["Candidate.A"], SelectedClasses(oversized));
        Assert.Equal(expectedSeconds, AcceptanceLaneDurationStore.ResolveSortSeconds(oversized));
        Assert.Equal(indivisible, oversized.SelectedCosts!.Indivisible);
        Assert.Equal(!indivisible, oversized.SelectedCosts.FallbackOversized);
        var line = AcceptanceLaneDurationStore.FormatLaneDuration(oversized, expectedSeconds, execution: null);
        Assert.EndsWith(indivisible ? "indivisible=true" : "indivisible=false fallback_oversized=true", line);
        Assert.Equal(classes.Select(item => item.FullName), checks.SelectMany(SelectedClasses).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void NonFiniteLaneEstimateProducesZeroFallbackShare(double laneSeconds)
    {
        const string name = "Candidate.A";
        var plan = CreatePlan([new(name, null)], [name], laneSeconds, new());
        var costs = Assert.IsType<AcceptanceSelectedLaneCosts>(Assert.Single(plan.ExecutionLanes).SelectedCosts);
        Assert.Equal(0d, costs.ClassSeconds[name]);
        Assert.True(costs.IsFallback(name));
    }

    private static AcceptanceSelectedExecutionPlan CreatePlan(AcceptanceTestClassDescriptor[] classes,
        string[] selected, double laneSeconds, Dictionary<string, double> medians) =>
        AcceptanceSelectedExecutionPlan.Create(Changes, ReverseDependencyTestSelection.Resolved(selected),
            [new("Balanced 1", string.Join('|', classes.Select(item => "FullyQualifiedName=" + item.FullName)), laneSeconds)],
            classes, [], [], costInputs: new(medians, lane => lane.EstimatedSerialSeconds, new AcceptanceBalancedLanePoolSettings()));

    private static IEnumerable<string> SelectedClasses(GoalAcceptanceVerifier.AcceptanceManifestCheck check) =>
        AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(check.Arguments[^1]).Chunk(2)
            .Where(pair => pair[0] == "--filter-class").Select(pair => pair[1]);
}
