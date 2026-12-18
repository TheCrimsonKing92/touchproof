using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorHeldVisitMemo(Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    private readonly Dictionary<GoalId, Entry> _entries = [];

    private static bool HasNoActionableOperatorIntent(OperatorIntentCoordinator? operatorIntents, GoalId id)
    {
        try
        {
            // Intents can arrive after the pre-walk boundary and between goal visits.
            return operatorIntents is null ||
                !operatorIntents.ListActionableGoalIds().Contains(id.Value, StringComparer.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal bool TryReuse(AgentOrchestratorKernel kernel, GoalId id, string? policyName,
        bool mustWalk, OperatorIntentCoordinator? operatorIntents, out ConductorAdvanceOutcome.Held? outcome)
    {
        var events = ConductorHeldVisitEvent.TickBoundary;
        if (mustWalk) events |= ConductorHeldVisitEvent.ForcedWalk;

        _entries.TryGetValue(id, out var entry);
        var phase = entry?.Phase ?? ConductorHeldVisitPhase.Observed;
        if (!mustWalk && entry is { Phase: ConductorHeldVisitPhase.WaitingForChange })
        {
            if (Capture(kernel, id, policyName) is not { } current)
            {
                events |= ConductorHeldVisitEvent.InputsChanged;
            }
            else
            {
                var age = current.ObservedAt - entry.ObservedAt;
                if (age < TimeSpan.Zero || age >= RefreshInterval) events |= ConductorHeldVisitEvent.DeadlineReached;
                if (current.Inputs != entry.Inputs) events |= ConductorHeldVisitEvent.InputsChanged;
                if (events == ConductorHeldVisitEvent.TickBoundary && !HasNoActionableOperatorIntent(operatorIntents, id))
                    events |= ConductorHeldVisitEvent.OperatorIntentActionable;
            }
        }

        if (entry is not null && ConductorHeldVisitTransitions.AuthorizesReuse(phase, events))
        {
            outcome = entry.Outcome;
            return true;
        }

        // Invalidate before the walk so an interrupted walk cannot make the hold reusable.
        var next = ConductorHeldVisitTransitions.Next(phase, events);
        if (entry is not null && next != phase) _entries[id] = entry with { Phase = next };
        outcome = null;
        return false;
    }

    internal void Refresh(AgentOrchestratorKernel kernel, GoalId id, string? policyName, ConductorAdvanceOutcome outcome)
    {
        _entries.Remove(id, out var previous);
        var phase = ConductorHeldVisitTransitions.Next(previous?.Phase ?? ConductorHeldVisitPhase.Observed,
            ConductorHeldVisitEvent.FullWalkCompleted);
        if (outcome is ConductorAdvanceOutcome.Held
            { Owner: ConductorHoldOwner.BackgroundAttempt or ConductorHoldOwner.AcceptanceQueue or ConductorHoldOwner.DurableOutbox } held &&
            Capture(kernel, id, policyName) is { } current)
        {
            phase = ConductorHeldVisitTransitions.Next(phase, ConductorHeldVisitEvent.HeldRecorded);
            _entries[id] = new(phase, current.Inputs, current.ObservedAt, held);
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

    private sealed record Entry(ConductorHeldVisitPhase Phase, Inputs Inputs, DateTimeOffset ObservedAt,
        ConductorAdvanceOutcome.Held Outcome);
}
