using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Core;

public static class UnchangedCandidateRule
{
    public static UnchangedCandidateHoldReason? Evaluate(
        Goal goal, TaskSpec candidateTask, CandidateIdentity? current)
    {
        if (current is null) return null;
        var prior = FindPriorVerdict(goal, candidateTask);
        if (prior.verification is null ||
            !CandidateIdentity.AreSameCandidate(prior.verification.CandidateIdentity, current) ||
            HasNewInput(goal, candidateTask, prior.verification))
            return null;
        var verdict = UnchangedCandidateVerdict.Derive(goal, prior.task, prior.verification);
        if (verdict == UnchangedCandidateVerdict.Rejected) return null;
        return new UnchangedCandidateHoldReason(
            candidateTask.RequiredRole, prior.task.Id, prior.verification.CompletedAt, verdict, current);
    }

    public static UnchangedCandidateReinstatement? EvaluateReinstatement(
        Goal goal, TaskSpec candidateTask, CandidateIdentity? current)
    {
        if (candidateTask.RequiredRole is not (AgentRole.Tester or AgentRole.Reviewer) ||
            !candidateTask.LatestRetryInherited ||
            candidateTask.Status is not (WorkTaskStatus.Pending or WorkTaskStatus.Assigned) ||
            candidateTask.LastVerification is not null || candidateTask.LastDispatch is not null ||
            candidateTask.LatestRetryAt is not { } resetAt)
            return null;

        // Reuse the hold predicate, including its latest role verdict and all new-input signals.
        var hold = Evaluate(goal, candidateTask, current);
        if (hold is null || hold.PriorVerdict != "passed" || hold.PriorVerdictTaskId != candidateTask.Id)
            return null;
        var prior = FindPriorVerdict(goal, candidateTask).verification!;
        if (prior.CompletedAt > resetAt || string.IsNullOrWhiteSpace(prior.AcceptanceCriteriaVersionHash) ||
            !string.Equals(prior.AcceptanceCriteriaVersionHash,
                EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal), StringComparison.Ordinal))
            return null;

