using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TesterTestFileFindingRoute
{
    internal static bool TryObserve(
        ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy, VerifyingFindingTrigger? trigger,
        IReadOnlyList<string> landingFileScopes,
        Func<TaskSpec, string> formatOutputArtifact,
        Func<Goal, TaskSpec, TaskSpec, ReviewRetryCapReceipt, string, string, string> formatCapMessage,
        Func<string, string?, string> insertBudgetResetMarker, out FailedGoalFindingObservation observation)
    {
        observation = FailedGoalFindingObservation.None;
        if (trigger is { TriggeringTask.RequiredRole: AgentRole.Reviewer } || landingFileScopes.Count == 0) return false;

        foreach (var tester in goal.Tasks)
        {
            if ((trigger is not null && trigger.TriggeringTask.Id != tester.Id) ||
                tester is not { Status: WorkTaskStatus.Failed, RequiredRole: AgentRole.Tester } ||
                tester.LastVerification is not
                    { ReviewFindingContractViolation: null, MergedReviewFindings: { Count: > 0 } mergedFindings } verification ||
                !WorkerResultBlockers.AssessSubscriptionVerification(tester, verification).AllowsCompletion ||
                !VerifyingFindingCurrency.IsCurrent(goal, tester, verification))
            {
                continue;
            }

            var testFindings = Select(goal, mergedFindings);
            if (testFindings.Count == 0 || TesterDeveloperOwnedFindingDecision.HasDeveloperOwnedFinding(goal, mergedFindings))
                continue;
            var findings = SelectDirectOutsideDiffFindings(driver, goal, tester, verification, testFindings, landingFileScopes);
            if (findings.Length == 0) continue;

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

    private static ReviewFinding[] SelectDirectOutsideDiffFindings(
        ConductorDriver driver, Goal goal, TaskSpec tester, TaskVerificationRecord verification,
        IReadOnlyList<ReviewFinding> testFindings, IReadOnlyList<string> landingFileScopes)
    {
        if (!WorkerResultBlockers.TryFindReviewFindingRound(verification, out var round, out _, AgentRole.Tester) ||
            !ConductorGitRevisionReader.TryNormalize(driver.GetPreReviewEvidenceContext(goal).CandidateSha, out var sha))
            return [];

        var changedPaths = landingFileScopes.Select(TesterFindingOwnerRoute.NormalizeLocationPath)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changedPaths.Count == 0) return [];

        var submitted = ReviewFindings.GetOpenBlockingFindings(round.Findings, goal.EffectiveAcceptanceCriteriaCorrections)
            .Select(finding => (finding.StableId, finding.Location)).ToHashSet();
        var failingMethods = new HashSet<string>(StringComparer.Ordinal);
        if (WorkerResultBlockers.TryFindFailingTests(verification, out var failedTests))
            failingMethods.UnionWith(ReadQualifiedMethods(failedTests));
        if (PreTesterEvidenceIndexLines.Latest(goal, tester.Id, sha) is { Outcome: "red" or "actionable-red" } preTester)
            failingMethods.UnionWith(preTester.FailingTests.Select(AcceptanceTrxTestIdentityResolver.NormalizeSelector));

        return testFindings.Where(finding =>
            submitted.Contains((finding.StableId, finding.Location)) &&
            !changedPaths.Contains(TesterFindingOwnerRoute.NormalizeLocationPath(finding.Location?.File)!) &&
            !UsesExistingFailureRoute(goal, tester, finding, failingMethods)).ToArray();
    }

    private static bool UsesExistingFailureRoute(
        Goal goal, TaskSpec tester, ReviewFinding finding, IReadOnlySet<string> failingMethods)
    {
        if (finding.EvidenceOutcome?.DecisionReason == OutsideDiffFindingRerun.DecisionReason) return true;
        if (finding.EvidenceRequest is not null ||
            ReviewFindingRouting.Project([finding]).Single().TargetRole != AgentRole.Developer) return false;

        // An identified failing method keeps its existing fallback, even when the exact case lacks usable rerun proof.
        return finding.EvidenceOutcome?.ResultReason == FindingEvidenceOutcomeReason.CandidateRed ||
            ReadQualifiedMethods(finding.Description + "\n" + finding.Location.Region).Any(failingMethods.Contains) ||
            tester.VerificationHistory.SelectMany(record => record.MergedReviewFindings ?? [])
                .Any(prior => prior.StableId == finding.StableId && prior.State == ReviewFindingState.Resolved &&
                    prior.EvidenceOutcome?.DecisionReason == OutsideDiffFindingRerun.DecisionReason) ||
            goal.Timeline.Any(evt => evt.TaskId == tester.Id && evt.Kind == ProgressKind.FindingEvidenceRunRecorded &&
                IsOutsideDiffResolutionMarker(evt.Message, finding.StableId));
    }

    // Historical rounds can lose the typed outcome when replayed from worker output.
    private static bool IsOutsideDiffResolutionMarker(string marker, string stableId) =>
        marker.Split("; ", StringSplitOptions.None) is
            [OutsideDiffFindingRerun.DecisionReason, "phase=resolved", var keyField, var candidateField,
                var stableIdField, var receiptField] &&
        keyField.StartsWith("key=", StringComparison.Ordinal) &&
        candidateField.StartsWith("candidate=", StringComparison.Ordinal) &&
        stableIdField == $"stable_id={Uri.EscapeDataString(stableId)}" &&
        receiptField.StartsWith("receipt_id=", StringComparison.Ordinal);

    private static IEnumerable<string> ReadQualifiedMethods(string text) =>
        Regex.Matches(text, @"\b[A-Za-z_]\w*(?:[.+][A-Za-z_]\w*)+(?:\([^\r\n)]*\)|\[[^\r\n\]]*\])?")
            .Select(match => AcceptanceTrxTestIdentityResolver.NormalizeSelector(match.Value))
            .Where(method => !new[] { ".cs", ".csproj", ".trx", ".dll" }
                .Any(extension => method.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));

    internal static IReadOnlyList<ReviewFinding> Select(Goal goal, IReadOnlyList<ReviewFinding> mergedFindings)
    {
        var openBlocking = ReviewFindings.GetOpenBlockingFindings(mergedFindings, goal.EffectiveAcceptanceCriteriaCorrections);
        if (TesterFindingOwnerRoute.Select(openBlocking).Any()) return [];

        return openBlocking
            .Where(finding => IsTestFile(finding.Location?.File) && !TesterFindingOwnerRoute.IsTypedEvidenceRequest(finding))
            .ToArray();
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
