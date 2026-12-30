using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorHeldVisitMemo(Func<DateTimeOffset> utcNow)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    private static readonly AsyncLocal<Func<int, SpawnProcessIdentity?>?> ProcessIdentityReader = new();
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
        bool mustWalk, OperatorIntentCoordinator? operatorIntents, out ConductorAdvanceOutcome.Held? outcome,
        ConductorHeldVisitWakeProbe? wakeProbe = null)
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
                if (age < TimeSpan.Zero || (entry.Outcome.WakeCondition is null or
                    ConductorHoldWakeCondition.PreTesterPlanningAttemptChanged && age >= RefreshInterval))
                    events |= ConductorHeldVisitEvent.DeadlineReached;
                if (current.Inputs != entry.Inputs) events |= ConductorHeldVisitEvent.InputsChanged;
                if (events == ConductorHeldVisitEvent.TickBoundary && entry.Outcome.WakeCondition is { } condition &&
                    !IsStillWaiting(kernel, id, policyName, current.Inputs, condition, wakeProbe))
                    events |= ConductorHeldVisitEvent.DeadlineReached;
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
        else if (outcome is ConductorAdvanceOutcome.Held { WakeCondition: not null } waiting &&
            Capture(kernel, id, policyName) is { } wakeInputs)
        {
            phase = ConductorHeldVisitTransitions.Next(phase, ConductorHeldVisitEvent.HeldRecorded);
            _entries[id] = new(phase, wakeInputs.Inputs, wakeInputs.ObservedAt, waiting);
        }
    }

    internal static ConductorHoldWakeCondition.WorkerProcessExited? RunningWorkerWakeCondition(Goal goal, string? runningHoldReason)
    {
        if (runningHoldReason is not null || FindRunningWorker(goal) is not { } task ||
            task.LastProcess is not { ProcessId: > 0, ProcessIdentityStartedAt: { } startedAt, WasGracefullyDetachedByConductor: false } process ||
            SandboxPreparationStartStatus.RunningReason(goal) is not null)
            return null;

        return new(goal.Id, task.Id, process.ProcessId, startedAt, task.Status, process.ProcessIdentityImagePath);
    }

    private bool IsStillWaiting(AgentOrchestratorKernel kernel, GoalId id, string? policyName, Inputs recorded,
        ConductorHoldWakeCondition condition, ConductorHeldVisitWakeProbe? probe)
    {
        try
        {
            return condition switch
            {
                ConductorHoldWakeCondition.LaunchDeadlineCaptureCompleted capture when capture.GoalId == id =>
                    probe?.DeadlineCapture?.IsPendingWithinBound(id, capture.RequestKey) == true,
                ConductorHoldWakeCondition.PreTesterPlanningAttemptChanged planning when planning.GoalId == id =>
                    PreTesterPlanningHoldWakeProbe.IsStillWaiting(planning, utcNow()),
                ConductorHoldWakeCondition.WorkerProcessExited worker when worker.GoalId == id &&
                    probe is not null =>
                    RefreshAndCheckWorker(kernel, id, policyName, recorded, worker, probe),
                _ => false
            };
        }
        catch (Exception)
        {
            // An unreadable wake condition requires the full walk.
            return false;
        }
    }

    private bool RefreshAndCheckWorker(AgentOrchestratorKernel kernel, GoalId id, string? policyName, Inputs recorded,
        ConductorHoldWakeCondition.WorkerProcessExited worker, ConductorHeldVisitWakeProbe probe)
    {
        var goal = kernel.GetGoal(id);
        // Reuse still has to reconcile exit artifacts and detect hung workers.
        var holdReason = ConductorTickStepLedger.Measure("walk-running-refresh",
            () => DetachedDispatchHoldReasonBuilder.Build(goal, probe.RefreshRunningDispatches()));
        if (Capture(kernel, id, policyName) is not { } refreshed || refreshed.Inputs != recorded)
        {
            probe.ChangedGoalIds.Add(id);
            return false;
        }

        var currentGoal = kernel.GetGoal(id);
        if (holdReason is not null || FindRunningWorker(currentGoal) is not { } task || task.Id != worker.TaskId ||
            task.Status != worker.TaskStatus ||
            task.LastProcess is not { WasGracefullyDetachedByConductor: false } process ||
            process.ProcessId != worker.ProcessId || process.ProcessIdentityStartedAt != worker.IdentityStartedAt ||
            process.ProcessIdentityImagePath != worker.IdentityImagePath ||
            SandboxPreparationStartStatus.RunningReason(currentGoal) is not null)
            return false;

        var identity = (ProcessIdentityReader.Value ?? ReadLiveProcessIdentity)(worker.ProcessId);
        return identity is not null && identity.ProcessId == worker.ProcessId && identity.StartedAt == worker.IdentityStartedAt &&
            (worker.IdentityImagePath is not { Length: > 0 } image ||
                SpawnProcessIdentityReader.EvaluateRecordedIdentity(
                    new(worker.ProcessId, worker.IdentityStartedAt, image), identity, out _) == SpawnTrackedProcessStatus.LiveMatch) &&
            !probe.ProgressiveReviewRequiresWalk();
    }

    private static TaskSpec? FindRunningWorker(Goal goal)
    {
        var workers = goal.Tasks.Where(task => task.LastProcess is { IsRunning: true } ||
            task.Status == WorkTaskStatus.Running && task.CompletionBuildEvidence is { IsPending: true }).Take(2).ToArray();
        return workers is [{ Status: WorkTaskStatus.Running, LastProcess.IsRunning: true } worker] ? worker : null;
    }

    private static SpawnProcessIdentity? ReadLiveProcessIdentity(int processId)
    {
        using var process = Process.GetProcessById(processId);
        return SpawnProcessIdentityReader.TryRead(process, out var identity) && !process.HasExited ? identity : null;
    }

    internal static IDisposable UseProcessIdentityReader(Func<int, SpawnProcessIdentity?> readIdentity)
    {
        var scope = new ProcessIdentityReaderScope(ProcessIdentityReader.Value);
        ProcessIdentityReader.Value = readIdentity;
        return scope;
    }

    private sealed class ProcessIdentityReaderScope(Func<int, SpawnProcessIdentity?>? previous) : IDisposable
    {
        public void Dispose() => ProcessIdentityReader.Value = previous;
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

internal sealed record ConductorHeldVisitWakeProbe(
    FocusedEvidenceDeadlineCaptureStep? DeadlineCapture,
    Func<ProcessBatchExecutionResult?> RefreshRunningDispatches,
    HashSet<GoalId> ChangedGoalIds,
    Lazy<bool>? RunningGlances,
    Func<bool>? HasPendingSteering)
{
    internal bool ProgressiveReviewRequiresWalk() => RunningGlances?.Value == true || HasPendingSteering?.Invoke() == true;
}
