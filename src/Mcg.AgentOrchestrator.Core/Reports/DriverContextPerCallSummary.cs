namespace Mcg.AgentOrchestrator.Core;

public sealed record DriverContextPerCallSummary(long Target, int Calls, decimal? Median, decimal? Maximum,
    int? AboveTarget, int UnknownSegments)
{
    public const long DefaultTarget = 400000;

    public static DriverContextPerCallSummary Create(IEnumerable<DriverUsageSegment> segments, long target)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target);

        var sizes = new List<decimal>();
        var unknownSegments = 0;
        foreach (var segment in segments)
        {
            if (segment.Tokens is { Input: >= 0 and long input, CachedInput: >= 0 and long reads, CacheWrite: >= 0 and long writes })
                sizes.Add((decimal)input + reads + writes);
            else
                unknownSegments++;
        }

        if (sizes.Count == 0)
            return new(target, 0, null, null, null, unknownSegments);

        sizes.Sort();
        // For an odd count both middle indices identify the same call.
        var median = (sizes[(sizes.Count - 1) / 2] + sizes[sizes.Count / 2]) / 2;
        return new(target, sizes.Count, median, sizes[^1], sizes.Count(size => size > target), unknownSegments);
    }
}
