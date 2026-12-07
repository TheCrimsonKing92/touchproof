using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static AcceptanceSelectedExecutionFixture;

public sealed class AcceptanceSelectedLaneCostAdmissionTests
{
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

            Assert.Equal(new[] { 50d, 450d }, selected.Select(AcceptanceLaneDurationStore.ResolveSortSeconds));
            Assert.Equal(new[] { 1, 0 }, LocalAdmissionOrder.Order(selected, remoteEligibleKeys: null).Select(shard => shard.Index));
            Assert.Equal(new[] { 1, 0 }, RemoteLaneEarlyOffer.Order(selected).Select(shard => shard.Index));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