        return new UnchangedCandidateReinstatement(candidateTask.RequiredRole, candidateTask.Id,
            hold.PriorVerdictTaskId, hold.PriorVerdictAt, hold.CandidateIdentity, prior);
    }

    private static (TaskSpec task, TaskVerificationRecord verification) FindPriorVerdict(
        Goal goal, TaskSpec candidateTask) => goal.Tasks
        .Where(task => task.RequiredRole == candidateTask.RequiredRole)
        .SelectMany(task => task.VerificationHistory.Select(verification => (task, verification)))
        .Where(pair => pair.verification.WorkerResultPresent &&
            WorkerResultBlockers.AssessStoredSubscriptionVerification(pair.task, pair.verification).AllowsCompletion &&
            pair.verification.ProviderFailureKind == ProviderFailureKind.Unknown &&
            pair.verification.OrchestratorFailureReason is null)
        .OrderByDescending(pair => pair.verification.CompletedAt)
        .FirstOrDefault();

    public static string RecoveryMarker(TaskSpec task, TaskVerificationRecord verdict) =>
        $"conductor_recovery_retry task={task.Id.Value} round={task.VerificationHistory.Count} " +
        $"verification={verdict.CompletedAt.UtcTicks} dispatch={verdict.DispatchStartedAt?.UtcTicks} " +
        $"identity={verdict.CandidateIdentity?.Canonical} cause={RetryCause.ContractClarification}";

    public static UnchangedCandidateFacts? RecoveryFacts(Goal goal, TaskSpec task, CandidateIdentity current)
    {
        if (task.RequiredRole != AgentRole.Developer || task.LatestRetryInherited ||
            task.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Pending) ||
            task.LastDispatch is not null || task.LastVerification is not null ||
            task.LatestRetryAt is not { } retryAt)
            return null;

        var (owner, verdict) = FindPriorVerdict(goal, task);
        if (owner != task || verdict is not { AssignedScopeComplete: false } ||
            !CandidateIdentity.AreSameCandidate(verdict.CandidateIdentity, current) ||
            UnchangedCandidateVerdict.Derive(goal, task, verdict) != "revision-requested")
            return null;

        var verificationAttempt = $"verification:{verdict.CompletedAt.UtcTicks}:{verdict.ChildProcessId?.ToString() ?? "none"}";
        var events = goal.Timeline.Where(evt => evt.TaskId == task.Id).Reverse();
        var retry = events.FirstOrDefault(evt => evt.Kind == ProgressKind.TaskRetried);
        if (retry is null || retry.OccurredAt != retryAt || retryAt < verdict.CompletedAt ||
            !(retry.Message.EndsWith("\nconductor_recovery_retry attempt=" + verificationAttempt, StringComparison.Ordinal) ||
              verdict.DispatchStartedAt is { } start && verdict.ChildProcessId is { } pid &&
              retry.Message.EndsWith($"\nconductor_recovery_retry attempt=process:{pid}:{start.UtcTicks}", StringComparison.Ordinal)) ||
            !events.TakeWhile(evt => evt != retry).Any(evt => evt.Kind == ProgressKind.TaskNote &&
                evt.Message == RecoveryMarker(task, verdict)))
            return null;

        var hold = new UnchangedCandidateHoldReason(task.RequiredRole, task.Id, verdict.CompletedAt,
            "revision-requested", current);
        return UnchangedCandidateFacts.From(goal.Id, hold) with
        {
            RecoveryRetry = task.PendingRetryCause == RetryCause.ContractClarification
                ? nameof(RetryCause.ContractClarification) : "cause-mismatch"
        };
    }

    private static bool HasNewInput(Goal goal, TaskSpec task, TaskVerificationRecord verdict)
    {
        if (task.RequiredRole == AgentRole.Reviewer && task.PendingRetryCause == RetryCause.NewTestFinding &&
            task.FindingEvidenceReviewContinuation is { } continuation)
            return verdict.CandidateIdentity is { } identity && continuation.AppliesTo(goal, task, verdict, identity);
        if (task.RequiredRole == AgentRole.Developer && verdict.AssignedScopeComplete is false &&
            verdict.CandidateIdentity is { } candidate &&
            RecoveryFacts(goal, task, candidate)?.RecoveryRetry == nameof(RetryCause.ContractClarification))
            return true;
        var verdictAt = verdict.CompletedAt;
        if (task.AcceptedRetryFeedback?.AcceptedAt > verdictAt ||
            goal.Timeline.Any(evt => evt.Kind == ProgressKind.HumanInputReceived && evt.OccurredAt > verdictAt))
            return true;
        if (task.LatestRoleInputRetryAt > verdictAt)
            return true;
        if (task.RequiredRole == AgentRole.Reviewer &&
            !(verdict.MergedReviewFindings ?? []).Any(finding => finding.State == ReviewFindingState.Open && finding.EvidenceRequest is not null) &&
            task.PreReviewEvidenceHistory.Any(receipt => receipt.RecordedAt > verdictAt))
            return true;
        foreach (var peer in goal.Tasks.Where(peer => peer.RequiredRole != task.RequiredRole))
        {
            foreach (var later in peer.VerificationHistory.Where(verification => verification.CompletedAt > verdictAt))
            {
                if (task.RequiredRole != AgentRole.Reviewer && later.FindingEvidenceReceipts is { Count: > 0 }) return true;
                if (task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer &&
                    peer.RequiredRole == AgentRole.Developer &&
                    later.CompletionVerdictRule == TaskOutcomeRules.DeferredNoChangeRound.Token &&
                    !string.IsNullOrWhiteSpace(verdict.ReviewedCommit) &&
                    RoundBase(peer, later) is { } baseCommit && !string.IsNullOrWhiteSpace(baseCommit) &&
                    !string.Equals(baseCommit.Trim(), verdict.ReviewedCommit.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
                if (task.RequiredRole == AgentRole.Developer &&
                    peer.RequiredRole is AgentRole.Tester or AgentRole.Reviewer &&
                    (!later.Succeeded || later.MergedReviewFindings is { Count: > 0 })) return true;
                if (task.RequiredRole == AgentRole.Tester &&
                    peer.RequiredRole == AgentRole.Reviewer &&
                    later.MergedReviewFindings?.Any(finding => finding.EvidenceRequest is not null) == true)
                    return true;
            }
        }
        return false;
    }

    private static string? RoundBase(TaskSpec task, TaskVerificationRecord verification)
    {
        if (task.LastVerification is { } latest && latest.HasSameRoundIdentity(verification))
            return task.LastDispatch?.BaseCommit;
        // An explicit round identity must resolve to that round, never a neighboring dispatch.
        if (verification.DispatchStartedAt is { } startedAt)
            return task.DispatchHistory.LastOrDefault(dispatch => dispatch.DispatchedAt == startedAt)?.BaseCommit;
        return task.DispatchHistory.Where(dispatch => dispatch.DispatchedAt <= verification.CompletedAt)
            .OrderBy(dispatch => dispatch.DispatchedAt).LastOrDefault()?.BaseCommit;
    }
}
