namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainVerificationProjectShardPacker
{
    internal static IReadOnlyList<MainVerificationShard> Pack(
        IReadOnlyList<MainVerificationShardClass> ordered,
        IReadOnlyDictionary<string, string> projects,
        int hostLanes, int executorSlots, double targetSeconds, double fixedSeconds,
        IReadOnlySet<string>? hostOnly = null)
    {
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var groups = new Dictionary<string, List<MainVerificationShardClass>>(StringComparer.OrdinalIgnoreCase);
        var small = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in ordered)
        {
            positions.Add(entry.FullName, positions.Count);
            if (hostOnly?.Contains(entry.FullName) == true)
            {
                small.Add(entry.FullName);
                continue;
            }

            if (!projects.TryGetValue(entry.FullName, out var project) || string.IsNullOrWhiteSpace(project))
                throw new ArgumentException($"Missing project for class '{entry.FullName}'.", nameof(projects));

            if (!groups.TryGetValue(project, out var classes))
                groups.Add(project, classes = []);
            classes.Add(entry);
        }

        var shards = new List<MainVerificationShard>();
        foreach (var classes in groups.Values)
        {
            if (MainVerificationShardPlanner.PredictWall(classes, executorSlots) < fixedSeconds)
                small.UnionWith(classes.Select(entry => entry.FullName));
            else
                shards.AddRange(MainVerificationShardPlanner.Pack(classes, executorSlots, targetSeconds));
        }

        var pool = ordered.Where(entry => small.Contains(entry.FullName));
        shards.AddRange(MainVerificationShardPlanner.Pack(pool, hostLanes, targetSeconds));
        // Pack preserves each subsequence, so its first class has the earliest position.
        return shards.OrderBy(shard => positions[shard.Classes[0]]).ToArray();
    }
}
