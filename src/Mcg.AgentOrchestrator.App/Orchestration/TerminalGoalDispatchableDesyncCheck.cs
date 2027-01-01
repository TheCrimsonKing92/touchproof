using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TerminalGoalDispatchableDesyncCheck
{
    internal const string EventName = "terminal-goal-dispatchable-desync-invariant-breach";

    internal static TaskSpec? FindCandidate(Goal goal, DateTimeOffset now)
    {
        if (goal.IsExplicitlyParked || AgentOrchestratorKernel.IsReopenProtectedGoalStatus(goal.Status) ||
            (!ConductorWorkingSet.IsTerminalGoal(goal) && GoalLifecycle.ResolveState(goal) != GoalLifecycleState.Failed) ||
            goal.Tasks.Any(task => task.Status == WorkTaskStatus.Failed))
            return null;

        return goal.Tasks.FirstOrDefault(task => CanDispatch(goal, task, now));
    }

    internal static bool Normalize(AgentOrchestratorKernel kernel, Goal goal, string reason, DateTimeOffset now)
    {
        var candidate = FindCandidate(goal, now);
        if (candidate is null)
            return kernel.NormalizeGoalLifecycleState(goal.Id, reason);

        var hold = Repair(kernel, goal, candidate, reason, now);
        if (hold is null)
            return true;

        if (goal.Timeline.LastOrDefault(e => e.Kind == ProgressKind.GoalPolicyDecision)?.Message != hold)
            kernel.RecordGoalPolicyDecision(goal.Id, hold);
        return false;
    }

    internal static string? Repair(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec candidate, string reason, DateTimeOffset now)
    {
        if (kernel.GetPendingBlockingHumanInput(goal.Id).Count > 0)
            return $"Goal {goal.Id.Value} is waiting for blocking human input.";
        var priorStatus = goal.Status;
        // Use the same transition as retry without projecting Planner obligations on terminal records.
        if (!kernel.ReopenTerminalGoalWithNonTerminalTasks(goal, reason))
            return $"Kernel refused to reopen goal {goal.Id.Value} in {priorStatus} with assigned task {candidate.Id.Value}.";

        var current = kernel.GetGoal(goal.Id);
        if (ConductorWorkingSet.IsTerminalGoal(current) || GoalLifecycle.ResolveState(current) == GoalLifecycleState.Failed ||
            !CanDispatch(current, current.FindTask(candidate.Id), now))
            return $"Goal {goal.Id.Value} resolved to {current.Status} with task {candidate.Id.Value} after reopen; check dispatch eligibility.";

        kernel.RecordGoalPolicyDecision(goal.Id,
            $"{EventName}: goal={goal.Id.Value}; priorStatus={priorStatus}; task={candidate.Id.Value}; action=reopen");
        return null;
    }

    private static bool CanDispatch(Goal goal, TaskSpec task, DateTimeOffset now) =>
        DispatchReadinessRules.IsSubscriptionStartCandidate(task, now) &&
        !WorkerProfileDispatcher.IsTaskRetryDeferred(task, now, out _) &&
        DispatchReadinessRules.IsRefinementEligible(goal, task) &&
        DispatchReadinessRules.BuildIncompleteEarlierStageDependencies(goal, task).Length == 0;
}
