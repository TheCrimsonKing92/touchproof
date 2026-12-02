using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class UnchangedCandidateFindingRoute
{
    private sealed record Selection(TaskVerificationRecord Verification, IReadOnlyList<ReviewFinding> Findings)
    {
        internal IEnumerable<string> FindingIds => Findings.Select(finding => finding.StableId);
    }

    internal static (bool Routed, ConductorAdvanceResult Result) EvaluateAndRoute(
        Goal goal, string goalPrefix, ConductorAutonomyPolicy policy, GoalLifecycleState fromState,
        TaskId heldTaskId, UnchangedCandidateHoldReason hold,
        Func<Goal, Goal> refresh,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> retry,
        Func<Goal, string, ConductorAutonomyPolicy, GoalLifecycleState, ConductorAdvanceResult> dispatchAndStart,
        AgentOrchestratorKernel? kernel,
        Action<GoalId, TaskId, string> recordTaskNote,
        Action<Goal, GoalLifecycleState, string> recordEscalation)
    {
        var retryMarker = $"unchanged_candidate_finding_route verdictTask={hold.PriorVerdictTaskId.Value} " +
            $"verdictAt={hold.PriorVerdictAt.UtcDateTime:O} identity={hold.CandidateIdentity.Canonical}";
        var selection = Select(goal, hold);
        if (selection is not null)
        {
            goal = refresh(goal);
            // Retry history survives dispatch, completion and downstream invalidation.
            if (FindIssuedRetry(goal, retryMarker) is not null)
                selection = null;
        }
        var facts = UnchangedCandidateFacts.From(goal.Id, hold);
        if (selection is not null)
            facts = facts.WithRoutedFindingIds(selection.FindingIds);
        var decision = UnchangedCandidatePolicy.Evaluate(facts);
        if (decision.Action != UnchangedCandidateAction.Route)
        {
            var outcome = new ConductorAdvanceOutcome.Held(fromState, decision.Reason, hold.CandidateIdentity.Canonical)
            {
                TypedReason = hold,
                Decision = decision.ToRecord()
            };
            return (false, new ConductorAdvanceResult(goal.Id.Value, goalPrefix, policy.Name, outcome));
        }

        var failure = TryIssue(goal, heldTaskId, hold, selection!, policy, retryMarker, retry, out var developerId);
        if (failure is null)
        {
            goal = refresh(goal);
            if (FindIssuedRetry(goal, retryMarker) is { } admission && admission.TaskId == developerId)
            {
                kernel?.RecordGoalPolicyDecision(goal.Id, decision.Reason,
                    new ConductorTickOutcomePayload("Executed", fromState.ToString(), null, decision.ToRecord()));
                return (true, dispatchAndStart(goal, goalPrefix, policy, fromState));
            }
            failure = "developer-retry-not-admitted";
        }

        var reason = $"UNCHANGED_CANDIDATE_FINDING_ROUTE_FAILED heldTask={heldTaskId.Value} " +
            $"verdictTask={hold.PriorVerdictTaskId.Value} developerTask={developerId?.Value ?? "unavailable"} " +
            $"reason={failure}";
        var marker = $"UNCHANGED_CANDIDATE_FINDING_ROUTE_ESCALATED {decision.Reason}";
        if (!goal.Timeline.Any(evt => evt.TaskId == heldTaskId && evt.Kind == ProgressKind.TaskNote && evt.Message == marker))
        {
            recordEscalation(goal, fromState, reason);
            if (goal.Tasks.Any(task => task.Id == heldTaskId))
                recordTaskNote(goal.Id, heldTaskId, marker);
        }
        var escalation = new ConductorAdvanceOutcome.Escalated(fromState, reason) { Decision = decision.ToRecord() };
        return (true, new ConductorAdvanceResult(goal.Id.Value, goalPrefix, policy.Name, escalation));
    }

    private static ProgressEvent? FindIssuedRetry(Goal goal, string retryMarker) =>
        goal.Timeline.LastOrDefault(evt =>
            (evt.Kind is ProgressKind.TaskRetried or ProgressKind.TaskRetryFeedbackUpdated) &&
            evt.Message.EndsWith("\n" + retryMarker, StringComparison.Ordinal) &&
            goal.Tasks.Any(task => task.Id == evt.TaskId && task.RequiredRole == AgentRole.Developer));

    private static Selection? Select(Goal goal, UnchangedCandidateHoldReason hold)
    {
        if (hold.Role != AgentRole.Reviewer || hold.PriorVerdict != "needs-work")
            return null;

        var reviewer = goal.Tasks.FirstOrDefault(task => task.Id == hold.PriorVerdictTaskId);
        if (reviewer is null)
            return null;

        var verification = reviewer.VerificationHistory.FirstOrDefault(record =>
            record.CompletedAt == hold.PriorVerdictAt &&
            CandidateIdentity.AreSameCandidate(record.CandidateIdentity, hold.CandidateIdentity) &&
            record.WorkerResultPresent &&
            WorkerResultBlockers.AssessStoredSubscriptionVerification(reviewer, record).AllowsCompletion &&
            record.ProviderFailureKind == ProviderFailureKind.Unknown &&
            record.OrchestratorFailureReason is null);
        if (verification is null)
            return null;

        var findings = verification.MergedReviewFindings;
        if (findings is not { Count: > 0 })
        {
            if (!WorkerResultBlockers.TryFindReviewFindingRound(verification, out var round, out _))
                return null;
            findings = round.Findings;
        }

        var corrections = goal.EffectiveAcceptanceCriteriaCorrections;
        var blockers = ReviewFindings.GetOpenBlockingFindings(findings, corrections);
        var route = ReviewerFindingEvidenceSuppressionRouting.Resolve(verification, corrections, blockers);
        if (route.ChosenOwner != AgentRole.Developer || route.DeferToReviewRetryRoute ||
            route.WritableBlockerIds.Length == 0)
            return null;

        return new Selection(verification, blockers
            .Where(finding => route.WritableBlockerIds.Contains(finding.StableId, StringComparer.Ordinal))
            .OrderBy(finding => finding.StableId, StringComparer.Ordinal)
            .ToArray());
    }

    private static string? TryIssue(
        Goal goal, TaskId heldTaskId, UnchangedCandidateHoldReason hold, Selection recorded,
        ConductorAutonomyPolicy policy, string retryMarker,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, TaskSpec> retry,
        out TaskId? developerId)
    {
        developerId = default;
        var heldTask = goal.Tasks.FirstOrDefault(task => task.Id == heldTaskId);
        if (heldTask is null || UnchangedCandidateRule.Evaluate(goal, heldTask, hold.CandidateIdentity) != hold ||
            Select(goal, hold) is not { } current ||
            !recorded.FindingIds.SequenceEqual(current.FindingIds, StringComparer.Ordinal))
            return "eligibility-changed";

        var cap = ReviewRetryCapReceipt.Create(goal, policy.ReviewAutoRetryStopRound,
            policy.ReviewAutoRetryLifetimeMultiplier);
        if (cap.IsAtCap)
            return "review-retry-cap";

        var developer = goal.Tasks.TakeWhile(task => task.Id != heldTaskId)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer);
        if (developer is null || developer.Status == WorkTaskStatus.Running ||
            goal.Tasks.Any(task => task.LastProcess is { IsRunning: true }))
            return "developer-unavailable";

        developerId = developer.Id;
        var guidance = AutoReviewRetryConvergenceBriefBuilder.BuildConvergenceBrief(
            cap.Round, hold.Role, hold.PriorVerdictTaskId, "unchanged-candidate Reviewer findings",
            AgentRole.Developer, current.Verification.StandardOutputPath ?? "Reviewer verification history",
            current.Findings.Select(finding => $"stable_id: {finding.StableId}; {finding.Description}"),
            current.Findings.Select(finding => finding.Location.File)) + Environment.NewLine + retryMarker;
        try
        {
            retry(goal.Id, developer.Id, guidance, null, RetryCause.NewSourceFinding);
            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return $"developer-retry-refused: {exception.Message}";
        }
    }
}
