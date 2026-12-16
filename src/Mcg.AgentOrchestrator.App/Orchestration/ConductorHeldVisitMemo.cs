using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorHeldVisitMemo(Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal static Lazy<HashSet<string>?> ObserveActionableIntents(OperatorIntentCoordinator? operatorIntents) => new(() =>
    {
        try
        {
            // Intents can arrive after the pre-walk boundary captures its batch.
            return operatorIntents is null ? [] : operatorIntents.ListActionableGoalIds().ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception)
        {
            return null;
        }
    });

    internal bool TryReuse(AgentOrchestratorKernel kernel, GoalId id, string? policyName,
        bool mustWalk, Lazy<HashSet<string>?> currentIntentGoalIds, out ConductorAdvanceOutcome.Held? outcome)
    {
        if (!mustWalk && _entries.TryGetValue(id, out var entry) && Capture(kernel, id, policyName) is { } current)
        {
            var age = current.ObservedAt - entry.ObservedAt;
            if (age >= TimeSpan.Zero && age < RefreshInterval && current.Inputs == entry.Inputs &&
                currentIntentGoalIds.Value is { } actionable && !actionable.Contains(id.Value))
            {
                outcome = entry.Outcome;
                return true;
            }
        }

        // Invalidate before the full walk so early exits also discard the previous outcome.
        Remove(id);
        outcome = null;
        return false;
    }

    internal void Refresh(AgentOrchestratorKernel kernel, GoalId id, string? policyName, ConductorAdvanceOutcome outcome)
    {
        Remove(id);
        if (outcome is ConductorAdvanceOutcome.Held
            { Owner: ConductorHoldOwner.BackgroundAttempt or ConductorHoldOwner.AcceptanceQueue or ConductorHoldOwner.DurableOutbox } held &&
            Capture(kernel, id, policyName) is { } current)
        {
            _entries[id] = new(current.Inputs, current.ObservedAt, held);
        }
    }

    internal void Remove(GoalId id) => _entries.Remove(id);

    internal void Retain(IReadOnlyList<Goal> workingSet)
    {
        if (_entries.Count == 0) return;

        var ids = workingSet.Select(goal => goal.Id).ToHashSet();
        foreach (var id in _entries.Keys.Where(id => !ids.Contains(id)).ToArray())
            Remove(id);
    }

    private (Inputs Inputs, DateTimeOffset ObservedAt)? Capture(AgentOrchestratorKernel kernel, GoalId id, string? policyName)
    {
        if (string.IsNullOrWhiteSpace(policyName)) return null;

        try
        {
            var goal = kernel.GetGoal(id);
            // A full walk must get a chance to route evidence delivered on a previous visit.
            if (HasPendingFindingEvidenceDelivery(goal)) return null;
            return (new(GoalProjectionCache.BuildFingerprint(goal), policyName,
                goal.AutomaticAcceptanceRetryCount, goal.OperatorAcceptanceRegateCount), utcNow());
        }
        catch (Exception)
        {
            // An unreadable snapshot cannot authorize skipping the full walk.
            return null;
        }
    }

    private static bool HasPendingFindingEvidenceDelivery(Goal goal) =>
        goal.Tasks.Any(task => ConductorDriver.HasUnconsumedRetry(task) &&
            goal.Timeline.LastOrDefault(item => item.Kind == ProgressKind.TaskRetried &&
                item.TaskId == task.Id && item.OccurredAt >= task.LatestRetryAt) is { } delivery &&
            FindingEvidenceExecutionClassifier.TryReadEvidenceDeliveryRetry(delivery, out _, out _));

    private sealed record Inputs(string Fingerprint, string PolicyName, int AutomaticRetries, int OperatorRegates);

    private sealed record Entry(Inputs Inputs, DateTimeOffset ObservedAt, ConductorAdvanceOutcome.Held Outcome);
}
