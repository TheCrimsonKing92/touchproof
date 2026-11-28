namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceLifecycleEventFormatter
{
    internal static string Format(string goalPrefix, int slotIndex, string result, string attemptId, int tick) =>
        $"ACCEPTANCE goal={goalPrefix} slot=slot-{slotIndex} result={result} attempt={attemptId} tick={tick}";

    internal static string FormatAdmissionDeferrals(int tick, int configuredWidth, int deferredCount) =>
        $"ADMISSION tick={tick} result=deferred reason=parallel-acceptance-slot-cap cap={configuredWidth} deferred={deferredCount}";

    internal static string FormatOutcomeToken(ConductorParallelAcceptanceAttemptOutcome outcome) =>
        outcome switch
        {
            ConductorParallelAcceptanceAttemptOutcome.Running => "running",
            ConductorParallelAcceptanceAttemptOutcome.Passed => "passed",
            ConductorParallelAcceptanceAttemptOutcome.Failed => "failed",
            ConductorParallelAcceptanceAttemptOutcome.StaleCandidate => "stale-candidate",
            ConductorParallelAcceptanceAttemptOutcome.ProcessDied => "process-died",
            ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts => "corrupt-artifacts",
            ConductorParallelAcceptanceAttemptOutcome.Cancelled => "cancelled",
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot => "blocked-build-slot",
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock => "blocked-build-lock",
            ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred => "infrastructure-deferred",
            ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable => "structural-coverage-permit-unavailable",
            ConductorParallelAcceptanceAttemptOutcome.GateEngineFault => "gate-engine-fault",
            ConductorParallelAcceptanceAttemptOutcome.LaunchFailed => "launch-failed",
            ConductorParallelAcceptanceAttemptOutcome.Faulted => "faulted",
            ConductorParallelAcceptanceAttemptOutcome.Reconciled => "reconciled",
            _ => "unknown"
        };
}
