using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns visibility of an existing evidence hold; admission and closure retain their decisions.
internal sealed class StalledEvidenceWaitAttention(
    ICollaborationItemStore store, Func<Goal, IReadOnlyList<HumanInputRequest>?> pending)
{
    internal const string Prefix = "stalled-evidence-wait:";

    internal static bool HoldsStalledWait(GoalStatus status) =>
        status is GoalStatus.Verified or GoalStatus.WaitingForHuman or GoalStatus.AcceptanceFailed;

    internal void ReconcileAll(IEnumerable<Goal> goals)
    {
        var open = store.GetAttentionQueueSummaryAsync().GetAwaiter().GetResult()
            .Where(item => !CollaborationItemLifecycle.IsTerminal(item.Status) &&
                item.CorrelationKey?.StartsWith(Prefix, StringComparison.Ordinal) == true)
            .Select(item => item.GoalId).ToHashSet(StringComparer.Ordinal);
        foreach (var goal in goals.Where(goal => HoldsStalledWait(goal.Status) || open.Contains(goal.Id.Value)))
            PassedGateHoldFaultIsolation.Run(goal, "reconcile-stalled-evidence-wait-attention", () => Reconcile(goal));
    }

    internal void Reconcile(Goal goal)
    {
        // An unavailable kernel is not evidence that the hold cleared.
        if (pending(goal) is { } requests) Reconcile(goal, requests);
    }

    internal void Reconcile(Goal goal, IReadOnlyList<HumanInputRequest> requests) => Reconcile(store, goal, requests);

    internal static void Reconcile(ICollaborationItemStore store, Goal goal, IReadOnlyList<HumanInputRequest> requests,
        DateTimeOffset? observedAt = null, Action<string>? progress = null)
    {
        var delivery = new ExpiryNoticeDelivery(store, observedAt ?? DateTimeOffset.UtcNow, progress);
        NotificationDeliverySpec.Input Closure(ExpiryNoticeDelivery.Snapshot source) =>
            goal.Status == GoalStatus.Parked || requests.Any(request => request.Id.Value == source.RequestId)
                ? NotificationDeliverySpec.Input.Recover : NotificationDeliverySpec.Input.Acknowledge;

        var key = Prefix + goal.Id.Value;
        var stalled = FindStall(goal, requests);
        if (stalled is null)
            delivery.Close(key, "Stalled evidence wait cleared.", Closure);
        else
            delivery.Raise(key, goal.Id.Value, stalled.Value.Wait, stalled.Value.Wait.RequestedAt,
                $"evidence wait open after {stalled.Value.Owner} completed",
                BuildBody(goal, stalled.Value.Wait, stalled.Value.Owner, stalled.Value.Task), Closure);
    }

    private static (HumanInputRequest Wait, string Owner, TaskSpec Task)? FindStall(
        Goal goal, IReadOnlyList<HumanInputRequest> requests)
    {
        if (!HoldsStalledWait(goal.Status) ||
            GroupedAdmissionLandingHold.FindBlockingWait(requests, goal) is not { } wait ||
            wait.Kind != HumanWaitKind.ProspectiveAcceptanceEvidence ||
            !string.Equals(wait.PlannerEvidence?.Availability, "post-implementation", StringComparison.OrdinalIgnoreCase))
            return null;
        var owner = wait.EvidenceOwner?.Trim().ToLowerInvariant();
        if (owner is not ("developer" or "tester" or "reviewer")) return null;
        var role = owner switch
        {
            "developer" => AgentRole.Developer,
            "tester" => AgentRole.Tester,
            _ => AgentRole.Reviewer
        };
        var task = goal.Tasks.Where(task => task.RequiredRole == role && task.LastDispatch is not null)
            .MaxBy(task => task.LastDispatch!.DispatchedAt);
        return task?.Status == WorkTaskStatus.Completed ? (wait, owner, task) : null;
    }

    private static string BuildBody(Goal goal, HumanInputRequest wait, string owner, TaskSpec task)
    {
        var requestPrefix = ShortId(wait.Id.Value);
        var note = goal.Timeline.LastOrDefault(entry => entry.Kind == ProgressKind.TaskNote &&
            (entry.Message.StartsWith($"REVIEWER_VERDICT_EVIDENCE_SKIPPED request={requestPrefix} ", StringComparison.Ordinal) ||
             entry.Message.StartsWith($"ROLE_REPORT_EVIDENCE_SKIPPED request={requestPrefix} ", StringComparison.Ordinal)));
        return string.Join(Environment.NewLine,
            $"Wait: {wait.Id.Value}",
            $"Owner: {owner}",
            $"Owner task: {task.Id.Value}",
            $"Last closure attempt: {note?.Message ?? "no closure attempt recorded"}",
            $"Answer: attention answer {ShortId(goal.Id.Value)} {requestPrefix} --text-file <path>");
    }

    private static string ShortId(string value) => value[..Math.Min(8, value.Length)];
}
