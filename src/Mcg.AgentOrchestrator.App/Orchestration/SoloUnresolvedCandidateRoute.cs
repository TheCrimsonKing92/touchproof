using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloUnresolvedCandidateRoute
{
    internal static AttributedFailureRouteDecision? Decide(Goal goal, SoloBaselineRepairStore store,
        IReadOnlyList<SoloRepairFinding> active, IReadOnlyList<(string FindingKey, string Detail)> escalated,
        string candidate, string main)
    {
        var recorded = goal.LatestAcceptanceFailure;
        var details = new List<string>();
        var tests = new List<string>();
        foreach (var (key, _) in escalated)
        {
            var finding = active.FirstOrDefault(row => SoloBaselineRepairStore.AttributionFindingKey(row) == key);
            if (finding?.Request is null || finding.HasConflictingProofs) return null;

            var (request, allowPass) = store.ResolveAttributionRequest(goal.Id.Value, finding, candidate, main);
            var proof = SoloBaselineRepairStore.FocusedProofIdentity(request, finding, candidate, main, true, allowPass);
            if (store.ReadVerifiedCheck(request, proof) is not { Outcome: "unresolved" or "failed" } receipt ||
                !HasFocusedEscalation(store, goal.Id.Value, key, candidate, main, request, receipt.Detail))
                return null;

            if (string.IsNullOrWhiteSpace(recorded?.AttemptId) || finding.Attempt != recorded.AttemptId ||
                !recorded.FailedChecks.Contains(finding.Check) || !finding.MatchesAttributionPair(candidate, main))
                return AttributedFailureDeveloperRoute.Decide(goal, null, candidate, main);

            tests.Add(finding.Identity);
            details.Add($"Inconclusive focused check for {finding.Identity}: {receipt.Detail}");
        }

        var failure = recorded is { AttemptId: { } attempt, BranchHeadSha: { } branch, MainHeadSha: { } baseline } &&
            !string.IsNullOrWhiteSpace(baseline)
            ? new AttributedFailure("solo", attempt, branch, tests,
                $"Original acceptance failure {attempt}.{Environment.NewLine}" + string.Join(Environment.NewLine, details))
            : null;
        return AttributedFailureDeveloperRoute.Decide(goal, failure, candidate, main);
    }

    // A check can finish after a deadline hold. Require the carried wait and receipt captured
    // at escalation, so a late result cannot turn that hold into a paid retry on replay.
    private static bool HasFocusedEscalation(SoloBaselineRepairStore store, string goal, string key,
        string candidate, string main, string request, string detail)
    {
        using var db = store.Open();
        using var command = SoloBaselineRepairStore.Command(db, """
            SELECT 1 FROM solo_repair_attribution_wait
            WHERE goal = $goal AND finding_key = $key AND candidate = $candidate AND main = $main
                AND state = $state AND request_key = $request
                AND json_extract(evidence, '$.OriginalFirstWaitAt') IS NOT NULL
                AND json_extract(evidence, '$.CheckDetail') = $detail
                AND disposition_at_utc_ticks - first_wait_at_utc_ticks < $budget
            """, ("$goal", goal), ("$key", key), ("$candidate", candidate), ("$main", main),
            ("$state", nameof(SoloRepairAttributionState.AttributionEscalated)), ("$request", request),
            ("$detail", detail), ("$budget", SoloBaselineRepairTransitions.AttributionBudget.Ticks));
        return command.ExecuteScalar() is not null;
    }
}
