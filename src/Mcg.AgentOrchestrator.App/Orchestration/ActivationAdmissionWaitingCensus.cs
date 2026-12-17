using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// One tick's admission decisions; held goals are not evidence of missed admission.
internal sealed class ActivationAdmissionWaitingCensus
{
    private readonly Dictionary<string, ConductorBatchLoop.SoloAcceptanceAdmissionKind> _decisions = new(StringComparer.Ordinal);

    internal void Clear() => _decisions.Clear();

    internal void Record(GoalId goalId, ConductorBatchLoop.SoloAcceptanceAdmissionKind kind) =>
        _decisions[goalId.Value] = kind;

    internal static bool WidthFilled(ConductorBatchLoop.LiveAcceptanceCensus? live, int width) =>
        live is { CaptureFailure: null } && live.OccupiedCount >= width;

    // A filled width admits nothing this tick. Goals queued behind a live gate, including one the
    // predecessor admitted before handoff, are not evidence that this build failed to admit.
    internal int Count(IReadOnlyList<Goal> orderedEligible, IReadOnlyDictionary<string, ParallelLandingOutcome> results,
        bool widthFilled = false) =>
        widthFilled ? 0 : orderedEligible.Count(goal =>
        {
            if (goal.Status != GoalStatus.Verified) return false;
            var hasResult = results.TryGetValue(goal.Id.Value, out var result);
            if (result?.SlotIndex is not null) return false;
            return _decisions.TryGetValue(goal.Id.Value, out var kind)
                ? kind == ConductorBatchLoop.SoloAcceptanceAdmissionKind.Admissible
                : !hasResult;
        });
}
