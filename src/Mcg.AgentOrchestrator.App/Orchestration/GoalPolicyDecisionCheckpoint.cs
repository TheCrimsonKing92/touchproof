using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GoalPolicyDecisionCheckpoint
{
    internal static IReadOnlyList<GoalId> FindChangedTerminalGoals(
        AgentOrchestratorKernel kernel, IReadOnlyDictionary<GoalId, string> baseline) =>
        kernel.Goals.Where(goal => ConductorWorkingSet.IsTerminalGoal(goal) &&
            baseline.TryGetValue(goal.Id, out var before) && before != GoalKernelChange.Capture(goal))
            .Select(goal => goal.Id).ToArray();

    internal static bool Persist(
        AgentOrchestratorKernel kernel,
        IReadOnlyCollection<GoalId> goalIds,
        IReadOnlyList<ProgressEvent>? decisions,
        Func<AgentOrchestratorKernel, IReadOnlyCollection<GoalId>, IReadOnlyList<GoalSnapshotCheckpointResult>>? checkpointGoalTick,
        Func<IReadOnlyList<GoalSnapshotCheckpointResult>, IReadOnlyCollection<GoalId>, IReadOnlyCollection<GoalId>> applyOutcomes,
        Action<string> emitProgress)
    {
        if (checkpointGoalTick is null || goalIds.Count == 0) return true;
        bool HasPending(GoalId id) => kernel.RefreshState.TerminalWrites.ContainsKey(id) ||
            kernel.Goals.Any(goal => goal.Id == id && goal.PendingTimeline.Count > 0);

        var outcomes = checkpointGoalTick(kernel, goalIds);
        var durable = applyOutcomes(outcomes, goalIds);
        var retry = outcomes.Where(outcome => outcome.IsDurable &&
                outcome.SaveResult?.Disposition == GoalSnapshotSaveDisposition.Skipped)
            .Select(outcome => new GoalId(outcome.GoalId))
            .Where(HasPending).ToArray();
        if (retry.Length == 0) return durable.Count == goalIds.Count;

        var retried = applyOutcomes(checkpointGoalTick(kernel, retry), retry);
        var pending = retry.Where(HasPending).ToArray();
        foreach (var id in pending)
            emitProgress($"Goal {id.Value} still has pending timeline entries after checkpoint retry.");
        return durable.Count == goalIds.Count && retried.Count == retry.Length && pending.Length == 0;
    }
}
