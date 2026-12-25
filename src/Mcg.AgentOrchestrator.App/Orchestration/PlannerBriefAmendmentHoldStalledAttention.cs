using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class PlannerBriefAmendmentHoldStalledAttention(
    ICollaborationItemStore store, Func<AgentOrchestratorKernel?> kernel, Func<DateTimeOffset> utcNow,
    Action<string>? progress = null)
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
            var delivery = new ExpiryNoticeDelivery(store, utcNow(), progress);
            delivery.Close(Prefix + items.Key, ClearedReason, _ => NotificationDeliverySpec.Input.Recover);
            delivery.Close(OpenPrefix + items.Key, OpenClearedReason, _ => NotificationDeliverySpec.Input.Recover);
        }
    }

    internal void Reconcile(AgentOrchestratorKernel kernel, GoalId goalId, bool resolveIfCleared = true)
    {
        var now = utcNow();
        var goal = kernel.Goals.FirstOrDefault(candidate => candidate.Id == goalId);
        var delivery = new ExpiryNoticeDelivery(store, now, progress);
        var openStalled = goal is { IsTerminal: false, Status: not GoalStatus.Parked } &&
            TryRaiseOpenWait(kernel, goalId, now, delivery);
        if (!openStalled)
            delivery.Close(OpenPrefix + goalId.Value, OpenClearedReason, source => Closure(kernel, source), resolveIfCleared);

        var hold = goal is null ? null : kernel.GetPlannerBriefAmendmentRevisionPending(goalId);
        if (hold is null)
        {
            delivery.Close(Prefix + goalId.Value, ClearedReason, source => Closure(kernel, source), resolveIfCleared);
            return;
        }

        var request = kernel.GetHumanInputRequest(hold.RequestId);
        var answered = request.AnsweredAt ??
            throw new InvalidOperationException($"Planner brief amendment hold '{hold.RequestId}' has no answer timestamp.");
        var expiry = PlannerBriefAmendmentWaitSpec.Transition(PlannerBriefAmendmentWaitSpec.Project(request, hold),
            new PlannerBriefAmendmentWaitInput.CheckDeadline(answered, now));
        if (expiry.Escalation is not { } escalation) return;

        delivery.Raise(Prefix + goalId.Value, goalId.Value, request, answered,
            $"Planner brief amendment hold unresolved for {PlannerBriefAmendmentWaitSpec.RevisionRequestedBound.TotalMinutes}+ minutes",
            string.Join(Environment.NewLine,
                $"Goal: {goalId.Value}",
                $"Criterion: {hold.CriterionIndex}",
                $"Request: {hold.RequestId.Value}",
                $"Escalation: {escalation}",
                $"Next: {hold.NextCommands()}"),
            source => Closure(kernel, source));
    }

    private static bool TryRaiseOpenWait(AgentOrchestratorKernel kernel, GoalId goalId, DateTimeOffset now,
        ExpiryNoticeDelivery delivery)
    {
        foreach (var request in kernel.GetPendingHumanInput(goalId))
        {
            if (!PlannerBriefAmendmentWaitSpec.IsAmendmentWait(request)) continue;
            var expiry = PlannerBriefAmendmentWaitSpec.Transition(PlannerBriefAmendmentWaitSpec.Project(request, null),
                new PlannerBriefAmendmentWaitInput.CheckDeadline(request.RequestedAt, now));
            if (expiry.Escalation is not { } escalation) continue;

            delivery.Raise(OpenPrefix + goalId.Value, goalId.Value, request, request.RequestedAt,
                $"Planner brief amendment unanswered for {PlannerBriefAmendmentWaitSpec.OpenBound.TotalMinutes}+ minutes",
                string.Join(Environment.NewLine,
                    $"Goal: {goalId.Value}",
                    $"Request: {request.Id.Value}",
                    $"Escalation: {escalation}",
                    $"Next: {PlannerBriefAmendmentWaitSpec.ResumeCommand(goalId, request.Id)}"),
                source => Closure(kernel, source));
            return true;
        }
        return false;
    }

    private static NotificationDeliverySpec.Input Closure(AgentOrchestratorKernel kernel, ExpiryNoticeDelivery.Snapshot source)
    {
        var request = kernel.HumanInputRequests.FirstOrDefault(candidate => candidate.Id.Value == source.RequestId);
        return request is { WasDismissed: false, IsSyntheticParkedHumanWaitCompletion: false, AnsweredAt: { } answer } &&
            answer.UtcTicks > source.Notice.Key.Generation
            ? NotificationDeliverySpec.Input.Acknowledge : NotificationDeliverySpec.Input.Recover;
    }
}
