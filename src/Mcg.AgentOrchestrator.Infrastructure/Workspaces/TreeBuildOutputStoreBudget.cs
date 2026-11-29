namespace Mcg.AgentOrchestrator.Infrastructure;

public static class TreeBuildOutputStoreBudget
{
    // The observed 66.4 GB across 26 entries averaged about 2.55 GB per entry.
    // A 20 GiB budget holds about eight entries at that mean.
    public const long DefaultMaxBytes = 20L * 1024 * 1024 * 1024;

    public static long Resolve(long? configuredBytes) => configuredBytes ?? DefaultMaxBytes;
}
