namespace Mcg.AgentOrchestrator.Infrastructure;

public static class AcceptanceShardConcurrencyBudget
{
    public const string HalfHostLaneVariable = "MCG_ACCEPTANCE_HALF_HOST_LANES";

    public static int Resolve(int maxConcurrentShards, int coreBudget, bool halfHost)
    {
        var unheld = Math.Min(maxConcurrentShards, coreBudget);
        return halfHost ? Math.Max(1, (int)(((long)unheld + 1) / 2)) : unheld;
    }

    internal static bool HalfHostFromEnvironment() =>
        IsHalfHost(Environment.GetEnvironmentVariable(HalfHostLaneVariable));

    internal static bool IsHalfHost(string? value) => value == "1";
}
