using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record HeldDecisionIdentity(
    GoalLifecycleState State, ConductorHoldOwner Owner,
    string? Stage, string? Action, int? Rung, string? DiscriminatingEvidence,
    string Subject, ConductorHoldWakeCondition? WakeCondition,
    UnchangedCandidateHoldReason? TypedReason, string? AmendmentIdentity, string? OperatorEvidenceIdentity)
{
    internal static HeldDecisionIdentity From(ConductorAdvanceOutcome.Held held) => new(
        held.State, held.Owner, held.Decision?.Stage, held.Decision?.Action, held.Decision?.Rung,
        held.Decision?.DiscriminatingEvidence, held.StableIdentity ?? TrainEjectionReport.OriginalHoldReason(held),
        held.WakeCondition, held.TypedReason, held.AmendmentRevisionPending?.Identity,
        held.OperatorEvidenceConsistency?.Identity);
}

internal sealed class HeldDecisionJournal
{
    private readonly Dictionary<string, (HeldDecisionIdentity Identity, string Line)> _last = new(StringComparer.Ordinal);

    internal (bool DisplayChanged, bool Journal) Record(string goalId, ConductorAdvanceOutcome outcome,
        string progressLine, Dictionary<string, string> lastGoalDisposition, List<string> changedGoalLines,
        bool alwaysRecord = false)
    {
        lastGoalDisposition.TryGetValue(goalId, out var priorLine);
        var displayChanged = ConductorBatchLoop.RecordChangedDisposition(
            goalId, progressLine, lastGoalDisposition, changedGoalLines, alwaysRecord);
        if (outcome is not ConductorAdvanceOutcome.Held held)
        {
            _last.Remove(goalId);
            return (displayChanged, displayChanged);
        }

        var identity = HeldDecisionIdentity.From(held);
        // Retry and escalation paths can change the displayed disposition outside the walk.
        var journal = alwaysRecord || !_last.TryGetValue(goalId, out var prior)
            || prior.Identity != identity || prior.Line != priorLine;
        _last[goalId] = (identity, progressLine);
        return (displayChanged, journal);
    }
}
