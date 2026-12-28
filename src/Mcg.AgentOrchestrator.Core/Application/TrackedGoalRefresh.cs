namespace Mcg.AgentOrchestrator.Core;

internal sealed class TrackedGoalRefresh
{
    private readonly Dictionary<GoalId, (GoalSnapshot Baseline, GoalSnapshot Current)> _terminalWrites = [];
    internal IReadOnlyDictionary<GoalId, (GoalSnapshot Baseline, GoalSnapshot Current)> TerminalWrites => _terminalWrites;

    internal Goal? RestoreTracked(GoalSnapshot stored, IReadOnlyDictionary<GoalId, Goal> tracked)
    {
        if (!tracked.TryGetValue(new GoalId(stored.Id), out var previous))
            return null;

        // An in-memory store can retain the rollback batch captured before commit.
        // Only the live goal can have outstanding writes at this reload boundary.
        var goal = Goal.FromSnapshot(stored.CapturedPendingTimeline is { Count: > 0 }
            ? stored with { CapturedPendingTimeline = null }
            : stored);
        goal.CarryPendingFrom(previous);
        return goal;
    }

    internal bool TryStageEviction(GoalSnapshot stored, Goal goal)
    {
        if (goal.Status != GoalStatus.Completed && !GoalStatusSemantics.ExcludesFromConductorWorkingSet(goal.Status))
            return false;

        // Keep the persisted terminal state as the merge baseline until the checkpoint commits.
        StageTerminalWrite(stored, goal);
        return true;
    }

    internal void RebaseTerminalWrite(GoalSnapshot stored, Goal previous)
    {
        var goal = Goal.FromSnapshot(stored with { CapturedPendingTimeline = null });
        goal.CarryPendingFrom(previous);
        StageTerminalWrite(stored, goal);
    }

    private void StageTerminalWrite(GoalSnapshot stored, Goal goal)
    {
        if (goal.PendingTimeline.Count == 0)
            _terminalWrites.Remove(goal.Id);
        else
            _terminalWrites[goal.Id] = (stored, goal.ToSnapshot(includeDeferredRows: false));
    }

    internal void CompleteTerminalWrite(GoalId id) => _terminalWrites.Remove(id);
    internal void Clear() => _terminalWrites.Clear();
}
