using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TesterTestFileFindingRoute
{
    internal static bool TryObserve(
        ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy, VerifyingFindingTrigger? trigger,
        Func<TaskSpec, string> formatOutputArtifact,
        Func<Goal, TaskSpec, TaskSpec, ReviewRetryCapReceipt, string, string, string> formatCapMessage,
        Func<string, string?, string> insertBudgetResetMarker, out FailedGoalFindingObservation observation)
    {
        observation = FailedGoalFindingObservation.None;
        // Keep an existing verdict or failed-test recovery ahead of the location-based route.
        if (trigger is not null &&
            (trigger.DeveloperOwnedFindings is null ||
             (WorkerResultBlockers.TryGetTestsStatus(trigger.TriggeringTask.LastVerification, out var testsStatus) &&
              testsStatus == WorkerResultBlockers.TestsStatus.Fail)))
        {
            return false;
        }

        foreach (var tester in goal.Tasks)
        {
            if ((trigger is not null && trigger.TriggeringTask.Id != tester.Id) ||
                tester is not { Status: WorkTaskStatus.Failed, RequiredRole: AgentRole.Tester } ||
                tester.LastVerification is not { MergedReviewFindings: { Count: > 0 } mergedFindings } verification ||
                !WorkerResultBlockers.AssessSubscriptionVerification(tester, verification).AllowsCompletion ||
                !VerifyingFindingCurrency.IsCurrent(goal, tester, verification))
            {
                continue;
            }

            var findings = Select(goal, mergedFindings);
            if (findings.Count == 0) continue;

            var outputArtifact = formatOutputArtifact(tester);
            var decision = Observe(goal, policy, tester, findings, outputArtifact,
                receipt => formatCapMessage(goal, tester, tester, receipt,
                    string.Join("; ", findings.Select(finding => $"stable_id={finding.StableId} description={finding.Description}")),
                    outputArtifact),
                note => insertBudgetResetMarker(note, ReviewRetryBudgetLedger.Evaluate(goal).ResetMarker));
            observation = FindingRoundBatchCoordinator.AttachDeferredClosure(driver, goal, tester, decision);
            return true;
        }

        return false;
    }

    internal static IReadOnlyList<ReviewFinding> Select(Goal goal, IReadOnlyList<ReviewFinding> mergedFindings)
    {
        var openBlocking = ReviewFindings.GetOpenBlockingFindings(mergedFindings, goal.EffectiveAcceptanceCriteriaCorrections);
        if (TesterFindingOwnerRoute.Select(openBlocking).Any()) return [];

        return openBlocking.Where(finding => IsTestFile(finding.Location?.File)).ToArray();
    }

    private static bool IsTestFile(string? file) =>
        TesterFindingOwnerRoute.NormalizeLocationPath(file) is { } path &&
        RepositoryChangeClassifier.Classify([path]).Files.Any(changedFile =>
            changedFile.Categories.Contains(RepositoryChangeCategory.Test) && !changedFile.IsGeneratedArtifact);

    private static FailedGoalFindingObservation Observe(
        Goal goal, ConductorAutonomyPolicy policy, TaskSpec tester, IReadOnlyList<ReviewFinding> findings,
        string outputArtifact, Func<ReviewRetryCapReceipt, string> formatCapMessage, Func<string, string> addRetryInstructions)
    {
        var receipt = ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound, policy.ReviewAutoRetryLifetimeMultiplier);
        var attemptIdentity = ConductorDriver.BuildFailedGoalAttemptIdentity(tester);
        var route = FailedGoalRecoveryPolicy.SelectVerifyingFindingRoute(new FailedGoalVerifyingFindingRouteFacts(
            tester.Id, tester.RequiredRole, attemptIdentity, tester.Id,
            RequiresCommittedTarget: false, ReviewerTargetRole: AgentRole.Tester, ReviewerEscalatesToOperator: false,
            receipt.Round, policy.ReviewAutoRetryStopRound, policy.ReviewAutoRetryWarningRound,
            MissingFindingResult: false, ObservedCause: RetryCause.NewTestFinding, PriorTasks: [],
            LifetimeRound: receipt.LifetimeRound ?? 0, LifetimeBackstop: receipt.LifetimeBackstop ?? 0));

        return route.Kind switch
        {
            FailedGoalVerifyingFindingRouteKind.RetryCapReached or FailedGoalVerifyingFindingRouteKind.LifetimeBackstopReached =>
                FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingRetryCapReached,
                    formatCapMessage(receipt) + $" routed_stable_ids={string.Join(",", findings.Select(finding => finding.StableId))}."),
            FailedGoalVerifyingFindingRouteKind.Routed =>
                FailedGoalFindingObservation.Routed(FailedGoalFindingObservationKind.FindingRouteObserved,
                    tester.Id, attemptIdentity,
                    addRetryInstructions(TesterFindingOwnerRoute.BuildRetryNote(receipt.Round, tester, findings, outputArtifact,
                        "retry the same Tester task.")),
                    route.EmitWarning
                        ? $"auto-review-retry escalation-warning round {receipt.Round}/{policy.ReviewAutoRetryStopRound - 1}: " +
                          $"continuing automatic retry for task {tester.Id.Value[..8]}; operator review will be required at round {policy.ReviewAutoRetryStopRound}."
                        : null,
                    route.RoundKind, route.RetryCause),
            _ => throw new InvalidOperationException($"Unexpected Tester test-file finding route: {route.Kind}.")
        };
    }
}
