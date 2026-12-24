using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.DependencyWaitTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Executes M5 effects during the goal walk.
internal static class ConductorDependencyEdgeReconciler
{
    internal static string? Evaluate(
        Goal goal,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        AgentOrchestratorKernel kernel,
        out bool requiresPerson,
        IReadOnlySet<string> dependencyEscalatedGoals,
        HashSet<GoalId> changedGoalIds,
        DateTimeOffset? observedAt = null)
    {
        var decision = Evaluate(goal, completedGoals, escalatedGoals, kernel, dependencyEscalatedGoals,
            changedGoalIds, observedAt ?? DateTimeOffset.UtcNow);
        requiresPerson = decision.RequiresPerson;
        return decision.HoldReason;
    }

    internal static Decision Evaluate(
        Goal goal,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        AgentOrchestratorKernel kernel,
        IReadOnlySet<string> dependencyEscalatedGoals,
        HashSet<GoalId> changedGoalIds,
        DateTimeOffset now)
    {
        var state = State.FromPersisted(goal.Id, goal.LandingBlocker);
        while (true)
        {
            var decision = ConductorDependencyHoldEvaluator.Decide(
                goal, completedGoals, escalatedGoals, kernel, state, dependencyEscalatedGoals, now);

            switch (decision.Effect)
            {
                case Effect.ObserveWait observe:
                    ConductorLandingBlockerRecorder.ObserveDependencyWait(kernel, goal, observe, changedGoalIds);
                    return decision;
                case Effect.ClearWait clear:
                    ConductorLandingBlockerRecorder.ClearDependencyWait(kernel, goal, clear, changedGoalIds);
                    return decision;
                case Effect.DropEdge drop:
                    try
                    {
                        kernel.RemoveGoalDependency(goal.Id, drop.Dependency);
                    }
                    catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
                    {
                        return decision;
                    }

                    kernel.RecordGoalPolicyDecision(goal.Id,
                        $"DEPENDENCY_EDGE_DROPPED dependent={goal.Id.Value} dependency={drop.Dependency.Value} status={drop.Status} reason=terminal-without-landing");
                    changedGoalIds.Add(goal.Id);
                    state = decision.State;
                    goal = kernel.GetGoal(goal.Id);
                    break;
                default:
                    return decision;
            }
        }
    }

    internal static bool TryMarkCompletedDependencyGoal(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal, GoalProjectionCache? projectionCache)
    {
        if (kernel.IsKnownCompletedDependencyGoal(goal.Id))
            return true;

        if (ConductorWorkingSet.IsPreWalkExcludedGoal(goal) ||
            goal.Status is not (GoalStatus.Verifying or GoalStatus.Verified or GoalStatus.Completed))
            return false;

        GoalLifecycleState state;
        try
        {
            state = projectionCache?.ResolveState(goal, driver) ?? GoalLifecycle.ResolveState(goal, driver.GetFacts(goal));
        }
        catch
        {
            return false;
        }

        if (state is not (GoalLifecycleState.Merged or GoalLifecycleState.Recorded or GoalLifecycleState.CleanedUp))
            return false;

        kernel.MarkKnownCompletedDependencyGoals([goal.Id]);
        return true;
    }
}
