namespace Mcg.AgentOrchestrator.Infrastructure;

// The gate passes only surviving lanes. Recover declared membership before applying
// the same change filter, without running the duration-based packer a second time.
internal sealed class AcceptanceBuildSystemGatedClasses
{
    private readonly Dictionary<string, string> _excluded = new(StringComparer.Ordinal);
    private readonly (string Name, Func<string, bool> Includes)[] _gated;

    internal AcceptanceBuildSystemGatedClasses(IReadOnlyList<AcceptanceTestLane>? skippedLanes)
    {
        _gated = (skippedLanes ?? []).Where(lane => lane.RequiresBuildSystemChange)
            .OrderBy(lane => lane.Name, StringComparer.Ordinal)
            .Select(lane => (lane.Name, AcceptanceLaneMembership.CreateClassMatcher(lane))).ToArray();
    }

    internal static IReadOnlyList<AcceptanceTestLane> SkippedLanes(AcceptanceGateEngineSettings? settings,
        IReadOnlyList<AcceptanceTestClassDescriptor> classes, IReadOnlyList<AcceptanceTestLane> received,
        IReadOnlyList<string> changes)
    {
        if (settings is null || received.Any(lane => lane.RequiresBuildSystemChange)) return [];
        var declared = AcceptanceLaneMembership.ResolveOwnedCollections(settings.InfrastructureTestLanes, classes)
            .Where(lane => lane.RequiresBuildSystemChange).ToList();
        if (settings.BalancedLanePool is { } pool)
        {
            foreach (var constraint in pool.IsolationConstraints ?? [])
            {
                if (!constraint.RequiresBuildSystemChange) continue;
                var members = classes.Where(item => item.Constraint == constraint.Name)
                    .Select(item => item.FullName).ToArray();
                if (members.Length > 0)
                    declared.Add(AcceptanceBalancedLaneExpander.CreateMemberLane($"{constraint.Name} 1",
                        members, pool, constraint.ExclusiveResourceKeys, requiresBuildSystemChange: true));
            }
        }
        declared.RemoveAll(candidate => received.Any(lane => lane.Name == candidate.Name));
        var eligible = AcceptancePolicyShardPlanner.SelectInfrastructureTestLanes(declared, changes,
            PolicyShardPlan.Scoped("build-system lane eligibility", new HashSet<string>()));
        return declared.Except(eligible).ToArray();
    }

    internal bool TryExclude(string name)
    {
        foreach (var lane in _gated)
        {
            if (!lane.Includes(name)) continue;
            _excluded.TryAdd(name, lane.Name);
            return true;
        }
        return false;
    }

    internal IEnumerable<AcceptanceSelectedExecutionLane> Records() =>
        _excluded.OrderBy(pair => pair.Key, StringComparer.Ordinal).GroupBy(pair => pair.Value)
            .Select(group => new AcceptanceSelectedExecutionLane(group.Key, "build-system-gated", [],
                group.Select(pair => pair.Key).ToArray(), null,
                AcceptanceGateLaneSkip.NoBuildSystemChange, AcceptanceGateLaneSkip.NoBuildSystemChange));
}
