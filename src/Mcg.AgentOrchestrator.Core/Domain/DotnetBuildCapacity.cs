namespace Mcg.AgentOrchestrator.Core;

internal static class DotnetBuildCapacity
{
    // Invoke-WorkerBuildCheck.ps1 and Invoke-IsolatedDotnet.ps1 parse this literal.
    public const int BuildConcurrencySlotCount = 3;
}
