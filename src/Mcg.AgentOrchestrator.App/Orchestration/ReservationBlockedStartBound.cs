using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ReservationBlockedStartBound
{
    private const int RecoveryTick = 3;
    private Dictionary<(GoalId Goal, TaskId Task, DateTimeOffset DispatchAt, string Receipt), int> _observations = [];

    internal void Observe(
        AgentOrchestratorKernel kernel, ConductorDriver driver, OrchestratorWorkspace? workspace,
        string? onlyGoalId, Func<GoalId, bool> isAvailable, Func<GoalId, bool> checkpoint, DateTimeOffset now,
        Dictionary<string, BatchSetAsideEntry> setAsideGoals, HashSet<string> escalatedGoals, HashSet<string> reapedGoals)
    {
        var currentObservations = new Dictionary<(GoalId, TaskId, DateTimeOffset, string), int>();
        foreach (var goal in kernel.Goals.Where(goal => goal.Status == GoalStatus.Active &&
                     (onlyGoalId is null || goal.Id.Value == onlyGoalId) && isAvailable(goal.Id)).ToArray())
        {
            foreach (var task in goal.Tasks)
            {
                if (PreparedRetryReservation.FindBlockingOwner(task) is not { } owner ||
                    !PreparedRetryReservation.IsExpiredUnstarted(task, owner, now) ||
                    GoalDispatchOperations.HasUncertainSoloCorrectionStart(task) ||
                    PreparedDispatchRecoveryEligibility.IsHeld(driver, goal, task, workspace))
                    continue;

                var dispatchAt = task.LastDispatch!.DispatchedAt;
                var episode = (goal.Id, task.Id, dispatchAt, owner.ReceiptId);
                var ticks = _observations.GetValueOrDefault(episode) + 1;
                if (ticks < RecoveryTick || !checkpoint(goal.Id))
                {
                    currentObservations.Add(episode, ticks);
                    continue;
                }
                if (ReservationBlockedStartRecovery.TryRederive(kernel, workspace, goal.Id, task.Id, dispatchAt, owner.ReceiptId, now, ticks) &&
                    setAsideGoals.TryGetValue(goal.Id.Value, out var entry) && entry.Condition == BatchSetAsideCondition.LifecycleEscalation)
                {
                    setAsideGoals.Remove(goal.Id.Value);
                    escalatedGoals.Remove(goal.Id.Value);
                    reapedGoals.Remove(goal.Id.Value);
                }
            }
        }
        _observations = currentObservations;
    }
}
