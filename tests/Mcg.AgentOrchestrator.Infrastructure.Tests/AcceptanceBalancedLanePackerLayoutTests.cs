using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure inputs, no host state.
public sealed class AcceptanceBalancedLanePackerLayoutTests
{
    [Fact]
    public void SixKnownClasses_PackLongestFirst_IndependentOfInputOrder()
    {
        var classes = "ABCDEF".Select(name => new AcceptanceTestClassDescriptor("Tests." + name, null)).ToArray();
        var medians = classes.Select((item, index) => (item.FullName, Seconds: 100d - index * 10))
            .ToDictionary(item => item.FullName, item => item.Seconds);
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 2 };
        var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, settings);
        Assert.Equal(["Balanced 1", "Balanced 2"], layout.Lanes.Select(lane => lane.Name));
        Assert.Equal(["Tests.A", "Tests.D", "Tests.E"], layout.Lanes[0].Members);
        Assert.Equal(["Tests.B", "Tests.C", "Tests.F"], layout.Lanes[1].Members);
        Assert.Equal([230d, 220d], layout.Lanes.Select(lane => lane.PredictedSeconds));
        var random = new Random(1701);
        for (var index = 0; index < 30; index++)
            Assert.Equal(JsonSerializer.Serialize(layout), JsonSerializer.Serialize(
                AcceptanceBalancedLanePacker.Pack(classes.OrderBy(_ => random.Next()).ToArray(), medians, settings)));
    }

    [Fact]
    public void EqualEstimates_UseOrdinalNames_AndKeepCollectionsTogether()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Tests.Z", null), new("Tests.A", null),
            new("Tests.B", "shared"), new("Tests.C", "shared")];
        var medians = classes.ToDictionary(item => item.FullName, _ => 10d);
        var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, new() { LaneCount = 2 });
        Assert.Equal(["Tests.B", "Tests.C"], layout.Lanes[0].Members);
        Assert.Equal(["Tests.A", "Tests.Z"], layout.Lanes[1].Members);
        Assert.All(layout.Lanes, lane => Assert.Equal(20, lane.PredictedSeconds));
    }

    [Fact]
    public void Expand_PackedLaneChecks_CarryPackerWallNotSerialTotal()
    {
        var classes = "ABCDEF".Select(name => new AcceptanceTestClassDescriptor("Tests." + name, null)).ToArray();
        var medians = classes.ToDictionary(item => item.FullName, _ => 100d);
        var modelInputs = classes.ToDictionary(item => item.FullName,
            _ => new AcceptanceLaneWallModel.Input(100, SlotHeldSeconds: 60, SlotCount: 4));
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 2 };
        var handWritten = new AcceptanceTestLane("Hand-written", "FullyQualifiedName=Tests.HandWritten", 42)
        {
            ExclusiveResourceKeys = ["host:fixture"]
        };
        var expansion = AcceptanceBalancedLaneExpander.Expand([handWritten],
            [.. classes, new("Tests.HandWritten", null)], medians, settings, modelInputs);
        var broadCheck = new GoalAcceptanceVerifier.AcceptanceManifestCheck { Name = "infrastructure tests" };
        var layout = Assert.IsType<AcceptanceBalancedLaneLayout>(expansion.Layout);
        Assert.Equal(settings.LaneCount, layout.Lanes.Count);

        Assert.All(layout.Lanes, prediction =>
        {
            var lane = expansion.Lanes.Single(lane => lane.Name == prediction.Name);
            var check = GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broadCheck, lane);
            Assert.Equal(prediction.PredictedWallSeconds, lane.PackerWallSeconds);
            Assert.Equal(prediction.PredictedWallSeconds, check.PackerWallSeconds);
            Assert.Equal(prediction.PredictedSeconds, check.EstimatedSerialSeconds);
            Assert.True(prediction.PredictedWallSeconds < check.EstimatedSerialSeconds);
        });

        var residual = expansion.Lanes.Single(lane => lane.Name == settings.ResidualLaneName);
        Assert.All(new[] { expansion.Lanes.Single(lane => lane.Name == handWritten.Name), residual }, lane =>
        {
            var check = GoalAcceptanceVerifier.BuildInfrastructureShardCheck(broadCheck, lane);
            Assert.Null(check.PackerWallSeconds);
            Assert.Equal(lane.EstimatedSerialSeconds, AcceptanceLaneDurationStore.ResolveSortSeconds(check));
        });
    }
}
