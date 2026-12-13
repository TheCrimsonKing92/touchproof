using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: immutable manifest/source/history reads; no shared state is changed.
public sealed class RemainderPoolPlacementTests
{
    [Fact]
    public void LocalResidualPartitionComplementsFocusedConstraintFilters()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "config", "acceptance-manifest.json")));
        var partitions = manifest.RootElement.GetProperty("engine").GetProperty("localTestPartitions");
        var residual = FindLocalResidualPartition(partitions);
        var residualName = residual.GetProperty("name").GetString();
        var remainingFilter = Assert.Single(residual.GetProperty("additionalFilters").EnumerateArray()).GetString()!;
        var remainingTerms = remainingFilter.Split('&');
        Assert.Contains("Category!=HostIntegration", remainingTerms);
        var focused = partitions.EnumerateArray().Where(partition => partition.GetProperty("name").GetString() != residualName)
            .SelectMany(partition => partition.GetProperty("additionalFilters").EnumerateArray())
            .SelectMany(filter => filter.GetString()!.Split('&'))
            .Where(term => term.StartsWith("Isolation=", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(focused);
        Assert.Equal(focused.Select(term => term.Replace("Isolation=", "Isolation!=", StringComparison.Ordinal)).Order(),
            remainingTerms.Where(term => term.StartsWith("Isolation!=", StringComparison.Ordinal)).Order());
    }

    [Fact]
    public void ResolveIdentity_OnlyLaneCountChanges_KeepTheSameCoverage()
    {
        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Load(root);
        var copy = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "config", "acceptance-manifest.json")))!;
        copy["engine"]!["balancedLanePool"]!["laneCount"] = 4;
        var four = AcceptanceGateEngineSettings.Parse(copy.ToJsonString());
        Assert.Equal(8, settings.BalancedLanePool!.LaneCount);
        Assert.Equal(4, four.BalancedLanePool!.LaneCount);

        var identity = AcceptanceInfrastructureLaneResolver.ResolveIdentity(settings, root);
        var smallerIdentity = AcceptanceInfrastructureLaneResolver.ResolveIdentity(four, root);
        Assert.Equal(JsonSerializer.Serialize(identity.Lanes), JsonSerializer.Serialize(smallerIdentity.Lanes));
        Assert.Null(identity.Layout);
        Assert.Single(identity.Lanes, lane => lane.Name == settings.BalancedLanePool.ResidualLaneName);
        Assert.Single(identity.Lanes, lane => lane.Name.StartsWith(settings.BalancedLanePool.LaneNamePrefix + " ",
            StringComparison.Ordinal));
    }
}
