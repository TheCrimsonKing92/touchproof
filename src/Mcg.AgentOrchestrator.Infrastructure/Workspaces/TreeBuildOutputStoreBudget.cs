using System.Globalization;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static class TreeBuildOutputStoreBudget
{
    public const string SettingName = "MCG_TREE_OUTPUT_STORE_MAX_BYTES";

    // The observed 66.4 GB across 26 entries averaged about 2.55 GB per entry.
    // A 20 GiB budget holds about eight entries at that mean.
    public const long DefaultMaxBytes = 20L * 1024 * 1024 * 1024;

    public static long Resolve(Func<string, string?> lookup) =>
        long.TryParse(lookup(SettingName), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes >= 0
            ? bytes
            : DefaultMaxBytes;
}
