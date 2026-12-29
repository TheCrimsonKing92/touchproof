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

        // A rejected snapshot loses its mutations on rebase. This checkpoint still owns
        // the decisions it observed, including those on goals evicted by the save callback.
        var pending = (decisions ?? kernel.Goals.Where(goal => goalIds.Contains(goal.Id))
                .SelectMany(goal => goal.PendingTimeline)
                .Where(entry => entry.Kind == ProgressKind.GoalPolicyDecision).ToArray())
            .GroupBy(entry => entry.GoalId).ToDictionary(group => group.Key, group => group.ToArray());

        IReadOnlyList<GoalSnapshotCheckpointResult> Save(IReadOnlyCollection<GoalId> ids)
        {
            var results = checkpointGoalTick(kernel, ids);
            foreach (var result in results)
            {
                if (!result.IsDurable || result.SaveResult is not
                    { Disposition: GoalSnapshotSaveDisposition.Skipped, PersistedSnapshot: { } stored })
                    continue;

                var id = new GoalId(result.GoalId);
                if (!pending.TryGetValue(id, out var entries)) continue;

                var tracked = kernel.Goals.FirstOrDefault(goal => goal.Id == id);
                var current = tracked ?? Goal.FromSnapshot(stored with { CapturedPendingTimeline = [] });
                var known = current.Timeline.Select(StateLogEntry.FromProgressEvent).ToHashSet();
                foreach (var entry in entries)
                    if (known.Add(StateLogEntry.FromProgressEvent(entry)))
                        current.Append(entry);
                if (tracked is null)
                    kernel.RefreshState.TryStageEviction(stored, current);
            }
            return results;
        }

        var outcomes = Save(goalIds);
        var durable = applyOutcomes(outcomes, goalIds);
        var retry = outcomes.Where(outcome => outcome.IsDurable &&
                outcome.SaveResult?.Disposition == GoalSnapshotSaveDisposition.Skipped)
            .Select(outcome => new GoalId(outcome.GoalId))
            .Where(HasPending).ToArray();
        if (retry.Length == 0) return durable.Count == goalIds.Count;

        var retried = applyOutcomes(Save(retry), retry);
        var remaining = retry.Where(HasPending).ToArray();
        foreach (var id in remaining)
            emitProgress($"Goal {id.Value} still has pending timeline entries after checkpoint retry.");
        return durable.Count == goalIds.Count && retried.Count == retry.Length && remaining.Length == 0;
    }
}
