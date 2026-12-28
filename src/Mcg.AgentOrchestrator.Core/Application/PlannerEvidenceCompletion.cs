namespace Mcg.AgentOrchestrator.Core;

// Owns dispatch provenance and protocol rejection for completed Planner evidence.
internal static class PlannerEvidenceCompletion
{
    internal static bool IsStaleDispatch(Goal goal, TaskSpec task, TaskVerificationRecord verification,
        out HumanInputDirectiveParseResult? batch)
    {
        batch = null;
        if (task.RequiredRole != AgentRole.Planner || task.LastDispatch is not { } dispatch)
            return false;

        if (IsSupersededDispatch(goal, task, verification, dispatch))
            return true;

        var hasUnattributedAttempt = verification.DispatchAttemptAt is { } attemptAt &&
            attemptAt != dispatch.DispatchedAt;
        if (hasUnattributedAttempt &&
            (!SubscriptionLimitEvidence.IsSubscriptionProviderCliDispatch(dispatch) ||
             !SubscriptionLimitEvidence.IsRecoverableSubscriptionLimitFailure(verification) ||
             verification.HumanInputQuestion is not null))
            return true;

        // An unattributed provider limit can defer the task without accepting Planner directives.
        batch = verification.PlannerEvidenceBatch ?? AgentOutputDirectives.ParseHumanInputRequest(
            verification.AuthoritativeStandardOutput ?? verification.StandardOutput, task.RequiredRole);
        return hasUnattributedAttempt && (batch.IsMalformed || batch.Directives.Count != 0);
    }

    // Only structured evidence may reach the recorder and later ownership projection.
    internal static HumanInputDirective? SeparateScopeQuestion(ref HumanInputDirectiveParseResult? batch)
    {
        if (batch?.Directives is not [{ Kind: HumanWaitKind.SpecClarification, PlannerEvidence: null } question,
                { PlannerEvidence: not null }, ..])
            return null;

        var evidence = batch.Directives.Skip(1).ToArray();
        batch = batch with { Directive = evidence.Length == 1 ? evidence[0] : null, Directives = evidence };
        return question;
    }

    private static bool IsSupersededDispatch(Goal goal, TaskSpec task, TaskVerificationRecord verification,
        TaskDispatchRecord dispatch)
    {
        // A reopened Planner retains its previous dispatch until its next attempt is recorded.
        if (task.Status == WorkTaskStatus.Assigned && task.LastVerification is null &&
            dispatch.BriefVersion < goal.AuthoritativeBrief.Version)
            return true;

        if (verification.DispatchAttemptAt is { } attemptAt)
            return attemptAt != dispatch.DispatchedAt &&
                (attemptAt < dispatch.DispatchedAt ||
                 task.DispatchHistory.Any(previous => previous.DispatchedAt == attemptAt));

        // Dispatch timestamps can be advanced to allocate unique attempt IDs.
        // For legacy results, use the brief revision to identify a superseded round.
        return task.DispatchHistory.Any(previous => previous.BriefVersion < dispatch.BriefVersion) &&
            goal.BriefVersions.Any(brief => brief.Version == dispatch.BriefVersion &&
                verification.CompletedAt < brief.RecordedAt);
    }

    // Historical directive provenance survives retry; only the current accepted
    // round can authorize execution deferral or lifecycle reconciliation.
    internal static bool TryGetCurrentAcceptedBatch(Goal goal, TaskSpec task,
        out HumanInputDirectiveParseResult? batch, out int? briefVersion, out DateTimeOffset recordedAt)
    {
        batch = null;
        briefVersion = null;
        recordedAt = default;
        if (task.RequiredRole != AgentRole.Planner || task.Status != WorkTaskStatus.Completed) return false;
        if (task.LastDispatch is { } dispatch &&
            task.LastVerification is { Succeeded: true, PlannerEvidenceBatch: { } stored } verification &&
            verification.DispatchAttemptAt == dispatch.DispatchedAt &&
            WorkerResultBlockers.AssessSubscriptionVerification(task, verification).AllowsCompletion &&
            (verification.CompletionVerdictVerifiedSuccess ||
             DispatchFailureClassifier.Classify(task, verification).Kind == DispatchOutcomeKind.VerifiedSuccess) &&
            ValidateProvenance(task, verification, out briefVersion) is null)
        {
            batch = stored;
            recordedAt = verification.CompletedAt;
        }
        else if (task.LastDispatch is null && task.LastExecution is { PlannerEvidenceBriefVersion: not null } execution &&
            !OutputTokenLimit.IsHit(execution) && WorkerResultBlockers.HasCompleteWorkerResult(execution.AuthoritativeOutput ?? "") &&
            !WorkerResultBlockers.TryFindBlocker(execution.AuthoritativeOutput ?? "", out _))
        {
            briefVersion = execution.PlannerEvidenceBriefVersion;
            batch = AgentOutputDirectives.ParseHumanInputRequest(execution.AuthoritativeOutput ?? "", AgentRole.Planner);
            SeparateScopeQuestion(ref batch);
            recordedAt = execution.CompletedAt;
        }
        return batch is not null && briefVersion == goal.AuthoritativeBrief.Version;
    }

    internal static string? ValidateProvenance(TaskSpec task, TaskVerificationRecord verification,
        out int? briefVersion)
    {
        var evidenceDispatch = verification.DispatchAttemptAt is { } at
            ? task.DispatchHistory.LastOrDefault(item => item.DispatchedAt == at) : null;
        briefVersion = evidenceDispatch?.BriefSnapshot is not null ? evidenceDispatch.BriefVersion : null;
        if (verification.DispatchAttemptAt is not null && evidenceDispatch is null)
            return "Planner evidence has unknown dispatch provenance; replan.";
        if (evidenceDispatch is not null && evidenceDispatch.DispatchedAt != task.LastDispatch!.DispatchedAt)
            return "Planner evidence completion belongs to an obsolete dispatch; replan.";
        return null;
    }

    internal static void Reject(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        TaskVerificationRecord verification, string diagnostic)
    {
        // Preserve the observed process exit. A protocol rejection is nevertheless not passing
        // verification and must never authorize completion when an unrelated answer arrives.
        task.RecordVerification(verification with { OrchestratorFailureReason = diagnostic, CompletionVerdictVerifiedSuccess = false, CompletionVerdictRule = TaskOutcomeRules.PlannerOutputContractRejected.Token });
        kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, diagnostic);
    }
}
