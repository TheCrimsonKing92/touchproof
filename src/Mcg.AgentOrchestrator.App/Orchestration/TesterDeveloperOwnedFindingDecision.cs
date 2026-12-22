using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TesterDeveloperOwnedFindingDecision
{
    internal static bool HasDeveloperOwnedFinding(Goal goal, IReadOnlyList<ReviewFinding> mergedFindings)
    {
        var openBlocking = ReviewFindings.GetOpenBlockingFindings(mergedFindings, goal.EffectiveAcceptanceCriteriaCorrections);
        return ReviewFindingRouting.Project(openBlocking).Any(IsDeveloperOwned);
    }

    internal static bool TryObserveSettledEvidence(
        ConductorDriver driver, Goal goal, TaskSpec task, ConductorAutonomyPolicy? policy,
        IReadOnlyList<ReviewFinding> openBlocking, out FailedGoalFindingObservation observation)
    {
        observation = FailedGoalFindingObservation.None;
        if (policy is null || task.RequiredRole != AgentRole.Tester) return false;

        var findings = SelectDeveloperOwned(openBlocking);
        if (findings.Length == 0 || driver.BuildTesterDeveloperOwnedFindingTrigger(goal, task) is not { } trigger)
            return false;

        if (TryObserveRepeat(driver, goal, trigger, out observation)) return true;
        if (trigger.TargetTask is null)
        {
            var diagnosis = TesterFindingTargetDiagnosis.Diagnose(goal, task, driver.ExecutionDirectory);
            observation = FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingRouteUnavailable,
                "Tester blocker could not be routed to an upstream Developer task; operator action required. " +
                $"{diagnosis.Describe()} Findings: {trigger.Finding}");
            return true;
        }

        return driver.TryRouteTesterSourceFindingToDeveloper(goal, policy, trigger with { DeveloperOwnedFindings = findings },
            out observation, hasDeveloperOwnedFinding: true);
    }

    internal static bool TryObserveRepeat(
        ConductorDriver driver, Goal goal, VerifyingFindingTrigger trigger, out FailedGoalFindingObservation observation)
    {
        observation = FailedGoalFindingObservation.None;
        var tester = trigger.TriggeringTask;
        if (tester.LastVerification is not
            { ReviewFindingContractViolation: null, ReviewedCommit: { } commit, MergedReviewFindings: { } merged } current ||
            string.IsNullOrWhiteSpace(commit))
            return false;

        var openBlocking = ReviewFindings.GetOpenBlockingFindings(merged, goal.EffectiveAcceptanceCriteriaCorrections);
        var repeat = FindRepeat(goal, current, commit.Trim(), openBlocking);
        if (repeat is null) return false;

        var evidence = $"Repeated Developer-owned Tester finding stable_id={repeat.StableId} on reviewed_commit={commit.Trim()} " +
            "with no intervening Developer round.";
        var note = $"{evidence} Retry upstream Developer task.{Environment.NewLine}" +
            $"Location: {repeat.Location}{Environment.NewLine}Description: {repeat.Description}";
        // The review budget ledger scans retry text. Quote a marker cited by a finding without emitting it.
        note = note.Replace("auto-review-retry", "auto-review\u2011retry", StringComparison.OrdinalIgnoreCase);
        // The trigger's target comes from TesterFindingDeveloperTargetPolicy.
        var decision = trigger.TargetTask is { } developer
            ? FailedGoalFindingObservation.Routed(FailedGoalFindingObservationKind.FindingRouteObserved,
                developer.Id, ConductorDriver.BuildFailedGoalAttemptIdentity(developer), note, warningMessage: null,
                observedCause: RetryCause.NewSourceFinding)
            : FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingRouteUnavailable,
                $"{evidence} {TesterFindingTargetDiagnosis.Diagnose(goal, tester, driver.ExecutionDirectory).Describe()} " +
                "Operator decision required.");
        observation = FindingRoundBatchCoordinator.AttachDeferredClosure(driver, goal, tester, decision);
        return true;
    }

    private static bool IsDeveloperOwned(ReviewFindingOwnerProjection projection) =>
        projection.TargetRole == AgentRole.Developer &&
        projection.Finding.Category != FindingCategory.Unspecified &&
        projection.Finding.EvidenceRequest is null;

    private static ReviewFinding[] SelectDeveloperOwned(IReadOnlyList<ReviewFinding> openBlocking) =>
        ReviewFindingRouting.Project(openBlocking).Where(IsDeveloperOwned).Select(projection => projection.Finding).ToArray();

    private static ReviewFinding? FindRepeat(
        Goal goal, TaskVerificationRecord current, string reviewedCommit, IReadOnlyList<ReviewFinding> openBlocking)
    {
        var developerOwned = SelectDeveloperOwned(openBlocking);
        if (developerOwned.Length == 0) return null;

        var developers = goal.Tasks.Where(task => task.RequiredRole == AgentRole.Developer).ToArray();
        var developerIds = developers.Select(task => task.Id).ToHashSet();
        var latestDeveloperRound = developers
            .SelectMany(task => task.VerificationHistory)
            .Select(round => round.CompletedAt)
            .Concat(goal.Timeline.Where(entry => entry.Kind == ProgressKind.TaskProcessStarted &&
                entry.TaskId is { } taskId && developerIds.Contains(taskId)).Select(entry => entry.OccurredAt))
            .Where(executedAt => executedAt <= current.CompletedAt)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        var earlierOpenIds = goal.Tasks.Where(task => task.RequiredRole == AgentRole.Tester)
            .SelectMany(task => task.VerificationHistory)
            .Where(round => round.ReviewFindingContractViolation is null &&
                round.CompletedAt > latestDeveloperRound &&
                round.CompletedAt < current.CompletedAt &&
                string.Equals(round.ReviewedCommit?.Trim(), reviewedCommit, StringComparison.OrdinalIgnoreCase))
            .SelectMany(round => ReviewFindings.GetOpenBlockingFindings(
                round.MergedReviewFindings ?? [], goal.EffectiveAcceptanceCriteriaCorrections))
            .Select(finding => finding.StableId)
            .ToHashSet(StringComparer.Ordinal);
        return developerOwned.FirstOrDefault(finding => earlierOpenIds.Contains(finding.StableId));
    }
}
