using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceAdmissionPathSet
{
    internal static readonly TimeSpan AdmissionTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ProgressStallWindow = AcceptanceLaneStallPolicy.StallLimit;
    // The watchdog uses this elapsed ceiling to bound its activation probe observation window.
    internal static readonly TimeSpan CompletionTimeout = TimeSpan.FromMinutes(60);

    private static readonly string[] Prefixes =
    [
        "AcceptanceHolder", "LegacyAcceptanceHolder", "ConductorParallelAcceptanceAttempt",
        "ConductorGroupedGateAttempt", "ConductorLiveGroupedGateCount", "ConductorOrphanGateAttemptAdoption",
        "OwnedChildAttemptCoordinator", "ConductorBatchLoop.LiveAcceptanceAdmission",
        "ConductorBatchLoop.ParallelAcceptanceAdmission", "ConductorBatchLoop.FallbackAcceptance",
        "AcceptanceJobCustodian", "DurableAcceptanceJob",
        "ConductorDriver.CohortGateRetirement",
        "ConductorDriver.GroupedGateAttempts", "ConductorDriver.MergeTrains",
        "StorageRetentionMaintenance.AcceptanceHolders"
    ];

    internal static bool Touches(IEnumerable<string> changedPaths) => changedPaths.Any(path =>
    {
        var normalized = path.Replace('\\', '/').Trim();
        if (!normalized.StartsWith("src/Mcg.AgentOrchestrator.App/Orchestration/", StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith("src/Mcg.AgentOrchestrator.Execution/Processes/", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = normalized[(normalized.LastIndexOf('/') + 1)..];
        return Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    });
}
