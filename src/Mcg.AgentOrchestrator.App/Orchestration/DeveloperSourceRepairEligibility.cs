using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorDriver;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class DeveloperSourceRepairEligibility
{
    internal const string Witness =
        "source-repair route; open Developer-owned source finding; completed upstream Developer; no running processes";

    internal static bool AppliesTo(Goal goal, TaskSpec task) =>
        task.RequiredRole == AgentRole.Tester && OpenSourceFindings(goal, task).Any();

    internal static TaskSpec? FindAvailableDeveloper(Goal goal, TaskSpec task, IReadOnlyList<ReviewFinding> open) =>
        task is { RequiredRole: AgentRole.Tester, Status: WorkTaskStatus.Failed } &&
        FindUpstreamDeveloperTask(goal, task) is { Status: WorkTaskStatus.Completed } developer &&
        !goal.Tasks.Any(candidate => candidate.LastProcess is { IsRunning: true }) &&
        DispatchReadinessRules.BuildIncompleteEarlierStageDependencies(goal, task).Length == 0 &&
        open.Any(IsSourceFinding)
            ? developer
            : null;

    // The scheduler binds retained evidence to the current request and execution context.
    // A fresh result has that binding from the active attempt.
    internal static ActionableCandidateRedAttribution? Attribute(
        Goal goal, TaskSpec task, string candidateSha, IReadOnlyList<FindingEvidenceArmReceipt> arms,
        FindingEvidenceBatch batch)
    {
        var open = OpenSourceFindings(goal, task).ToArray();
        if (FindAvailableDeveloper(goal, task, open) is null ||
            arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate) is not
            {
                Accepted: true, Disposition: FindingEvidenceArmDisposition.Red,
                ExecutedTestCount: > 0, FailingTestIdentities.Count: > 0
            } candidate ||
            !string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase))
            return null;

        var baseline = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Baseline);
        var (failures, baselineFailures) = CandidateRedBaselineInheritance.AttributableFailures(candidate, baseline);
        if (failures is not { Count: > 0 }) return null;

        // Preserve the more precise per-member attribution when available. The open source
        // finding is sufficient for repair when the failing test belongs to shared setup.
        return FindingEvidenceCandidateAttribution.TryAttribute(candidateSha, arms, batch, _ => true) ??
            new(open, failures, candidate.TestResultPaths ?? [], baselineFailures);
    }

    private static IEnumerable<ReviewFinding> OpenSourceFindings(Goal goal, TaskSpec task) =>
        ReviewFindings.GetOpenBlockingFindings(task.LastVerification?.MergedReviewFindings ?? [],
            goal.EffectiveAcceptanceCriteriaCorrections).Where(IsSourceFinding);

    internal static bool IsSourceFinding(ReviewFinding finding) =>
        finding.Category is FindingCategory.Correctness or FindingCategory.TestCoverage or
            FindingCategory.SpecCompliance or FindingCategory.CodeQuality;
}
