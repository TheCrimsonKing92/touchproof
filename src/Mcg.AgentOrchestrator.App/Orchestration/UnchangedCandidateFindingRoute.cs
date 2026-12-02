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
        Action<GoalId, TaskId, string> recordTaskNote,
        Action<Goal, GoalLifecycleState, string> recordEscalation)
    {
        var selection = Select(goal, hold);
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

        goal = refresh(goal);
        var failure = TryIssue(goal, heldTaskId, hold, selection!, policy, retry, out var developerId);
        if (failure is null && developerId is not null)
        {
            goal = refresh(goal);
            recordTaskNote(goal.Id, developerId, decision.Reason);
            // Reenter dispatch only with an admitted Developer retry. Its readiness
            // blocks Reviewer dispatch until the Developer completes.
            if (ConductorDriver.ReadyCandidateTasks(goal).Any(task => task.Id == developerId &&
                    task.PendingRetryCause == RetryCause.NewSourceFinding) &&
                !goal.Tasks.Any(task => task.LastProcess is { IsRunning: true }))
            {
                var dispatch = dispatchAndStart(goal, goalPrefix, policy, fromState);
                if (dispatch.Outcome is ConductorAdvanceOutcome.Executed
                    { Decision.Stage: DispatchStartPolicy.StageName } started)
                    return (true, dispatch with { Outcome = started with { Decision = decision.ToRecord() } });
                failure = dispatch.Outcome switch
                {
                    ConductorAdvanceOutcome.Held held => $"developer-dispatch-held: {held.Reason}",
                    ConductorAdvanceOutcome.Escalated escalated => $"developer-dispatch-escalated: {escalated.Reason}",
                    _ => "developer-dispatch-did-not-start"
                };
            }
            else
            {
                failure = "developer-not-ready-after-retry";
            }
        }

        var reason = $"UNCHANGED_CANDIDATE_FINDING_ROUTE_FAILED heldTask={heldTaskId.Value} " +
            $"verdictTask={hold.PriorVerdictTaskId.Value} developerTask={developerId?.Value ?? "unavailable"} " +
            $"reason={failure ?? "developer-unavailable"}";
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
        ConductorAutonomyPolicy policy,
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
            current.Findings.Select(finding => finding.Location.File)) + Environment.NewLine +
            $"unchanged_candidate_finding_route verdictTask={hold.PriorVerdictTaskId.Value} identity={hold.CandidateIdentity.Canonical}";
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
