using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorSelfRelaunchDrainAdmission
{
    internal delegate void AdmitBatch(Goal[] eligible, Goal[] scoped, IReadOnlySet<GoalId> verifiedIds,
        List<string> lines, HashSet<GoalId> changedIds, Func<bool> suppressAdmission);

    internal static bool TryAdmit(
        AgentOrchestratorKernel kernel, ConductorDriver driver, string? onlyGoalId, int tick,
        Func<bool> drainAllowsAdmission, Func<ConductorAcceptanceAdmissionHold> createHold, bool deferringStop,
        Func<Goal[]> selectScopedGoals, IReadOnlySet<GoalId> intentChangedGoals, GoalProjectionCache projectionCache,
        Action<string> emitProgress, AdmitBatch admit)
    {
        // The drain step can cross the cap or observe a worker exit while it waits.
        var runningWorkers = kernel.Goals
            .Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId)
            .SelectMany(goal => goal.Tasks)
            .Select(task => task.LastProcess)
            .OfType<TaskProcessRecord>()
            .Where(process => process.IsRunning && !process.WasGracefullyDetachedByConductor)
            .ToArray();
        bool WithinDrainAdmissionWindow() => drainAllowsAdmission() &&
            runningWorkers.Any(process => !File.Exists(process.ExitCodePath));
        if (!WithinDrainAdmissionWindow()) return false;

        var hold = createHold();
        bool SuppressDrainAdmission() => hold.SuppressDrainAdmission(deferringStop, WithinDrainAdmissionWindow());
        if (SuppressDrainAdmission()) return false;

        var scoped = selectScopedGoals();
        var verified = scoped.Where(goal => goal.Status == GoalStatus.Verified).ToArray();
        var eligible = verified.Where(goal => !intentChangedGoals.Contains(goal.Id) &&
            ConductorWorkingSet.IsLoopEligibleGoal(goal, driver, projectionCache)).ToArray();
        if (eligible.Length == 0) return false;

        var lines = new List<string>();
        var changed = new HashSet<GoalId>();
        using var planMemo = driver.BeginTestImpactPlanTick();
        driver.BeginTick(kernel, tick, changed);
        admit(eligible, scoped, verified.Select(goal => goal.Id).ToHashSet(), lines, changed, SuppressDrainAdmission);
        foreach (var line in lines) emitProgress(line);
        return true;
    }
}
