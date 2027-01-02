using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorStewardApparatusGateDetector(string directory)
{
    internal const string CaseLetter = "I";
    internal const string CaseReference = "steward-case=I";
    internal const string PrecedentPrefix = CaseReference + " trigger=";
    internal const string Regate = "apparatus-gate=regate";

    internal static bool Admits(Goal goal, AdjudicateOperatorIntentPayload payload)
    {
        var references = payload.EvidenceReferences ?? [];
        return goal.Status == GoalStatus.AcceptanceFailed &&
            goal.LatestAcceptanceFailure is { BranchHeadSha: { Length: > 0 } head } &&
            string.Equals(payload.Shape?.Trim(), "reopen-regate", StringComparison.OrdinalIgnoreCase) &&
            payload.Precedent?.StartsWith(PrecedentPrefix, StringComparison.Ordinal) == true &&
            references.Where(r => r?.StartsWith("steward-case=", StringComparison.Ordinal) == true)
                .SequenceEqual([CaseReference]) &&
            references.Where(r => r?.StartsWith("branch-head=", StringComparison.Ordinal) == true)
                .SequenceEqual([$"branch-head={head}"], StringComparer.OrdinalIgnoreCase);
    }

    internal ConductorStewardTrigger? Detect(Goal goal)
    {
        if (goal.Status != GoalStatus.AcceptanceFailed || goal.CurrentHold is not null ||
            goal.LatestAcceptanceFailure is not { AttributionPending: null } failure) return null;
        var task = goal.Tasks.LastOrDefault(t => t.RequiredRole == AgentRole.Developer && t.Status == WorkTaskStatus.Completed)
            ?? goal.Tasks.LastOrDefault(t => t.Status == WorkTaskStatus.Completed);
        if (task is null) return null;

        var head = failure.BranchHeadSha ?? "not-recorded";
        var references = new List<string> { CaseReference, $"branch-head={head}" };
        var details = new List<string>();
        ConductorStewardTrigger Decision(string? reason)
        {
            references.Add(reason is null ? Regate : "apparatus-gate=escalate");
            if (reason is not null) references.Add($"apparatus-reason={reason}");
            var evidence = $"goal={goal.Id.Value} head={head} attempt={failure.AttemptId ?? "not-recorded"} " +
                $"lanes=[{string.Join("; ", details)}]";
            return new(goal.Id.Value, task.Id.Value, head, ConductorStewardTriggerKind.AcceptanceApparatusGateFailure,
                failure.OccurredAt, reason is null
                    ? $"Reopen acceptance because every failed lane qualifies and focused checks passed. Repeating the gate costs capacity. {evidence}"
                    : $"Apparatus gate escalation reason={reason} {evidence}", "", references, []);
        }

        var lanes = AcceptanceAttributionLaneScope.FromCombinedFailedChecks(failure.FailedChecks)?.Names ?? failure.FailedChecks;
        var summary = failure.CheckAttributions ?? [];
        foreach (var lane in lanes)
            details.Add($"lane={lane} signature={summary.FirstOrDefault(a => a.CheckName == lane)?.Evidence ?? "not-recorded"}");
        if (string.IsNullOrWhiteSpace(failure.BranchHeadSha)) return Decision("branch-head-missing");
        if (string.IsNullOrWhiteSpace(failure.AttemptId)) return Decision("attempt-not-recorded");
        references.Add($"acceptance-attempt:{failure.AttemptId}");
        GateFailureClassificationReader.Attempt? attempt;
        var problems = new List<string>();
        try
        {
            attempt = GateFailureClassificationReader.ReadById(directory, failure.AttemptId, problems, out _);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Decision("attempt-unreadable");
        }
        if (attempt is null || attempt.Id != failure.AttemptId || problems.Count > 0 || attempt.Exclusion is not null)
            return Decision("attempt-unreadable");

        var recorded = AcceptanceAttributionLaneScope.FromCombinedFailedChecks(attempt.FailedChecks)?.Names ?? attempt.FailedChecks;
        if (lanes.Count == 0 || !lanes.ToHashSet(StringComparer.Ordinal).SetEquals(recorded))
            return Decision("failed-checks-mismatch");

        details.Clear();
        var candidateLanes = new List<string[]>();
        var hasApparatus = false;
        var unmatched = false;
        foreach (var lane in lanes)
        {
            // Project only the failed check. Reruns, denials and read problems belong to the same attempt.
            var row = GateFailureClassificationReport.Classify(attempt with { FailedChecks = [lane] });
            var attribution = summary.FirstOrDefault(a => a.CheckName == lane);
            var slug = AcceptanceArtifactFileNames.Slug(lane);
            var signature = row.Tests.FirstOrDefault(t => t.Lane == slug)?.Test
                ?? attempt.Attributions.FirstOrDefault(a => a.CheckName == lane)?.Evidence ?? attribution?.Evidence;
            if (string.IsNullOrWhiteSpace(signature)) signature = "not-recorded";
            details.Add($"lane={lane} cause={row.Cause} signature={signature}");
            references.Add($"lane-classification={lane}|{row.Cause}");
            references.Add($"lane-signature={lane}|{signature}");
            foreach (var evidence in row.DecisiveEvidence)
                references.Add($"lane-evidence={lane}|{evidence}");

            var introduced = summary.Any(a => a.CheckName == lane && a.Origin == AcceptanceFailureOrigin.Introduced) ||
                attempt.Attributions.Any(a => a.CheckName == lane && a.Origin == (int)AcceptanceFailureOrigin.Introduced);
            var qualifies = row.Cause is "apparatus-or-environment" or "flake-denied";
            hasApparatus |= qualifies;
            if (introduced || row.Cause == "candidate")
            {
                candidateLanes.Add(row.Tests.Where(test => test.Lane == slug).Select(test => test.Test).ToArray());
                continue;
            }
            unmatched |= !qualifies ||
                signature == "not-recorded" || row.DecisiveEvidence.Count == 0 ||
                (failure.IsEnvironmentalApparatus || attribution?.Cause == AcceptanceFailureCause.EnvironmentalApparatus)
                    && row.Cause != "apparatus-or-environment";
        }
        if (candidateLanes.Count > 0)
        {
            if (candidateLanes.Count == 1 && !unmatched && FocusedEvidence(goal, head) is (string focused, null))
            {
                var census = ConductorStewardCrossGoalFailureCensus.Evaluate(directory, attempt.GoalPrefix, candidateLanes[0]);
                if (census.Positive)
                {
                    references.AddRange(census.Tests.Select(test => test.Reference));
                    references.Add($"focused-evidence:{focused}");
                    return Decision(null);
                }
            }
            return Decision(hasApparatus ? "mixed-candidate-apparatus" : "candidate-attributed");
        }
        if (unmatched) return Decision("unmatched-signature");

        var (pointer, reason) = FocusedEvidence(goal, head);
        if (reason is not null) return Decision(reason);
        references.Add($"focused-evidence:{pointer}");
        return Decision(null);
    }

    private static (string? Pointer, string? Reason) FocusedEvidence(Goal goal, string head)
    {
        var focused = goal.Tasks.SelectMany(t => t.PreReviewEvidenceHistory)
            .Where(r => r.GoalId == goal.Id.Value)
            .Select(r => (r.CandidateSha, At: r.RecordedAt, Pointer: r.EvidencePointer,
                Green: r.Disposition == PreReviewEvidenceDisposition.Green && r.PassedCheckCount > 0 &&
                r.FailedCheckCount == 0 && r.FailingTestIdentities.Count == 0 && r.Checks.All(c => c.Passed)))
            .Concat(goal.Tasks.SelectMany(t => t.VerificationHistory)
                .SelectMany(v => (v.FindingEvidenceReceipts ?? []).Select(r =>
                    (r.CandidateSha, At: v.CompletedAt, Pointer: (string?)r.ReceiptId,
                     Green: r.Accepted && r.Passed && r.Arms?.Any(a => a.Arm == FindingEvidenceArm.Candidate &&
                         a.Accepted && a.Passed && a.Disposition == FindingEvidenceArmDisposition.Green &&
                         string.Equals(a.Sha, head, StringComparison.OrdinalIgnoreCase)) == true))))
            .ToArray();
        if (focused.Length == 0) return (null, "focused-evidence-missing");
        var latest = focused.Where(r => string.Equals(r.CandidateSha, head, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.At).ThenBy(r => r.Green).FirstOrDefault();
        if (latest.CandidateSha is null) return (null, "focused-evidence-stale-head");
        if (!latest.Green) return (null, "focused-evidence-not-passed");
        if (string.IsNullOrWhiteSpace(latest.Pointer)) return (null, "focused-evidence-unresolved");
        return (latest.Pointer, null);
    }
}
