using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorWalkIntentCheckpoint(
    AgentOrchestratorKernel kernel,
    OperatorIntentCoordinator? operatorIntents,
    string? onlyGoalId,
    HashSet<string> actionableGoalIds,
    IReadOnlyDictionary<string, ParallelLandingOutcome> parallelLandingResults,
    Dictionary<string, GoalSnapshotCheckpointResult> checkpointHeldGoals,
    HashSet<GoalId> changedGoalIds,
    HashSet<GoalId> dispatchRecordWriteBoundGoalIds,
    GoalProjectionCache goalProjectionCache,
    HashSet<GoalId> landedGoalIds,
    List<string> tickLines,
    bool preparesTargets,
    Func<bool> mayApply,
    Func<string?, ConductorOperatorIntentBoundary.Result> apply,
    Func<IReadOnlyCollection<GoalId>, IReadOnlyCollection<GoalId>>? checkpointGoals,
    Action<IReadOnlyCollection<GoalId>>? persistGoals,
    Func<IReadOnlyCollection<GoalId>, bool> persistTick,
    Action<IReadOnlyCollection<GoalId>, List<string>> complete,
    Action<ConductorOperatorIntentBoundary.Result> readmit)
{
    internal IEnumerable<Goal> Walk(IReadOnlyList<Goal> walkOrder)
    {
        var visited = new Dictionary<GoalId, Goal>();
        var queued = new HashSet<GoalId>();
        var revisits = new Queue<Goal>();
        var checkpointTargets = new HashSet<string>(StringComparer.Ordinal);
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        // A result computed before the walk still drives the visit's disposition. Leave its intents
        // pending until the next tick can apply them before acceptance admission runs again.
        var observedGoalIds = parallelLandingResults.Count == 0
            ? actionableGoalIds
            : new HashSet<string>(actionableGoalIds.Concat(parallelLandingResults.Keys), StringComparer.Ordinal);
        var next = 0;

        // MoveNext runs on the tick thread after the previous visit's scopes have closed.
        while (next < walkOrder.Count || revisits.Count > 0)
        {
            var goal = next < walkOrder.Count ? walkOrder[next++] : revisits.Dequeue();
            if (checkpointHeldGoals.ContainsKey(goal.Id.Value) || unavailable.Contains(goal.Id.Value))
                continue;

            ConductorTickStepLedger.Measure("walk-intent-checkpoint", ApplyArrivals);
            if (checkpointHeldGoals.ContainsKey(goal.Id.Value) || unavailable.Contains(goal.Id.Value))
                continue;

            // Checkpoint merges and intent target preparation can replace or evict the queued aggregate.
            if (checkpointTargets.Contains(goal.Id.Value))
            {
                var current = kernel.Goals.FirstOrDefault(candidate => candidate.Id == goal.Id);
                if (current is null || ConductorWorkingSet.IsPreWalkExcludedGoal(current))
                    continue;

                goal = current;
            }
            visited.TryAdd(goal.Id, goal);
            yield return goal;
        }

        void ApplyArrivals()
        {
            // The application boundary reports checkpoint-held targets from its captured batch.
            if (operatorIntents is null || !mayApply() || ConductorOperatorIntentBoundary.ObserveDeferredArrivals(
                    operatorIntents, onlyGoalId, observedGoalIds,
                    FrozenDictionary<string, GoalSnapshotCheckpointResult>.Empty) == 0)
                return;

            if (!CheckpointChangesBeforeReload(checkpointTargets))
                return;

            if (parallelLandingResults.Count == 0 || onlyGoalId is not null)
            {
                IncludeResult(apply(onlyGoalId));
                return;
            }

            // The normal boundary recaptures the pending batch. Scope each application here so
            // it cannot pick up an intent for a goal with a parallel landing result.
            foreach (var goalId in ListNewArrivalGoals(operatorIntents, observedGoalIds))
                IncludeResult(apply(goalId));
        }

        void IncludeResult(ConductorOperatorIntentBoundary.Result result)
        {
            actionableGoalIds.UnionWith(result.ActionableGoalIds);
            observedGoalIds.UnionWith(result.ActionableGoalIds);
            changedGoalIds.UnionWith(result.ChangedGoalIds.Except(result.DurableGoalIds));
            ForgetDurablyEvictedGoals(result.DurableGoalIds);
            checkpointTargets.UnionWith(result.ActionableGoalIds);
            unavailable.ExceptWith(result.AppliedGoalIds.Select(id => id.Value));
            unavailable.UnionWith(result.UnavailableGoalIds);
            readmit(result);

            foreach (var line in result.Lines)
                EmitProgress(line, tickLines);

            foreach (var goalId in result.ChangedGoalIds)
                goalProjectionCache.Invalidate(goalId);

            foreach (var goalId in result.AppliedGoalIds)
            {
                if (visited.TryGetValue(goalId, out var original) && !checkpointHeldGoals.ContainsKey(goalId.Value) &&
                    !unavailable.Contains(goalId.Value) && queued.Add(goalId))
                    revisits.Enqueue(original);
            }
        }
    }

    private static string[] ListNewArrivalGoals(OperatorIntentCoordinator operatorIntents, IReadOnlySet<string> observedGoalIds)
    {
        try
        {
            return operatorIntents.ListActionableGoalIds().Where(id => !observedGoalIds.Contains(id)).ToArray();
        }
        catch (Exception ex)
        {
            EmitProgress($"OPERATOR_INTENT result=store-unavailable phase=list reason={ConductorDiagnosticText.SanitizeReason(ex.Message)}");
            return [];
        }
    }

    private bool CheckpointChangesBeforeReload(HashSet<string> checkpointTargets)
    {
        if (!preparesTargets)
            return true;

        // The boundary captures the batch after this save, so any dirty goal in scope can be a reload target.
        var requested = changedGoalIds
            .Where(id => (onlyGoalId is null || id.Value == onlyGoalId) && !checkpointHeldGoals.ContainsKey(id.Value))
            .ToArray();
        if (requested.Length == 0)
            return true;

        foreach (var id in requested)
        {
            checkpointTargets.Add(id.Value);
            goalProjectionCache.Invalidate(id);
        }

        IReadOnlyCollection<GoalId> durable = requested;
        if (checkpointGoals is not null)
            durable = checkpointGoals(requested);
        else if (persistGoals is not null)
            persistGoals(requested);
        else if (!persistTick(requested))
        {
            return false;
        }

        ForgetDurablyEvictedGoals(durable);
        if (durable.Count > 0)
            complete(durable, tickLines);
        return true;
    }

    private void ForgetDurablyEvictedGoals(IReadOnlyCollection<GoalId> durable)
    {
        if (durable.Count == 0)
            return;

        // Terminal goals can leave the kernel as part of a durable save.
        var loaded = kernel.Goals.Select(goal => goal.Id).ToHashSet();
        var evicted = durable.Where(id => !loaded.Contains(id)).ToArray();
        changedGoalIds.ExceptWith(evicted);
        dispatchRecordWriteBoundGoalIds.ExceptWith(evicted);
        landedGoalIds.ExceptWith(evicted);
    }
}
