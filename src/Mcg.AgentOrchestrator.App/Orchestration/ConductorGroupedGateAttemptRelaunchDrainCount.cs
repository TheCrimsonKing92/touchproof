namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorGroupedGateAttemptRelaunchDrainCount
{
    internal sealed record LoopBindings(Func<int> DrainCount, Func<IReadOnlyList<string>>? HomeBuildIdleBlockers);

    internal static LoopBindings ForConductor(ConductorDriver driver, HomeBuildAdoptionDetector? homeBuildAdoption) =>
        new(() => driver.CountLiveGroupedGateAttempts(relaunchBlockingOnly: true),
            homeBuildAdoption is null ? null : () => ReadHomeBuildIdleBlockers(driver._groupedGateAttempts));

    internal static int Count(ConductorGroupedGateAttemptCoordinator? coordinator) =>
        // Durable holders survive handoff; do not let the drain re-adopt their leases.
        coordinator?.ReadAll().Count(attempt =>
            !HasDurableLease(attempt) &&
            coordinator.ReservesCapacity(attempt)) ?? 0;

    private static IReadOnlyList<string> ReadHomeBuildIdleBlockers(ConductorGroupedGateAttemptCoordinator? coordinator)
    {
        // Follower handoff still requires idleness, including holders skipped by the self-relaunch drain.
        var durableHolders = coordinator?.ReadOpen().Count(attempt =>
            HasDurableLease(attempt) && coordinator.ReservesCapacity(attempt)) ?? 0;
        return durableHolders > 0 ? [$"durable-gate-holders:{durableHolders}"] : [];
    }

    private static bool HasDurableLease(ConductorGroupedGateAttempt attempt) =>
        attempt.HolderContractVersion == 1 && File.Exists(AcceptanceHolderBinding.For(attempt).LeasePath);
}
