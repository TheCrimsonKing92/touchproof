using Xunit;

namespace Mcg.ConductorHeapOwnerReport.Tests;

public sealed class ConductorHeapOwnerAttributionTests
{
    [Fact]
    public void CountsSharedSubtreesAndDuplicateInstancesExactly()
    {
        var graph = new HeapGraph(
            [
                new("OwnerA", 10, 0, 4),
                new("OwnerB", 20, 4, 2),
                new("Mcg.AgentOrchestrator.Core.GoalSnapshot", 30, 6, 2, GoalRetention: GoalRetention.Terminal),
                new("Branch1", 40, 8, 1),
                new("Branch2", 50, 9, 1),
                new("DiamondTarget", 60, 10, 1),
                new("System.String", 12, StringContents: "same object"),
                new("System.String", 16, StringContents: "duplicate"),
                new("System.String", 16, StringContents: "duplicate"),
                new("Unreachable", 10_000)
            ],
            [2, 2, 6, 7, 6, 8, 3, 4, 5, 5, 2],
            [0, 1],
            HasStringContents: true);

        string report = new ConductorHeapOwnerAttribution(new SyntheticHeapGraphReader(graph)).Report("unused", 20);

        Assert.Contains("Reachable bytes: 254\nReachable objects: 9\n", report, StringComparison.Ordinal);
        Assert.Contains("206\t6\tOwnerA\n180\t4\tfull goal snapshots (terminal)\n36\t2\tOwnerB\n12\t1\tshared (synthetic root)\n",
            report, StringComparison.Ordinal);
        Assert.Contains("16\t1\tOwnerA\n16\t1\tOwnerB\n12\t1\tshared (synthetic root)\n", report, StringComparison.Ordinal);
        Assert.Contains("Duplicate string redundant instances: 1\nDuplicate string redundant bytes: 16\n", report, StringComparison.Ordinal);
        Assert.Contains("16\t1\t\"duplicate\"\tOwnerA, OwnerB\n", report, StringComparison.Ordinal);
        Assert.DoesNotContain("Unreachable", report, StringComparison.Ordinal);
        Assert.DoesNotContain("same object", report, StringComparison.Ordinal);
    }
}
