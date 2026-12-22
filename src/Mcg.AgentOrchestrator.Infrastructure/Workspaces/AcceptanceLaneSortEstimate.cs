namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceLaneSortEstimate
{
    internal static double ResolveClassSeconds(string name, IReadOnlyDictionary<string, double> classMedians,
        Func<double> laneSeconds, int laneClassCount, out bool isFallback)
    {
        isFallback = !TryGetClassMedian(name, classMedians, out var seconds);
        if (!isFallback) return seconds;

        var estimate = laneSeconds();
        return double.IsFinite(estimate) && estimate >= 0 ? estimate / laneClassCount : 0;
    }

    internal static bool TryGetClassMedian(string name, IReadOnlyDictionary<string, double> classMedians,
        out double seconds) =>
        classMedians.TryGetValue(name, out seconds) && double.IsFinite(seconds) && seconds >= 0;

    internal static double Resolve(
        double? currentHashMedian,
        IReadOnlyList<double> nameSamples,
        double manifestEstimate,
        double? packerWallSeconds = null)
    {
        if (currentHashMedian is { } observed && double.IsFinite(observed) && observed > 0)
        {
            return observed;
        }

        if (packerWallSeconds is { } wall && double.IsFinite(wall) && wall > 0)
        {
            return wall;
        }

        Span<double> validSamples = stackalloc double[nameSamples.Count];
        var count = 0;
        for (var index = 0; index < nameSamples.Count; index++)
        {
            var seconds = nameSamples[index];
            if (double.IsFinite(seconds) && seconds > 0)
            {
                validSamples[count++] = seconds;
            }
        }

        if (count < AcceptanceLaneDurationStore.MinimumSamples)
        {
            return manifestEstimate;
        }

        var ordered = validSamples[..count];
        ordered.Sort();
        var middle = count / 2;
        return count % 2 == 1
            ? ordered[middle]
            : (ordered[middle - 1] + ordered[middle]) / 2d;
    }
}

internal sealed record AcceptanceSelectedLaneCosts(
    IReadOnlyDictionary<string, double> ClassSeconds, bool SingleGroup = false, IReadOnlySet<string>? FallbackClasses = null)
{
    internal double Seconds { get; } = ClassSeconds.Values.Sum();
    internal bool Indivisible => SingleGroup && Seconds > AcceptanceBalancedLanePacker.SelectedTargetSeconds &&
        ClassSeconds.Where(item => !IsFallback(item.Key)).Sum(item => item.Value) > AcceptanceBalancedLanePacker.SelectedTargetSeconds;
    internal bool FallbackOversized => SingleGroup && Seconds > AcceptanceBalancedLanePacker.SelectedTargetSeconds && !Indivisible;

    internal bool IsFallback(string className) => FallbackClasses?.Contains(className) == true;

    internal AcceptanceSelectedLaneCosts Without(IReadOnlyList<string> removed) =>
        removed.Count == 0 ? this : new(
            ClassSeconds.Where(item => !removed.Contains(item.Key, StringComparer.Ordinal))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal), SingleGroup,
            FallbackClasses?.Except(removed, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal));
}
