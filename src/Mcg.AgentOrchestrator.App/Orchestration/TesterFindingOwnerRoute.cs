using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TesterFindingOwnerRoute
{
    internal static VerifyingFindingTrigger? BuildTrigger(
        Goal goal, TaskSpec tester, IReadOnlyList<ReviewFinding> mergedFindings, string? executionDirectory)
    {
        var openBlocking = ReviewFindings.GetOpenBlockingFindings(mergedFindings, goal.EffectiveAcceptanceCriteriaCorrections);
        var sourceFindings = Select(openBlocking).ToArray();
        var sourceFindingIds = sourceFindings.Select(finding => finding.StableId).ToHashSet(StringComparer.Ordinal);
        var developerOwnedFindings = ReviewFindingRouting.Project(openBlocking)
            .Where(IsLegacyDeveloperFinding)
            .Select(projection => projection.Finding)
            .Concat(sourceFindings)
            .DistinctBy(finding => finding.StableId, StringComparer.Ordinal)
            .ToArray();
        if (developerOwnedFindings.Length == 0) return null;

        var developer = TesterFindingDeveloperTargetPolicy.Select(goal, tester, executionDirectory);
        var summary = string.Join("; ", developerOwnedFindings.Select(finding =>
            $"stable_id={finding.StableId} category={finding.Category}" +
            (sourceFindingIds.Contains(finding.StableId) ? $" location={finding.Location}" : string.Empty) +
            $" description={finding.Description}"));
        return new VerifyingFindingTrigger(tester, summary, [], developer,
            RequiresCommittedTarget: true, DeveloperOwnedFindings: developerOwnedFindings);
    }

    internal static IEnumerable<ReviewFinding> Select(IReadOnlyList<ReviewFinding> openBlocking) =>
        openBlocking.Where(finding => IsSourceFile(finding.Location?.File) && !IsTypedEvidenceRequest(finding));

    internal static bool IsTypedEvidenceRequest(ReviewFinding finding) =>
        finding.Category == FindingCategory.TestEvidence && finding.EvidenceRequest is not null;

    internal static bool NeedsOwnerRoute(IReadOnlyList<ReviewFinding> findings) =>
        ReviewFindingRouting.Project(Select(findings).ToArray())
            .Any(projection => !IsLegacyDeveloperFinding(projection));

    private static bool IsLegacyDeveloperFinding(ReviewFindingOwnerProjection projection) =>
        projection.TargetRole == AgentRole.Developer && projection.Finding.Category is
            FindingCategory.Correctness or FindingCategory.TestCoverage or FindingCategory.SpecCompliance or FindingCategory.CodeQuality;

    private static bool IsSourceFile(string? file)
    {
        return NormalizeLocationPath(file) is { } path &&
            RepositoryChangeClassifier.Classify([path]).Files.Any(changedFile =>
                changedFile.Categories.Contains(RepositoryChangeCategory.Source) &&
                !changedFile.Categories.Contains(RepositoryChangeCategory.Test) &&
                !changedFile.IsGeneratedArtifact);
    }

    internal static string? NormalizeLocationPath(string? file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;

        var path = Regex.Replace(file.Trim().Replace('\\', '/'), @"(?::[0-9]+|#[Ll][0-9]+)\z", "");
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path.StartsWith('/') || (path.Length > 1 && path[1] == ':') || path.Split('/').Contains(".."))
            return null;
        return path;
    }

    internal static FailedGoalFindingObservation Observe(
        Goal goal, ConductorAutonomyPolicy policy, TaskSpec tester, TaskSpec developer,
        IReadOnlyList<ReviewFinding> findings, string outputArtifact, PreReviewRepeatedFailureSummary repeated,
        Func<ReviewRetryCapReceipt, string> formatCapMessage, Func<string, string> addRetryInstructions)
    {
        var receipt = ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound, policy.ReviewAutoRetryLifetimeMultiplier);
        var route = FailedGoalRecoveryPolicy.SelectVerifyingFindingRoute(new FailedGoalVerifyingFindingRouteFacts(
            tester.Id, tester.RequiredRole, ConductorDriver.BuildFailedGoalAttemptIdentity(tester), developer.Id,
            RequiresCommittedTarget: true, ReviewerTargetRole: AgentRole.Developer, ReviewerEscalatesToOperator: false,
            receipt.Round, policy.ReviewAutoRetryStopRound, policy.ReviewAutoRetryWarningRound,
            MissingFindingResult: false, ObservedCause: RetryCause.NewSourceFinding, PriorTasks: [],
            RepeatedFailure: repeated, LifetimeRound: receipt.LifetimeRound ?? 0, LifetimeBackstop: receipt.LifetimeBackstop ?? 0));

        return route.Kind switch
        {
            FailedGoalVerifyingFindingRouteKind.RetryCapReached or FailedGoalVerifyingFindingRouteKind.LifetimeBackstopReached =>
                FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingRetryCapReached,
                    formatCapMessage(receipt) + $" routed_stable_ids={string.Join(",", findings.Select(finding => finding.StableId))}."),
            FailedGoalVerifyingFindingRouteKind.RepeatedFailingTestSet =>
                FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingRepeatedFailingTestSet,
                    new PreReviewRepeatedFailureHold(repeated.RepeatedTests, repeated.ConsecutiveRounds).Reason),
            FailedGoalVerifyingFindingRouteKind.Routed =>
                FailedGoalFindingObservation.Routed(FailedGoalFindingObservationKind.FindingRouteObserved,
                    developer.Id, ConductorDriver.BuildFailedGoalAttemptIdentity(developer),
                    addRetryInstructions(BuildRetryNote(receipt.Round, tester, findings, outputArtifact,
                        "retry upstream Developer task.")),
                    route.EmitWarning
                        ? $"auto-review-retry escalation-warning round {receipt.Round}/{policy.ReviewAutoRetryStopRound - 1}: " +
                          $"continuing automatic retry for task {developer.Id.Value[..8]}; operator review will be required at round {policy.ReviewAutoRetryStopRound}."
                        : null,
                    route.RoundKind, route.RetryCause),
            _ => throw new InvalidOperationException($"Unexpected Tester source finding route: {route.Kind}.")
        };
    }

    internal static string BuildRetryNote(
        int round, TaskSpec tester, IReadOnlyList<ReviewFinding> findings, string outputArtifact, string targetInstruction)
    {
        var lines = new List<string>
        {
            $"auto-review-retry round {round} convergence brief: Tester task {tester.Id.Value[..8]} WORKER_RESULT blocker; {targetInstruction}",
            AutoReviewRetryConvergenceBriefBuilder.AcceptedShapePreamble,
            "## RESIDUAL_OPEN_ACTION_ITEMS",
            $"open_count: {findings.Count}"
        };
        foreach (var finding in findings)
        {
            lines.Add($"- stable_id: {finding.StableId}");
            lines.Add($"  category: {FindingCategoryJsonConverter.ToWireValue(finding.Category)}");
            lines.Add($"  location: {finding.Location}");
            lines.Add($"  description: {finding.Description}");
        }

        lines.Add(AutoReviewRetryConvergenceBriefBuilder.GenericRerunMandate);
        lines.Add($"Full tester output: {outputArtifact}");
        return string.Join(Environment.NewLine, lines);
    }
}
