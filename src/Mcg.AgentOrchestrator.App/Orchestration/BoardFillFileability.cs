using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record BoardFillDraftAssessment(BoardFillPremiseVerification Verification,
    IReadOnlyList<AuthorBriefDraftCheck> PreflightChecks, BoardFillScopeProposal Scope,
    bool Fileable, IReadOnlyList<string> FailingReasons);

internal static class BoardFillFileability
{
    internal static BoardFillDraftAssessment Evaluate(BoardFillDraftRound round, string? markdown,
        BoardFillPremiseVerification verification, IReadOnlyList<AuthorBriefDraftCheck> preflight,
        BoardFillScopeProposal scope, BacklogItem? current, IReadOnlyList<Goal> goals,
        Func<BacklogItem, BacklogReadiness> readiness, IReadOnlyList<BoardFillLandedTestEvidence>? landed = null)
    {
        var reasons = new List<string>();
        if (round.Outcome != "draft") reasons.Add("outcome:" + round.Outcome);
        if (round.Checks.Count == 0) reasons.Add("structural:missing-checks");
        reasons.AddRange(round.Checks.Where(check => !check.Passed).Select(check => "structural:" + check.Name));
        if (round.DraftRejection is { } rejection) reasons.Add(rejection);
        if (markdown is null) reasons.Add("draft-unreadable");
        if (verification.Status != "complete")
            reasons.Add($"verification:{verification.Status}" + (verification.Detail is null ? "" : " " + verification.Detail));
        // Do not accept vacuous truth or incomplete injected results as verification.
        if (verification.Status == "complete" && (verification.BulletCount == 0 ||
            verification.BulletCount != BoardFillVerifierContract.BulletCount(BoardFillVerifierContract.Premise(markdown ?? "")) ||
            verification.Verdicts.Count != verification.BulletCount ||
            !verification.Verdicts.Select(verdict => verdict.Bullet).Order().SequenceEqual(Enumerable.Range(1, verification.BulletCount))))
            reasons.Add("verification:incomplete");
        reasons.AddRange(verification.Verdicts.Where(verdict => verdict.Verdict != "verified")
            .Select(verdict => $"premise-bullet-{verdict.Bullet}:{verdict.Verdict}"));
        if (preflight.Count != 4) reasons.Add("preflight:missing-checks");
        reasons.AddRange(preflight.Where(check => !check.Passed).Select(check => check.Name));
        if (current is null) reasons.Add("backlog-missing");
        else
        {
            if (BoardFillReadyItemSelector.ChangeStamp(current) != round.ChangeStamp) reasons.Add("backlog-changed");
            var linked = goals.Where(goal => goal.SourceBacklogItemId == current.Id && !goal.IsTerminal)
                .OrderBy(goal => goal.Id.Value, StringComparer.Ordinal).ToArray();
            reasons.AddRange(linked.Select(goal => "backlog-linked-goal:" + goal.Id.Value));
            var condition = BoardFillReadyItemSelector.IneligibleCondition(current, linked.Length > 0);
            if (condition is not null)
                reasons.Add("backlog-ineligible:" + condition);
            else if (readiness(current) is { Eligible: false } blocked)
                reasons.Add($"backlog-ineligible:readiness {blocked.Suffix.Trim()}".TrimEnd());
        }
        string? landedGoalId = null;
        if (landed is { Count: > 0 } && ScopeTestPaths(markdown) is { Length: > 0 } paths)
        {
            var match = landed.OrderBy(entry => entry.GoalId, StringComparer.Ordinal)
                .ThenBy(entry => entry.Commit, StringComparer.Ordinal)
                .FirstOrDefault(entry => !string.IsNullOrWhiteSpace(entry.Commit) &&
                    new HashSet<string>(entry.ChangedTests, StringComparer.Ordinal).IsSupersetOf(paths));
            if (match is not null)
            {
                landedGoalId = match.GoalId;
                reasons.Add($"already-landed:goal {match.GoalId} commit {match.Commit} test {paths[0]}");
            }
        }
        if (markdown is not null &&
            BoardFillNearDuplicate.LinkedCompletedGoal(markdown, round.BacklogItemId, goals) is { } duplicate &&
            (landedGoalId is null || !duplicate.Id.StartsWith(landedGoalId, StringComparison.Ordinal)))
            reasons.Add($"already-landed:goal {duplicate.Id} near-duplicate");
        return new(verification, preflight, scope, reasons.Count == 0, reasons);
    }

    internal static string[] ScopeTestPaths(string? markdown)
    {
        if (markdown is null) return [];
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        if (BriefScopeSectionSelector.FindScopeRegion(lines) is not { } scope) return [];
        // CitedPaths folds case within a call. Keep distinct case-sensitive git names across citations.
        return lines[scope.Start..scope.End].SelectMany(line => line.Split([' ', '\t', '`', ','], StringSplitOptions.RemoveEmptyEntries))
            .SelectMany(BoardFillNearDuplicate.CitedPaths)
            .Where(path => path.StartsWith("tests/", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
