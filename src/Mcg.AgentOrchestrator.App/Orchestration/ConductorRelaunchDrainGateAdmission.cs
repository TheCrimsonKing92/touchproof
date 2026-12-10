using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Tracks rounds introduced by this drain, including holders the normal relaunch can hand off.
internal sealed class ConductorRelaunchDrainGateAdmission
{
    private readonly HashSet<GateIdentity> _admitted = [];
    private (string[] GoalIds, HashSet<GateIdentity> Before, DateTimeOffset StartedAt)? _pendingObservation;

    internal int AdmittedCount => _admitted.Count;

    internal static bool Decide(bool runningWorkers, int liveGates, bool upgradeDrain,
        bool detached, TimeSpan elapsed, TimeSpan cap) =>
        runningWorkers && liveGates == 0 && !upgradeDrain && !detached && elapsed < cap;

    internal static bool WorkersOnlyHold(AgentOrchestratorKernel kernel, string? onlyGoalId)
    {
        var tasks = kernel.Goals.Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId)
            .SelectMany(goal => goal.Tasks).ToArray();
        return tasks.Any(task => task.LastProcess is { IsRunning: true, WasGracefullyDetachedByConductor: false } process &&
                !DispatchProcessCompletionState.IsExitedWithoutAppliedCompletion(task, process, File.Exists)) &&
            !tasks.Any(task => task.CompletionBuildEvidence is { IsPending: true });
    }

    internal static bool HasLiveGates(ConductorDriver driver, IEnumerable<Goal> goals) =>
        driver.ParallelAcceptanceAttemptCoordinator.GetCapacityReservingAttempts(goals.Select(goal => goal.Id.Value)).Count > 0 ||
        GroupedGates(driver, liveOnly: true).Any();

    internal static Goal[] SelectCandidates(ConductorDriver driver, IEnumerable<Goal> scoped, Func<Goal, bool> isEligible)
    {
        var candidates = scoped.Where(isEligible).ToArray();
        var pendingOutcomes = driver.ParallelAcceptanceAttemptCoordinator
            .GetUnreconciledAttempts(candidates.Select(goal => goal.Id.Value))
            .Select(attempt => attempt.GoalId).ToHashSet(StringComparer.Ordinal);
        return candidates.Where(goal => !pendingOutcomes.Contains(goal.Id.Value)).ToArray();
    }

    internal void Run(ConductorDriver driver, IReadOnlyList<Goal> candidates, DateTimeOffset startedAt, Action admit)
    {
        var goalIds = candidates.Select(goal => goal.Id.Value).ToArray();
        _pendingObservation = (goalIds, GateIdentities(driver, goalIds, null), startedAt);
        try
        {
            admit();
        }
        finally
        {
            ObserveAdmissions(driver);
        }
    }

    internal int CountLive(ConductorDriver driver)
    {
        // A failed post-admission read is retried before the drain can proceed to rebuild.
        ObserveAdmissions(driver);
        if (_admitted.Count == 0) return 0;
        var goalIds = _admitted.Select(gate => gate.GoalId).OfType<string>();
        return driver.ParallelAcceptanceAttemptCoordinator.GetCapacityReservingAttempts(goalIds)
            .Select(SoloIdentity).Concat(GroupedGates(driver, liveOnly: true))
            .Distinct().Count(_admitted.Contains);
    }

    internal void Reset()
    {
        _admitted.Clear();
        _pendingObservation = null;
    }

    private void ObserveAdmissions(ConductorDriver driver)
    {
        if (_pendingObservation is not { } observation) return;
        var after = GateIdentities(driver, observation.GoalIds, observation.StartedAt);
        _admitted.UnionWith(after.Except(observation.Before));
        _pendingObservation = null;
    }

    private static HashSet<GateIdentity> GateIdentities(ConductorDriver driver, string[] goalIds, DateTimeOffset? startedAt)
    {
        var coordinator = driver.ParallelAcceptanceAttemptCoordinator;
        // An inline round may already be reconciled when the batch returns.
        return coordinator.GetUnreconciledAttempts(goalIds)
            .Concat(goalIds.Select(coordinator.TryReadLatest).OfType<ConductorParallelAcceptanceAttempt>())
            .Where(attempt => attempt.Kind == ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind &&
                attempt.Outcome is not (ConductorParallelAcceptanceAttemptOutcome.LaunchFailed or
                    ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts) &&
                (startedAt is null || attempt.StartedAt >= startedAt.Value))
            .Select(SoloIdentity).Concat(GroupedGates(driver, liveOnly: false)).ToHashSet();
    }

    private static GateIdentity SoloIdentity(ConductorParallelAcceptanceAttempt attempt) =>
        new(attempt.GoalId, attempt.AttemptId);

    private static IEnumerable<GateIdentity> GroupedGates(ConductorDriver driver, bool liveOnly)
    {
        if (driver._groupedGateAttempts is { } coordinator)
            return coordinator.ReadOpen().Where(attempt => !liveOnly || coordinator.ReservesCapacity(attempt))
                .Select(attempt => new GateIdentity(null, attempt.AttemptId));

        return liveOnly
            ? driver.GetActiveAcceptanceCohortCapacity().ActiveRoots
                .Select(root => new GateIdentity(null, $"gate-cohort:{root.Key}:{root.StartedAt.UtcTicks}"))
            : driver.GetUnsettledGroupedGateIdentities(null).Select(id => new GateIdentity(null, id));
    }

    private readonly record struct GateIdentity(string? GoalId, string AttemptId);
}
