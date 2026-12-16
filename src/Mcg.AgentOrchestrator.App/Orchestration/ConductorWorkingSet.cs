using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorWorkingSet
{
    internal static bool IsTerminalGoal(Goal goal) =>
        goal.Status is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded;

    internal static IEnumerable<Goal> SelectNonTerminalCleanupGoals(
        AgentOrchestratorKernel kernel, string? onlyGoalId, IReadOnlySet<string> excludedGoals) =>
        kernel.Goals.Where(goal => (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
            !excludedGoals.Contains(goal.Id.Value) && !IsTerminalGoal(goal));

    internal static void DetachNonTerminalEligibleWorkers(
        AgentOrchestratorKernel kernel, string? onlyGoalId, IReadOnlySet<string> excludedGoals,
        HashSet<string> reapedGoals, Action<AgentOrchestratorKernel, Goal> detachGoalRunningDispatches)
    {
        foreach (var goal in SelectNonTerminalCleanupGoals(kernel, onlyGoalId, excludedGoals))
        {
            if (reapedGoals.Add(goal.Id.Value))
                detachGoalRunningDispatches(kernel, goal);
        }
    }

    internal static int CountRecheckableNonTerminalGoals(
        AgentOrchestratorKernel kernel,
        string? onlyGoalId,
        IReadOnlyDictionary<string, BatchSetAsideEntry> setAsideGoals,
        BatchSetAsideCondition? condition = null,
        IReadOnlySet<string>? transientRecheckableGoalIds = null) =>
        kernel.Goals.Count(goal =>
            (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
            !IsTerminalGoal(goal) &&
            ((setAsideGoals.TryGetValue(goal.Id.Value, out var entry) &&
                (!condition.HasValue || entry.Condition == condition.Value)) ||
             (!condition.HasValue && transientRecheckableGoalIds?.Contains(goal.Id.Value) == true)));

    internal static bool IsPreWalkExcludedGoal(Goal goal) =>
        goal.Status == GoalStatus.Parked || IsPreWalkExcludedTerminalGoal(goal);

    internal static Goal[] SelectPreWalkGoals(IEnumerable<Goal> goals, string? onlyGoalId,
        ConductorOperatorIntentBoundary.Result intents, IReadOnlyCollection<GoalId> sweepTerminalizedGoalIds,
        IReadOnlyDictionary<string, GoalSnapshotCheckpointResult> checkpointHeldGoals,
        IReadOnlySet<string> excludedGoals, IReadOnlyDictionary<string, BatchSetAsideEntry> setAsideGoals) =>
        goals.Where(goal => (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
            !intents.UnavailableGoalIds.Contains(goal.Id.Value) &&
            !sweepTerminalizedGoalIds.Contains(goal.Id) &&
            !checkpointHeldGoals.ContainsKey(goal.Id.Value) &&
            goal.CurrentHold?.State != GoalHoldState.StrandedVerifyingRepeated &&
            (intents.ActionableGoalIds.Contains(goal.Id.Value) ||
                (!ConductorOwnerQuestionHolds.ExcludesFromWalk(goal.CurrentHold?.State) &&
                    !excludedGoals.Contains(goal.Id.Value) && !setAsideGoals.ContainsKey(goal.Id.Value))))
            .ToArray();

    internal static bool IsPreWalkExcludedTerminalGoal(Goal goal) =>
        GoalStatusSemantics.ExcludesFromConductorWorkingSet(goal.Status)
        || IsStaleTerminalGoalWithAssignedWork(goal);

    internal static bool IsLoopEligibleGoal(Goal goal, ConductorDriver driver, GoalProjectionCache goalProjectionCache)
    {
        if (IsPreWalkExcludedGoal(goal))
        {
            return false;
        }

        if (goal.Status == GoalStatus.Completed &&
            !string.IsNullOrWhiteSpace(driver.ExecutionDirectory))
        {
            try
            {
                if (GoalOperationJournal.HasMergeEvidenceTerminalDisposition(
                        GoalOperationJournal.Read(driver.ExecutionDirectory, goal.Id)))
                {
                    return false;
                }
            }
            catch
            {
                // A transient journal read failure must not remove a goal from ordinary lifecycle evaluation.
            }
        }

        if (goal.Status is GoalStatus.Verifying or GoalStatus.Verified or GoalStatus.Completed)
        {
            try
            {
                var state = goalProjectionCache.ResolveState(goal, driver);
                return state != GoalLifecycleState.CleanedUp;
            }
            catch
            {
                return true;
            }
        }

        return true;
    }

    internal static bool IsStaleTerminalGoalWithAssignedWork(Goal goal) =>
        (goal.Status is GoalStatus.Completed or GoalStatus.Cancelled or GoalStatus.Failed) &&
        goal.Tasks.Any(task => task.Status is WorkTaskStatus.Assigned or WorkTaskStatus.Running or WorkTaskStatus.WaitingForHuman);
}
