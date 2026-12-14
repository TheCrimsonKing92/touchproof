using System.Text.Json;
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

    [Fact]
    public void RepackRecordsWallModelPredictionForEachSelectedLane()
    {
        AcceptanceTestClassDescriptor[] classes =
        [new("Candidate.A", "serial"), new("Candidate.B", "serial"), new("Candidate.C", null),
            new("Candidate.D", null), new("Candidate.E", null), new("Candidate.F", null)];
        var selected = classes.Select(item => item.FullName).ToArray();
        var medians = classes.ToDictionary(item => item.FullName, item => item.Collection is null ? 100d : 150d);
        var inputs = medians.ToDictionary(item => item.Key,
            item => new AcceptanceLaneWallModel.Input(item.Value, SlotHeldSeconds: 80, SlotCount: 2));

        var plan = CreatePlan(classes, selected, 700, medians, () => inputs);

        Assert.Equal(plan.ExecutionLanes.Select(lane => lane.Name), plan.SelectedLanePredictions.Select(lane => lane.LaneName));
        Assert.Equal(new[] { "Candidate.A", "Candidate.B" },
            plan.ExecutionLanes[0].SelectedCosts!.ClassSeconds.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "Candidate.C", "Candidate.D", "Candidate.E" },
            plan.ExecutionLanes[1].SelectedCosts!.ClassSeconds.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(new[] { 300d, 120d, 100d }, plan.SelectedLanePredictions.Select(lane => lane.PredictedWallSeconds));

        var legacyPlan = CreatePlan(classes, selected, 700, medians);
        Assert.Equal(new[] { 300d, 300d, 100d }, legacyPlan.SelectedLanePredictions.Select(lane => lane.PredictedWallSeconds));
    }

    [Fact]
    public void LanePlanSerializesSelectedLanePredictionsOnlyWhenRepacked()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Candidate.A", null), new("Candidate.B", null)];
        AcceptanceTestLane[] baseline = [new("Balanced 1", "FullyQualifiedName=Candidate.A|FullyQualifiedName=Candidate.B")];
        var selected = classes.Select(item => item.FullName).ToArray();

        using var repacked = JsonDocument.Parse(ObservePlan(240).ToJson());
        var predictions = repacked.RootElement.GetProperty("selectedExecution").GetProperty("selectedLanePredictions");
        Assert.Collection(predictions.EnumerateArray(),
            lane => AssertPrediction(lane, "Balanced selected 1", 240),
            lane => AssertPrediction(lane, "Balanced selected 2", 240));

        using var unchanged = JsonDocument.Parse(ObservePlan(180).ToJson());
        var unchangedSelection = unchanged.RootElement.GetProperty("selectedExecution");
        Assert.True(unchangedSelection.GetProperty("applied").GetBoolean());
        Assert.False(unchangedSelection.TryGetProperty("selectedLanePredictions", out _));

        AcceptanceGateLanePlan ObservePlan(double classSeconds)
        {
            var session = new AcceptanceSelectedExecutionSession(AcceptanceSelectedExecutionMode.Enforce,
                "in-memory-candidate", Changes, read: (_, _) => new(ReverseDependencyTestSelection.Resolved(selected), classes, []));
            var costs = new AcceptanceSelectedLaneCostInputs(selected.ToDictionary(name => name, _ => classSeconds),
                lane => lane.EstimatedSerialSeconds, new AcceptanceBalancedLanePoolSettings())
            {
                ModelInputs = () => new Dictionary<string, AcceptanceLaneWallModel.Input>()
            };
            var execution = session.Transform(baseline, [], () => costs);
            return session.Observe(new(AcceptanceGateLanePlan.CurrentSchemaVersion, "attempt",
                execution.Select(lane => lane.Name).ToArray(), []));
        }

        static void AssertPrediction(JsonElement lane, string name, double seconds)
        {
            Assert.Equal(name, lane.GetProperty("laneName").GetString());
            Assert.Equal(seconds, lane.GetProperty("predictedWallSeconds").GetDouble());
        }
    }

    private static AcceptanceSelectedExecutionPlan CreatePlan(AcceptanceTestClassDescriptor[] classes,
        string[] selected, double laneSeconds, Dictionary<string, double> medians,
        Func<IReadOnlyDictionary<string, AcceptanceLaneWallModel.Input>>? modelInputs = null) =>
        AcceptanceSelectedExecutionPlan.Create(Changes, ReverseDependencyTestSelection.Resolved(selected),
            [new("Balanced 1", string.Join('|', classes.Select(item => "FullyQualifiedName=" + item.FullName)), laneSeconds)],
            classes, [], [], costInputs: new(medians, lane => lane.EstimatedSerialSeconds, new AcceptanceBalancedLanePoolSettings())
            { ModelInputs = modelInputs });

    private static IEnumerable<string> SelectedClasses(GoalAcceptanceVerifier.AcceptanceManifestCheck check) =>
        AcceptanceCheckCommandBuilder.TranslateResolvedLaneFilter(check.Arguments[^1]).Chunk(2)
            .Where(pair => pair[0] == "--filter-class").Select(pair => pair[1]);
}
