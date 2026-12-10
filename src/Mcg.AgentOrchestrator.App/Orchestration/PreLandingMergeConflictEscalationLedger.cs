using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// In-memory evidence of successful writes, owned by one batch loop. Keep the last pair across
// self-clear so a transient clean observation cannot write the same conflict again.
internal sealed class PreLandingMergeConflictEscalationLedger
{
    private readonly Dictionary<string, string> _fingerprints = new(StringComparer.Ordinal);

    internal bool IsEscalated(string goalId, string fingerprint) =>
        _fingerprints.TryGetValue(goalId, out var recorded) && recorded == fingerprint;

    internal void Record(string goalId, string fingerprint) => _fingerprints[goalId] = fingerprint;

    internal Goal[] EscalateExcludedGoals(Goal[] eligible, IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates,
        ConductorDriver driver, ConductorAutonomyPolicy policy, IDictionary<string, ParallelLandingOutcome> results,
        int tick, Action<string> emit)
    {
        foreach (var goal in eligible)
        {
            if (results.ContainsKey(goal.Id.Value) ||
                candidates.First(candidate => candidate.GoalId == goal.Id).ProjectionResult is not
                    GateReadyCandidateProjectionResult.Excluded { Reason: GateReadyCandidateExclusionReason.MergeConflict } exclusion)
                continue;
            var result = driver.TryEscalatePreLandingMergeConflict(goal, policy, exclusion,
                fingerprint => IsEscalated(goal.Id.Value, fingerprint), out var revisionFingerprint);
            if (result is null) continue;
            results[goal.Id.Value] = new ParallelLandingOutcome(result, null);
            Record(goal.Id.Value, revisionFingerprint!);
            eligible = eligible.Where(candidate => candidate.Id != goal.Id).ToArray();
            emit($"ADMISSION tick={tick} result=escalated reason=pre-landing-merge-conflict goal={goal.Id.Value[..8]}");
        }
        return eligible;
    }
}
