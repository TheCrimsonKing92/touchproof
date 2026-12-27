namespace Mcg.AgentOrchestrator.Infrastructure;

public static class TreeBuildOutputStoreBudget
{
    // EntryBytes sums non-link file lengths. Read the census mean conservatively as 2.55 GiB.
    // Use the 26 observed entries as a day's working set: 26 * 2.55 = 66.3 GiB (census ~66.4 GB).
    // 80 GiB holds 31 mean entries, below the 48-entry cap.
    public const long DefaultMaxBytes = 80L * 1024 * 1024 * 1024;

    public static long Resolve(long? configuredBytes) => configuredBytes ?? DefaultMaxBytes;
}
