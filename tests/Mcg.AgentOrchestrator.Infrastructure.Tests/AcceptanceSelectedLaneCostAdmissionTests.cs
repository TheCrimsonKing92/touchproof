using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AcceptanceSelectedExecutionFixture;

public sealed class AcceptanceSelectedLaneCostAdmissionTests
{
    [Theory]
    [InlineData("Chaos gate")]
    [InlineData("Balanced 1")]
    public void RetainedFloorUsesClassCostsAndRunsItsOriginalFilter(string floorName)
    {
        var floor = new AcceptanceTestLane(floorName,
            "(FullyQualifiedName=Candidate.A|FullyQualifiedName=Candidate.B)&Category!=External", 400);
        var narrowed = new AcceptanceTestLane("Balanced 2", "FullyQualifiedName=Candidate.C");
        var plan = AcceptanceSelectedExecutionPlan.Create(Changes, ReverseDependencyTestSelection.Resolved(["C"]),
            [floor, narrowed], [new("Candidate.A", null), new("Candidate.B", null), new("Candidate.C", null)],
            [floorName], [], costInputs: new(new Dictionary<string, double> { ["Candidate.A"] = 40, ["Candidate.C"] = 25 },
                lane => lane.EstimatedSerialSeconds, new AcceptanceBalancedLanePoolSettings()));

        var retained = Assert.Single(plan.ExecutionLanes, lane => lane.Name == floorName);
        Assert.Equal(floor.Filter, retained.Filter);
        Assert.False(retained.AllowsEmptySelection);
        Assert.Empty(plan.RepackedSourceLanes);
        var check = Assert.Single(BuildChecks(plan.ExecutionLanes), check => check.Name.EndsWith(": " + floorName, StringComparison.Ordinal));
        Assert.Equal(240d, AcceptanceLaneDurationStore.ResolveSortSeconds(check));
    }

    [Fact]
    public void SelectedClassSumOverridesFullLaneOrderAndUsesSourceLaneFallback()
    {
        var lanes = new AcceptanceTestLane[]
        {
            new("First", "FullyQualifiedName=Candidate.A|FullyQualifiedName=Candidate.Unselected", 900),
            new("Second", "FullyQualifiedName=Candidate.B|FullyQualifiedName=Candidate.C|FullyQualifiedName=Candidate.Unknown", 70)
        };
        var classes = new[] { "A", "Unselected", "B", "C", "Unknown" }
            .Select(name => new AcceptanceTestClassDescriptor("Candidate." + name, null)).ToArray();
        var medians = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["Candidate.A"] = 50, ["Candidate.Unselected"] = 850,
            ["Candidate.B"] = 30, ["Candidate.C"] = 20
        };
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var original = BuildChecks(lanes);
            using (AcceptanceLaneDurationStore.PushRecordingScope(root))
            {
                for (var sample = 0; sample < AcceptanceLaneDurationStore.MinimumSamples; sample++)
                {
                    var second = original.Single(check => check.Name.EndsWith(": Second", StringComparison.Ordinal));
                    AcceptanceLaneDurationStore.Record(second, new(second.Name, true, 0, null), TimeSpan.FromSeconds(400));
                }
                AcceptanceLaneDurationStore.Flush();
            }

            using var scope = AcceptanceLaneDurationStore.PushRecordingScope(root);
            Assert.Equal(new[] { 900d, 400d }, original.Select(AcceptanceLaneDurationStore.ResolveSortSeconds));
            var plan = AcceptanceSelectedExecutionPlan.Create(Changes,
                ReverseDependencyTestSelection.Resolved(["A", "B", "C", "Unknown", "B"]),
                lanes, classes, [], [], costInputs: new(medians, source =>
                    AcceptanceLaneDurationStore.ResolveSortSeconds(original.Single(check =>
                        check.Name.EndsWith(": " + source.Name, StringComparison.Ordinal)))));
            var selected = BuildChecks(plan.ExecutionLanes);

            Assert.Equal(new[] { 50d, 50d + 400d / 3 }, selected.Select(AcceptanceLaneDurationStore.ResolveSortSeconds));
            Assert.Equal(new[] { 1, 0 }, LocalAdmissionOrder.Order(selected, remoteEligibleKeys: null).Select(shard => shard.Index));
            Assert.Equal(new[] { 1, 0 }, RemoteLaneEarlyOffer.Order(selected).Select(shard => shard.Index));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
