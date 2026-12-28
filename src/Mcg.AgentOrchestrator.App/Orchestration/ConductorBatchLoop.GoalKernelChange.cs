using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Captures kernel mutation before the loop adds its own disposition telemetry.
internal static class GoalKernelChange
{
    // A fresh watch reports the current hold to the console. Polling a pending
    // build without a transition should not create another policy decision.
    internal static bool IsUnchangedBuildPoll(Goal goal, IReadOnlyCollection<GoalId> changedGoalIds) =>
        !changedGoalIds.Contains(goal.Id) && goal.PendingTimeline.Count == 0 &&
        goal.Tasks.Any(task => task.CompletionBuildEvidence is { IsPending: true });

    internal static void IncludePendingTimeline(AgentOrchestratorKernel kernel, ISet<GoalId> changedGoalIds)
    {
        changedGoalIds.UnionWith(kernel.RefreshState.TerminalWrites.Keys);
        foreach (var goal in kernel.Goals)
            if (goal.PendingTimeline.Count > 0)
                changedGoalIds.Add(goal.Id);
    }

    internal static Dictionary<GoalId, ProgressEvent?> CapturePendingTimeline(AgentOrchestratorKernel kernel) =>
        kernel.Goals.ToDictionary(goal => goal.Id, goal => goal.PendingTimeline.LastOrDefault());

    // Only expand a scheduled save. Seed history and a held disposition alone
    // wait for the next goal save, as do entries behind a checkpoint hold.
    internal static void AddTickTimeline(
        AgentOrchestratorKernel kernel, HashSet<GoalId> changedGoalIds,
        IReadOnlyDictionary<GoalId, ProgressEvent?> baseline, IEnumerable<string> held,
        IReadOnlyCollection<GoalId> swept, IReadOnlyCollection<GoalId> durable)
    {
        if (changedGoalIds.Count == 0) return;

        var pending = new HashSet<GoalId>();
        IncludePendingTimeline(kernel, pending);
        pending.ExceptWith(changedGoalIds);
        pending.ExceptWith(swept);
        pending.ExceptWith(durable);
        pending.ExceptWith(held.Select(value => new GoalId(value)));

        foreach (var id in pending)
        {
            if (kernel.RefreshState.TerminalWrites.ContainsKey(id))
            {
                changedGoalIds.Add(id);
                continue;
            }

            var entries = kernel.GetGoal(id).PendingTimeline;
            var count = entries.Count;
            if (count > 0 && entries[^1].TickOutcome?.OutcomeKind == nameof(ConductorAdvanceOutcome.Held))
                count--;
            if (count > 0 && !ReferenceEquals(entries[count - 1], baseline.GetValueOrDefault(id)))
                changedGoalIds.Add(id);
        }
    }

    internal static IReadOnlyDictionary<GoalId, string> CaptureAll(AgentOrchestratorKernel kernel) =>
        kernel.Goals.ToDictionary(goal => goal.Id, Capture);

    internal static IEnumerable<GoalId> ChangedSince(
        AgentOrchestratorKernel kernel,
        IReadOnlyDictionary<GoalId, string> baseline,
        IEnumerable<string> checkpointHeldGoalIds,
        IReadOnlyCollection<GoalId> persistedSweepGoalIds)
    {
        var held = checkpointHeldGoalIds.ToHashSet(StringComparer.Ordinal);
        return kernel.Goals
            .Where(goal => !held.Contains(goal.Id.Value) && !persistedSweepGoalIds.Contains(goal.Id) &&
                baseline.TryGetValue(goal.Id, out var before) &&
                !string.Equals(before, Capture(goal), StringComparison.Ordinal))
            .Select(goal => goal.Id);
    }

    internal static string Capture(Goal goal) =>
        GoalProjectionCache.BuildFingerprint(goal) + "|" + string.Join("|", goal.Tasks
            .OrderBy(task => task.Id.Value, StringComparer.Ordinal)
            .Select(task => string.Join(":", task.Id.Value,
                task.VerificationHistoryCount,
                task.VerificationHistory.Sum(record => record.FindingEvidenceReceipts?.Count ?? 0),
                task.LatestRetryAt?.UtcTicks, task.PendingRetryCause)));

    internal static bool Changed(string before, AgentOrchestratorKernel kernel, GoalId goalId) =>
        kernel.Goals.FirstOrDefault(goal => goal.Id == goalId) is not { } current ||
        !string.Equals(before, Capture(current), StringComparison.Ordinal);
}
