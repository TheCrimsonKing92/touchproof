using System.Collections.Frozen;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Applies one captured batch; the tick owner retains checkpoint and completion authority.
internal static class ConductorOperatorIntentBoundary
{
    // Observation can keep an empty loop alive, but must never expand this boundary's batch.
    internal static int ObserveDeferredArrivals(OperatorIntentCoordinator? operatorIntents, string? onlyGoalId,
        IReadOnlySet<string> capturedGoalIds,
        IReadOnlyDictionary<string, GoalSnapshotCheckpointResult> checkpointHeldGoals)
    {
        if (operatorIntents is null) return 0;
        try
        {
            var arrivals = operatorIntents.ListActionableGoalIds()
                .Where(id => onlyGoalId is null || id == onlyGoalId)
                .Where(id => !capturedGoalIds.Contains(id)).ToArray();
            foreach (var id in arrivals.Where(checkpointHeldGoals.ContainsKey))
                EmitProgress($"OPERATOR_INTENT goal={ShortGoalId(id)} result=deferred reason=checkpoint-held");
            return arrivals.Length;
        }
        catch (Exception ex)
        {
            EmitProgress($"OPERATOR_INTENT result=store-unavailable phase=list reason={SanitizeReason(ex.Message)}");
            return 0;
        }
    }

    internal sealed record Result
    {
        public HashSet<GoalId> ChangedGoalIds { get; } = [];
        public HashSet<GoalId> AppliedGoalIds { get; } = [];
        public HashSet<GoalId> CompletedAnswerGoalIds { get; } = [];
        public HashSet<string> UnavailableGoalIds { get; } = new(StringComparer.Ordinal);
        public HashSet<GoalId> DurableGoalIds { get; } = [];
        public HashSet<string> ActionableGoalIds { get; } = new(StringComparer.Ordinal);
        public List<string> Lines { get; } = [];
        public List<OperatorIntentRecord> DeferredIntents { get; } = [];
        public int AwaitingReload { get; set; }

        internal void ReadmitAppliedGoals(
            ISet<string> excludedGoals, IDictionary<string, BatchSetAsideEntry> setAsideGoals,
            IDictionary<string, BatchSetAsideEntry> selfClearedSetAsideEntries,
            ISet<string> escalatedGoals, ISet<string> completedGoals, ISet<string> reapedGoals,
            GoalProjectionCache goalProjectionCache)
        {
            excludedGoals.UnionWith(CompletedAnswerGoalIds.Select(id => id.Value));
            foreach (var goalId in AppliedGoalIds)
            {
                excludedGoals.Remove(goalId.Value);
                setAsideGoals.Remove(goalId.Value);
                selfClearedSetAsideEntries.Remove(goalId.Value);
                escalatedGoals.Remove(goalId.Value);
                completedGoals.Remove(goalId.Value);
                reapedGoals.Remove(goalId.Value);
                goalProjectionCache.Invalidate(goalId);
            }
        }

        internal void IncludeAfterMaintenance(Result reconciled)
        {
            ActionableGoalIds.UnionWith(reconciled.ActionableGoalIds);
            ChangedGoalIds.UnionWith(reconciled.ChangedGoalIds);
            AppliedGoalIds.UnionWith(reconciled.AppliedGoalIds);
            CompletedAnswerGoalIds.UnionWith(reconciled.CompletedAnswerGoalIds);
            // A second mutation needs its own successful checkpoint.
            DurableGoalIds.ExceptWith(reconciled.ChangedGoalIds);
            DurableGoalIds.UnionWith(reconciled.DurableGoalIds);
            UnavailableGoalIds.UnionWith(reconciled.UnavailableGoalIds);
            Lines.AddRange(reconciled.Lines);
            AwaitingReload = reconciled.AwaitingReload;
        }
    }

