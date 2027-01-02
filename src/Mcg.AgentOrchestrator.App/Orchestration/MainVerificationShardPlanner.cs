namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record MainVerificationShardClass(string FullName, double EstimatedSeconds);

internal sealed record MainVerificationShardLanding(SelectedExecutionBackstopLanding Landing, DateTimeOffset RecordedAt);

internal sealed record MainVerificationShard(IReadOnlyList<string> Classes, double EstimatedSeconds);

internal sealed class MainVerificationShardPlanner
{
    internal IReadOnlyList<MainVerificationShard> Plan(
        IReadOnlyCollection<MainVerificationShardClass> inventory,
        IReadOnlyCollection<string> recentFailures,
        IReadOnlyCollection<MainVerificationShardLanding> landings,
        int laneCount,
        double targetSeconds,
        IReadOnlyDictionary<string, string>? projects = null,
        int? executorSlots = null,
        IReadOnlySet<string>? hostOnly = null)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(recentFailures);
        ArgumentNullException.ThrowIfNull(landings);
        ArgumentOutOfRangeException.ThrowIfLessThan(laneCount, 1);
        if (!double.IsFinite(targetSeconds) || targetSeconds <= 0)
            throw new ArgumentException("The target cost must be finite and positive.", nameof(targetSeconds));

        var inventoryNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in inventory)
        {
            ArgumentNullException.ThrowIfNull(entry, nameof(inventory));
            ValidateClassName(entry.FullName, nameof(inventory));
            if (!inventoryNames.Add(entry.FullName))
                throw new ArgumentException($"Duplicate inventory class name '{entry.FullName}'.", nameof(inventory));
            if (!double.IsFinite(entry.EstimatedSeconds) || entry.EstimatedSeconds < 0)
                throw new ArgumentException("Class costs must be finite and nonnegative.", nameof(inventory));
        }

        var failing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in recentFailures)
        {
            ValidateClassName(name, nameof(recentFailures));
            failing.Add(name);
        }

        var newestSkip = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var landing in landings)
        {
            ArgumentNullException.ThrowIfNull(landing, nameof(landings));
            ArgumentNullException.ThrowIfNull(landing.Landing, nameof(landings));
            foreach (var name in landing.Landing.SkippedClasses ?? [])
            {
                ValidateClassName(name, nameof(landings));
                if (!newestSkip.TryGetValue(name, out var previous) || landing.RecordedAt > previous)
                    newestSkip[name] = landing.RecordedAt;
            }
        }

        var ordered = inventory.Select(entry =>
        {
            var recentlyFailed = failing.Contains(entry.FullName);
            DateTimeOffset? lastSkippedAt = !recentlyFailed && newestSkip.TryGetValue(entry.FullName, out var recordedAt)
                ? recordedAt
                : null;
            return (Entry: entry, RecentlyFailed: recentlyFailed, LastSkippedAt: lastSkippedAt);
        })
            .OrderByDescending(item => item.RecentlyFailed)
            .ThenByDescending(item => item.LastSkippedAt)
            .ThenBy(item => item.Entry.FullName, StringComparer.Ordinal)
            .Select(item => item.Entry);

        if (projects is null || executorSlots is null)
            return Pack(ordered, laneCount, targetSeconds);

        ArgumentOutOfRangeException.ThrowIfLessThan(executorSlots.Value, 1, nameof(executorSlots));
        if (hostOnly is not null)
            foreach (var name in hostOnly)
                ValidateClassName(name, nameof(hostOnly));

        return MainVerificationProjectShardPacker.Pack(ordered.ToArray(), projects, laneCount,
            executorSlots.Value, targetSeconds, MainVerificationShardDeadlineBound.PerGateFixedSeconds, hostOnly);
    }

    private static void ValidateClassName(string name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Class names must contain a non-whitespace character.", parameterName);
    }

    internal static IReadOnlyList<MainVerificationShard> Pack(
        IEnumerable<MainVerificationShardClass> ordered, int laneCount, double targetSeconds)
    {
        var shards = new List<MainVerificationShard>();
        var classes = new List<MainVerificationShardClass>();
        double total = 0;
        double longestClass = 0;

        foreach (var entry in ordered)
        {
            if (entry.EstimatedSeconds > targetSeconds)
            {
                Flush();
                shards.Add(new(Array.AsReadOnly(new[] { entry.FullName }), entry.EstimatedSeconds));
                continue;
            }

            classes.Add(entry);
            // The last class assigned to any lane starts at or below the average load.
            var upperBound = (total + entry.EstimatedSeconds) / laneCount +
                Math.Max(longestClass, entry.EstimatedSeconds);
            if (upperBound > targetSeconds && PredictWall(classes, laneCount) > targetSeconds)
            {
                classes.RemoveAt(classes.Count - 1);
                Flush();
                classes.Add(entry);
            }
            total += entry.EstimatedSeconds;
            longestClass = Math.Max(longestClass, entry.EstimatedSeconds);
        }

        Flush();
        return shards.AsReadOnly();

        void Flush()
        {
            if (classes.Count == 0)
                return;

            shards.Add(new(Array.AsReadOnly(classes.Select(entry => entry.FullName).ToArray()),
                PredictWall(classes, laneCount)));
            classes.Clear();
            total = 0;
            longestClass = 0;
        }
    }

    internal static double PredictWall(IReadOnlyCollection<MainVerificationShardClass> classes, int laneCount)
    {
        var loads = new double[Math.Min(laneCount, classes.Count)];
        double largestLoad = 0;
        foreach (var entry in classes.OrderByDescending(entry => entry.EstimatedSeconds)
                     .ThenBy(entry => entry.FullName, StringComparer.Ordinal))
        {
            var leastLoaded = 0;
            for (var lane = 1; lane < loads.Length; lane++)
            {
                if (loads[lane] < loads[leastLoaded])
                    leastLoaded = lane;
            }

            loads[leastLoaded] += entry.EstimatedSeconds;
            largestLoad = Math.Max(largestLoad, loads[leastLoaded]);
        }

        return largestLoad;
    }
}
