using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorAcceptanceCapacity
{
    internal static void HoldCohortMembers(IReadOnlyList<Goal> orderedEligible,
        IDictionary<string, ParallelLandingOutcome> results, ConductorDriver driver,
        ConductorAutonomyPolicy policy, int tick, Action<string> emit)
    {
        driver.SweepCompletedCohortGateRuns();
        foreach (var goal in orderedEligible)
        {
            if (TrainEjectionReport.RefreshHold(driver, goal.Id, results) ||
                !TrainEjectionReport.TryGetCohortMemberHold(driver, goal.Id, out var detail, sweep: false))
                continue;

            var result = ConductorBatchLoop.CohortMemberHeld(goal, policy, detail);
            var held = (ConductorAdvanceOutcome.Held)result.Outcome;
            results[goal.Id.Value] = new ParallelLandingOutcome(result with
            {
                Outcome = held with { StableIdentity = driver.GetCohortGateHoldIdentity(goal.Id) }
            }, SlotIndex: null);
            emit($"ACCEPTANCE_COHORT tick={tick} goal={goal.Id.Value[..8]} result=held {detail}");
        }
    }

    internal static string? CohortGateHoldIdentity(IEnumerable<KeyValuePair<string, CohortGateRun>> runs, GoalId goalId)
    {
        foreach (var (key, run) in runs)
            if (run.MemberGoalIds.Contains(goalId.Value))
                return $"cohort-gate-inflight:{key}:{run.PairFingerprint}:{run.StartedAt.UtcTicks}";
        return null;
    }

    internal static ConductorAcceptanceCapacitySnapshot CaptureActive(
        IEnumerable<KeyValuePair<string, CohortGateRun>> cohortGateRuns)
    {
        var activeRoots = cohortGateRuns
            .Where(pair => !pair.Value.Completion.Task.IsCompleted)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ConductorAcceptanceCapacityRoot(
                pair.Key,
                pair.Value.MemberGoalIds,
                pair.Value.StartedAt))
            .ToArray();
        return new ConductorAcceptanceCapacitySnapshot(activeRoots);
    }

    internal static IEnumerable<string> GetUnsettledGroupedGateIdentities(
        IEnumerable<KeyValuePair<string, CohortGateRun>> cohortGateRuns,
        ConductorGroupedGateAttemptCoordinator? groupedGateAttempts,
        string? onlyGoalId)
    {
        var tracked = cohortGateRuns
            .Where(pair => onlyGoalId is null || pair.Value.MemberGoalIds.Contains(onlyGoalId))
            .Select(pair => pair.Value.AttemptMetadataPath is { } path
                ? $"gate-grouped:{Path.GetFileName(path)}"
                : $"gate-cohort:{pair.Key}:{pair.Value.StartedAt.UtcTicks}");
        var persisted = (groupedGateAttempts?.ReadOpen() ?? [])
            .Where(attempt => onlyGoalId is null || attempt.Members.Any(member => member.GoalId == onlyGoalId))
            .Select(attempt => $"gate-grouped:{Path.GetFileName(attempt.MetadataPath)}");
        return tracked.Concat(persisted);
    }
}
