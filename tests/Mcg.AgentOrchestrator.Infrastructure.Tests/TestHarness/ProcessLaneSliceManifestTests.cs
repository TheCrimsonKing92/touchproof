using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reads repository files; negative controls mutate only in-memory JSON.
public sealed class ProcessLaneSliceManifestTests
{
    private static readonly string[] RetiredLanes = ["Worker shell", "Worker sandbox planner"];
    private static readonly string[] MovedTypes = ["WorkerShellTests", "WorkerSandboxCapabilityPlannerTests"];

    [Fact]
    public void Manifest_MovedLanesRetired_HasNoViolations()
    {
        var manifest = ReadManifest();
        Assert.Empty(Violations(manifest));

        var root = InfrastructureTestSupport.FindRepositoryRoot();
        var settings = AcceptanceGateEngineSettings.Parse(manifest.ToJsonString());
        var shardedClasses = AcceptanceInfrastructureLaneResolver.ResolveClassCensus(settings, root);
        var executionClasses = AcceptanceTestClassSourceScanner.ScanProject(root, AcceptancePolicyShardPlanner.ExecutionTestsProject);
        Assert.NotEmpty(shardedClasses);
        foreach (var name in MovedTypes)
        {
            Assert.Contains(executionClasses, item => item.FullName == name);
            Assert.DoesNotContain(shardedClasses, item => item.FullName == name);
        }
    }

    [Fact]
    public void Manifest_RetiredLaneRestored_ReportsViolation()
    {
        var manifest = ReadManifest().DeepClone();
        manifest["engine"]!["infrastructureTestLanes"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "Worker shell",
            ["filter"] = "FullyQualifiedName~WorkerShellTests",
            ["estimatedSerialSeconds"] = 8.6
        });

        Assert.Contains(Violations(manifest), violation =>
            violation.Contains("Worker shell", StringComparison.Ordinal));
    }

    private static JsonNode ReadManifest() => JsonNode.Parse(File.ReadAllText(Path.Combine(
        InfrastructureTestSupport.FindRepositoryRoot(), "config", "acceptance-manifest.json")))!;

    private static IReadOnlyList<string> Violations(JsonNode manifest)
    {
        var violations = new List<string>();
        var engine = manifest["engine"]!.AsObject();
        var infrastructureLanes = engine["infrastructureTestLanes"]!.AsArray();
        var settings = AcceptanceGateEngineSettings.Parse(manifest.ToJsonString());
        var resolved = AcceptanceLaneMembership.ResolveOwnedCollections(settings.InfrastructureTestLanes,
            AcceptanceTestClassSourceScanner.Scan(InfrastructureTestSupport.FindRepositoryRoot()));
        foreach (var lane in infrastructureLanes)
        {
            var name = lane!["name"]!.GetValue<string>();
            if (RetiredLanes.Contains(name, StringComparer.Ordinal))
                violations.Add($"Retired lane remains: {name}.");
        }

        var laneNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in engine.Where(property =>
                     property.Key.EndsWith("TestLanes", StringComparison.Ordinal)))
        {
            foreach (var lane in property.Value!.AsArray())
            {
                var name = lane!["name"]!.GetValue<string>();
                laneNames.Add(name);
                var filter = lane["filter"]?.GetValue<string>() ??
                    resolved.SingleOrDefault(item => item.Name == name)?.Filter;
                if (string.IsNullOrWhiteSpace(filter))
                {
                    violations.Add($"Lane {name} has no resolved filter.");
                    continue;
                }
                foreach (var typeName in MovedTypes)
                {
                    if (filter.Contains(typeName, StringComparison.Ordinal))
                        violations.Add($"Lane {name} still filters {typeName}.");
                }
            }
        }

        foreach (var partition in engine["localTestPartitions"]!.AsArray())
        {
            var partitionName = partition!["name"]!.GetValue<string>();
            foreach (var lane in partition["laneNames"]!.AsArray())
            {
                var name = lane!.GetValue<string>();
                if (!laneNames.Contains(name))
                    violations.Add($"Partition {partitionName} names unknown lane {name}.");
                if (partitionName == "WorkerDispatch" && RetiredLanes.Contains(name, StringComparer.Ordinal))
                    violations.Add($"WorkerDispatch still names retired lane {name}.");
            }
        }

        return violations;
    }
}
