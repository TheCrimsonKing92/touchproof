using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PlannerBriefAmendmentHoldStalledAttention(
    ICollaborationItemStore store, Func<AgentOrchestratorKernel?> kernel, Func<DateTimeOffset> utcNow)
{
    internal const string Prefix = "planner-brief-amendment-hold-stalled:";
    internal const string OpenPrefix = "planner-brief-amendment-open-stalled:";
    private const string ClearedReason = "Planner brief amendment hold is no longer pending.";
    private const string OpenClearedReason = "Planner brief amendment request is no longer stalled.";

    internal void ReconcileAll(IEnumerable<Goal> goals)
    {
        if (kernel() is not { } currentKernel) return;

        var openItems = store.GetAttentionQueueSummaryAsync().GetAwaiter().GetResult()
            .Where(item => item.GoalId is { } goalId &&
                (item.CorrelationKey == Prefix + goalId || item.CorrelationKey == OpenPrefix + goalId))
            .ToLookup(item => item.GoalId!, StringComparer.Ordinal);

        foreach (var goal in goals)
        {
            var hasOpenItem = openItems.Contains(goal.Id.Value);
            if (!goal.IsTerminal || hasOpenItem)
                PassedGateHoldFaultIsolation.Run(goal, "reconcile-planner-brief-amendment-hold-stalled-attention",
                    () => Reconcile(currentKernel, goal.Id, resolveIfCleared: hasOpenItem));
        }

        // A scoped tick can omit goals that still exist in the kernel.
        if (openItems.Count == 0) return;
        var goalIds = currentKernel.Goals.Select(goal => goal.Id.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var items in openItems.Where(items => !goalIds.Contains(items.Key)))
        {
            Resolve(Prefix + items.Key, ClearedReason);
            Resolve(OpenPrefix + items.Key, OpenClearedReason);
        }
    }

    internal void Reconcile(AgentOrchestratorKernel kernel, GoalId goalId, bool resolveIfCleared = true)
    {
        var now = utcNow();
        var goal = kernel.Goals.FirstOrDefault(candidate => candidate.Id == goalId);
        var openStalled = goal is { IsTerminal: false, Status: not GoalStatus.Parked } &&
            TryRaiseOpenWait(kernel, goalId, now);
        if (!openStalled && resolveIfCleared)
            Resolve(OpenPrefix + goalId.Value, OpenClearedReason);

        var hold = goal is null ? null : kernel.GetPlannerBriefAmendmentRevisionPending(goalId);
        if (hold is null)
        {
            if (resolveIfCleared) Resolve(Prefix + goalId.Value, ClearedReason);
            return;
        }

        var request = kernel.GetHumanInputRequest(hold.RequestId);
        var answered = request.AnsweredAt ??
            throw new InvalidOperationException($"Planner brief amendment hold '{hold.RequestId}' has no answer timestamp.");
        var expiry = PlannerBriefAmendmentWaitSpec.Transition(PlannerBriefAmendmentWaitSpec.Project(request, hold),
            new PlannerBriefAmendmentWaitInput.CheckDeadline(answered, now));
        if (expiry.Escalation is not { } escalation) return;

        store.RaiseAsync(CollaborationItemType.Decision, goalId.Value,
            $"Planner brief amendment hold unresolved for {PlannerBriefAmendmentWaitSpec.RevisionRequestedBound.TotalMinutes}+ minutes",
            string.Join(Environment.NewLine,
                $"Goal: {goalId.Value}",
                $"Criterion: {hold.CriterionIndex}",
                $"Request: {hold.RequestId.Value}",
                $"Escalation: {escalation}",
                $"Next: {hold.NextCommands()}"),
            Prefix + goalId.Value).GetAwaiter().GetResult();
    }

    private bool TryRaiseOpenWait(AgentOrchestratorKernel kernel, GoalId goalId, DateTimeOffset now)
    {
        foreach (var request in kernel.GetPendingHumanInput(goalId))
        {
            if (!PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request)) continue;
            var expiry = PlannerBriefAmendmentWaitSpec.Transition(PlannerBriefAmendmentWaitSpec.Project(request, null),
                new PlannerBriefAmendmentWaitInput.CheckDeadline(request.RequestedAt, now));
            if (expiry.Escalation is not { } escalation) continue;

            store.RaiseAsync(CollaborationItemType.Decision, goalId.Value,
                $"Planner brief amendment unanswered for {PlannerBriefAmendmentWaitSpec.OpenBound.TotalMinutes}+ minutes",
                string.Join(Environment.NewLine,
                    $"Goal: {goalId.Value}",
                    $"Request: {request.Id.Value}",
                    $"Escalation: {escalation}",
                    $"Next: {PlannerBriefAmendmentWaitSpec.ResumeCommand(goalId, request.Id)}"),
                OpenPrefix + goalId.Value).GetAwaiter().GetResult();
            return true;
        }
        return false;
    }

    private void Resolve(string correlationKey, string reason) =>
        store.TryResolveAsync(correlationKey, reason).GetAwaiter().GetResult();
}