    internal static Result Apply(
        AgentOrchestratorKernel kernel, ConductorDriver driver, string? onlyGoalId,
        IReadOnlyDictionary<string, GoalSnapshotCheckpointResult> checkpointHeldGoals,
        OperatorIntentCoordinator? operatorIntents,
        Func<AgentOrchestratorKernel, GoalId, bool, bool>? prepareTarget,
        Func<string, ConductorGoalReloadObservation> observeGoal,
        IReadOnlyList<OperatorIntentRecord>? capturedBatch = null)
    {
        var result = new Result();
        if (operatorIntents is null) return result;
        IReadOnlyList<OperatorIntentRecord> batch;
        try { batch = capturedBatch ?? ConductorTickStepLedger.Measure("operator-intent-list", () => operatorIntents.CaptureGoalBatch()); }
        catch (Exception ex)
        {
            EmitProgress($"OPERATOR_INTENT result=store-unavailable phase=list reason={SanitizeReason(ex.Message)}");
            return result;
        }

        foreach (var target in batch.GroupBy(intent => intent.GoalId))
        {
            // Scope is admission, never authority to reject another conductor's command.
            if (onlyGoalId is not null && target.Key != onlyGoalId) continue;
            result.ActionableGoalIds.Add(target.Key);
            if (checkpointHeldGoals.ContainsKey(target.Key))
            {
                EmitProgress($"OPERATOR_INTENT goal={ShortGoalId(target.Key)} result=deferred reason=checkpoint-held");
                continue;
            }

            var (preparedBatch, retryAnswerIds) = OperatorIntentBatchPolicy.SelectPreparationBatch(target);
            var skipGoalPreparation = OperatorIntentBatchPolicy.SkipsGoalPreparation(preparedBatch[0]);
            var ids = preparedBatch.Select(intent => intent.Id).ToFrozenSet(StringComparer.Ordinal);
            IEnumerable<OperatorIntentRecord> deferredBatch = target;
            var goalId = new GoalId(target.Key);
            var goal = kernel.Goals.SingleOrDefault(candidate => candidate.Id == goalId);
            var before = goal is null ? null : GoalKernelChange.Capture(goal);
            try
            {
                // Uncommitted effects must survive target reload, including a failed completion write.
                var hasPendingCompletion = operatorIntents.HasPendingCompletion(target.Key);
                var prepared = hasPendingCompletion ||
                    (prepareTarget?.Invoke(kernel, goalId, skipGoalPreparation) ?? goal is not null);
                goal = kernel.Goals.SingleOrDefault(candidate => candidate.Id == goalId);
                if (goal is not null && before != GoalKernelChange.Capture(goal))
                    result.ChangedGoalIds.Add(goalId);
                if (!hasPendingCompletion && !skipGoalPreparation && prepareTarget is not null && goal?.Status == GoalStatus.Completed)
                {
                    var answers = CompletedGoalDeferredWaitAnswer.Service(
                        kernel, goal, operatorIntents, driver.ParallelAcceptanceAttemptCoordinator, preparedBatch);
                    result.Lines.AddRange(answers.Lines);
                    if (answers.Mutated) result.ChangedGoalIds.Add(goalId);
                    // An inspection reload must stay outside goal work both while its
                    // answer is pending and after confirmation stops protecting it.
                    if (answers.HandledIntentIds.Count > 0)
                    {
                        result.CompletedAnswerGoalIds.Add(goalId);
                        result.UnavailableGoalIds.Add(target.Key);
                        ids = ids.Except(answers.HandledIntentIds).ToFrozenSet(StringComparer.Ordinal);
                        retryAnswerIds = retryAnswerIds?.Except(answers.HandledIntentIds).ToFrozenSet(StringComparer.Ordinal);
                        deferredBatch = target.Where(intent => !answers.HandledIntentIds.Contains(intent.Id));
                    }
                    if (ids.Count == 0) continue;
                }
                if (goal is not null && AgentOrchestratorKernel.IsReopenProtectedGoalStatus(goal.Status) &&
                    (prepared || observeGoal(target.Key) is ConductorGoalReloadObservation.Terminal terminal &&
                        terminal.Status == goal.Status))
                {
                    // Admit the dismissals for checkpointing without readmitting the terminal goal to work.
                    var dismissIds = preparedBatch.Where(intent => intent.Verb == OperatorIntentVerbs.HumanInputDismiss)
                        .Select(intent => intent.Id).ToFrozenSet(StringComparer.Ordinal);
                    if (dismissIds.Count > 0)
                    {
                        var dismissals = OperatorIntentGoalApplication.ApplyTerminalDismissals(
                            kernel, goal, operatorIntents, dismissIds);
                        result.Lines.AddRange(dismissals.ProgressLines);
                        if (dismissals.MutatedGoalState) result.ChangedGoalIds.Add(goalId);
                        result.UnavailableGoalIds.Add(target.Key);
                        ids = ids.Except(dismissIds).ToFrozenSet(StringComparer.Ordinal);
                        deferredBatch = deferredBatch.Where(intent => !dismissIds.Contains(intent.Id));
                        if (ids.Count == 0) continue;
                    }
                }
                if (!prepared || goal is null)
                {
                    var disposition = UnloadedGoalIntentDisposition.Decide(target.Key, onlyGoalId, observeGoal);
                    if (disposition is UnloadedGoalIntentDisposition.Rejected rejection)
                    {
                        result.UnavailableGoalIds.Add(target.Key);
                        result.Lines.AddRange(operatorIntents.RejectPending(target.Key, rejection.Reason, rejection.ReasonCode, ids));
                    }
                    else
                    {
                        // Reselect from the same capture after maintenance, including retry answers.
                        result.DeferredIntents.AddRange(deferredBatch);
                        result.AwaitingReload++;
                        EmitProgress($"OPERATOR_INTENT goal={ShortGoalId(target.Key)} result=deferred reason=awaiting-goal-reload");
                    }
                    continue;
                }

                var application = OperatorIntentGoalApplication.ApplyPending(
                    kernel, goal, operatorIntents, driver.ParallelAcceptanceAttemptCoordinator, ids, skipGoalPreparation, retryAnswerIds);
                goal = kernel.GetGoal(goalId);
                result.Lines.AddRange(application.Lines);
                if (application.Result.MutatedGoalState || application.Result.RejectedAdjudication)
                    result.ChangedGoalIds.Add(goalId);
                if (application.Result.MutatedGoalState && !skipGoalPreparation && goal.Status != GoalStatus.Completed)
                    result.AppliedGoalIds.Add(goalId);
            }
            catch (Exception ex)
            {
                result.UnavailableGoalIds.Add(target.Key);
                // Preparation may reconcile target state before an external read fails.
                goal = kernel.Goals.SingleOrDefault(candidate => candidate.Id == goalId);
                if (goal is not null && before != GoalKernelChange.Capture(goal))
                    result.ChangedGoalIds.Add(goalId);
                EmitProgress($"OPERATOR_INTENT goal={ShortGoalId(target.Key)} result=store-unavailable phase=execute reason={SanitizeReason(ex.Message)}");
            }
        }

        return result;
    }
}
