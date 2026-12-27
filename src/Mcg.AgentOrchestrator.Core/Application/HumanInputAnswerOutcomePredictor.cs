namespace Mcg.AgentOrchestrator.Core;

public enum HumanInputAnswerEffect
{
    NoTaskEffect,
    CompletesTask,
    ReturnsTaskForAnotherRound,
    TaskStatus,
    RoutesOwningDeveloper
}

public sealed record HumanInputAnswerOutcome(HumanInputAnswerEffect Effect, WorkTaskStatus? ResultingStatus)
{
    public TaskId? RoutedTaskId { get; init; }
}

internal static class HumanInputAnswerOutcomePredictor
{
    internal static HumanInputAnswerOutcome Predict(Goal goal, TaskSpec? task, HumanInputRequest request,
        IEnumerable<HumanInputRequest> requests, DateTimeOffset answeredAt,
        Func<Goal, TaskSpec, HumanInputRequest, string, bool> shouldRequeueTester,
        Func<TaskSpec, RetryAdmissionReceipt?> getRefusedDispatch, bool reopen, TaskSpec? routedDeveloper,
        Action<Goal> ensureGoalCanResumeWork)
    {
        if (routedDeveloper is not null)
            return new(HumanInputAnswerEffect.RoutesOwningDeveloper, HumanInputAnswerRouting.GetRetryResetStatus(routedDeveloper))
            {
                RoutedTaskId = routedDeveloper.Id
            };
        TaskSpec? developer;
        try
        {
            developer = OperatorAnswerTranscriptionRoute.ValidateTarget(goal, request, requests, ensureGoalCanResumeWork);
        }
        catch (InvalidOperationException) when (!reopen)
        {
            // A refused implicit retry has no task effect. Submission still enforces the guard.
            return new(HumanInputAnswerEffect.NoTaskEffect, null);
        }
        if (developer is not null)
        {
            var status = developer.Status is WorkTaskStatus.Assigned or WorkTaskStatus.Pending
                ? developer.Status : HumanInputAnswerRouting.GetRetryResetStatus(developer);
            return new(HumanInputAnswerEffect.RoutesOwningDeveloper, status) { RoutedTaskId = developer.Id };
        }
        if (task is null || !HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))
            return new(HumanInputAnswerEffect.NoTaskEffect, null);

        // Routing needs an ordinary answer on the selected request, including for
        // amendments. Only the detached copies receive answers.
        const string plainAnswer = "Answer";
        var projectedRequests = requests
            .Where(item => item.GoalId == goal.Id && item.TaskId == task.Id)
            .Select(item => item.IsCompleted ? item : HumanInputRequest.FromSnapshot(item.ToSnapshot()))
            .ToArray();
        var answered = projectedRequests.Single(item => item.Id == request.Id);
        var briefVersion = goal.AuthoritativeBrief.Version;
        answered.Complete(plainAnswer, answeredAt, briefVersion: briefVersion);
        HumanInputSubmission.CompleteSiblings(projectedRequests, answered, plainAnswer, answeredAt,
            briefVersion, supersedeSiblings: true, isAutoDefaulted: false);

        if (HumanInputAnswerRouting.HasOpenBlockingRequest(goal, task, projectedRequests))
            return new(HumanInputAnswerEffect.TaskStatus, task.Status);
        if (HumanInputAnswerRouting.RetainsRejectedPlannerFailure(task, request) ||
            HumanInputAnswerRouting.FailsHistoricalPlannerAnswer(goal, task, request))
            return new(HumanInputAnswerEffect.TaskStatus, WorkTaskStatus.Failed);
        if (reopen || shouldRequeueTester(goal, task, request, plainAnswer))
            return new(HumanInputAnswerEffect.ReturnsTaskForAnotherRound, HumanInputAnswerRouting.GetRetryResetStatus(task));

        if (PlannerBriefAmendmentRouting.Evaluate(goal, task, projectedRequests) is { } amendment)
            return amendment.Replan
                ? new(HumanInputAnswerEffect.ReturnsTaskForAnotherRound, HumanInputAnswerRouting.GetRetryResetStatus(task))
                : new(HumanInputAnswerEffect.TaskStatus, task.Status);
        if (PlannerRoundRecovery.GetAnswerRequeueNote(goal, task, out var premiseInvalidPlanner) is not null)
            return new(HumanInputAnswerEffect.ReturnsTaskForAnotherRound, WorkTaskStatus.Assigned);

        if (!premiseInvalidPlanner &&
            PassingVerificationCompletion.IsEligible(goal, task, projectedRequests, request.IsCurrentForBrief(briefVersion), out var verification) &&
            CanProjectPlannerCompletion(goal, task, verification))
            return new(HumanInputAnswerEffect.CompletesTask, WorkTaskStatus.Completed);

        return new(HumanInputAnswerEffect.ReturnsTaskForAnotherRound,
            HumanInputAnswerRouting.GetRestoreStatus(task, getRefusedDispatch(task)));
    }

    private static bool CanProjectPlannerCompletion(Goal goal, TaskSpec task, TaskVerificationRecord verification)
    {
        if (PassingVerificationCompletion.GetPlannerEvidenceBatch(task, verification) is not { } batch) return true;
        if (PlannerEvidenceCompletion.ValidateProvenance(task, verification, out var briefVersion) is not null)
            return false;
        return goal.LifecycleStatus is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded ||
            PlannerEvidenceRecorder.PlanOwnership(goal, task, batch, briefVersion, verification.CompletedAt, out _) is null;
    }
}

internal static class HumanInputAnswerRouting
{
    private static readonly string PlannerContractRejectionMarker =
        DispatchFailureDiagnosticMarker.Format(DispatchFailureDiagnosticMarker.PlannerOutputContractRejected);

    internal static bool IsPlannerContractRejected(TaskSpec task, TaskVerificationRecord verification) =>
        task.RequiredRole == AgentRole.Planner && verification.StandardError
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(PlannerContractRejectionMarker, StringComparer.Ordinal);

    internal static bool RecordPlannerDispatchWait(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        TaskVerificationRecord verification, HumanInputDirectiveParseResult batch, PendingPlannerArtifact? artifact,
        object requestLock)
    {
        lock (requestLock)
        {
            var diagnostic = PlannerEvidenceCompletion.ValidateProvenance(task, verification, out var briefVersion);
            var blocked = false;
            PlannerWorkerOwnedOperatorEvidenceRefusal? ownerMismatch = null;
            if (diagnostic is null)
            {
                diagnostic = kernel.RecordPlannerEvidenceBatch(goal, task, batch, briefVersion, out blocked);
                if (diagnostic is not null && !batch.IsMalformed &&
                    PlannerRoundRecovery.TryRequeueObsoleteBriefCompletion(kernel, goal, task, briefVersion))
                    return true;

                if (diagnostic is not null)
                    ownerMismatch = PlannerEvidenceRecorder.ResolveWorkerOwnedOperatorRefusal(goal, batch, briefVersion, diagnostic);
            }
            if (diagnostic is not null)
            {
                PlannerEvidenceCompletion.Reject(kernel, goal, task, verification, diagnostic);
                if (ownerMismatch is not null)
                    PlannerEvidenceCompletionOwnerMismatchRetry.Route(kernel, goal, task.Id, ownerMismatch);
                return true;
            }

            if (blocked && artifact is not null)
                artifact.Bind(goal, task, verification, kernel.GetPendingBlockingHumanInput(goal.Id).Where(request =>
                    batch.Directives.Any(directive => request.Kind == directive.Kind && request.QuestionFingerprint == directive.QuestionFingerprint)));
            return blocked;
        }
    }

    internal static void ValidateReopen(
        Goal goal, HumanInputRequest request, TaskSpec? task, Action<Goal> ensureGoalCanResumeWork)
    {
        if (task is null || !HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind) ||
            request.Kind == HumanWaitKind.PlannerBriefAmendment)
            throw new InvalidOperationException($"Human input request '{request.Id}' does not support reopening a task.");

        ensureGoalCanResumeWork(goal);
        if (task.Status == WorkTaskStatus.Running || task.LastProcess is { IsRunning: true })
            throw new InvalidOperationException($"Task '{task.Id}' is already running; refresh or cancel it before reopening.");
        TaskRetryValidation.EnsureNoRunningDownstreamTasks(goal, task);
    }

    internal static TaskSpec ValidateDeveloperRoute(Goal goal, HumanInputRequest request, TaskSpec? reviewer,
        bool reopen, bool supersedeSiblings, IEnumerable<HumanInputRequest> requests, Action<Goal> ensureGoalCanResumeWork)
    {
        if (reopen)
            throw new InvalidOperationException("Cannot combine --reopen and --route-developer.");
        if (reviewer is null || !HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind) ||
            request.Kind == HumanWaitKind.PlannerBriefAmendment)
            throw new InvalidOperationException($"Human input request '{request.Id}' does not support routing to a Developer.");
        if (reviewer.RequiredRole != AgentRole.Reviewer)
            throw new InvalidOperationException($"Human input request '{request.Id}' must be from a Reviewer to route to a Developer.");

        var developer = goal.Tasks.TakeWhile(task => task.Id != reviewer.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer)
            ?? throw new InvalidOperationException($"Reviewer task '{reviewer.Id}' has no earlier Developer task to retry.");
        ensureGoalCanResumeWork(goal);
        if (developer.Status == WorkTaskStatus.Running || developer.LastProcess is { IsRunning: true })
            throw new InvalidOperationException($"Task '{developer.Id}' is already running; refresh or cancel it before retrying.");
        if (PlannerEvidenceRecorder.HasCurrentBlockingHumanInput(goal, developer, requests))
            throw new InvalidOperationException($"Task '{developer.Id}' is waiting for human input; answer it before retrying.");
        if (HasOpenBlockingRequest(goal, reviewer, requests.Where(candidate =>
            candidate.Id != request.Id &&
            !(supersedeSiblings && candidate.Kind == request.Kind && candidate.HasSameIdentity(request)))))
            throw new InvalidOperationException($"Reviewer task '{reviewer.Id}' has another blocking human input request.");
        TaskRetryValidation.EnsureNoRunningDownstreamTasks(goal, developer);
        return developer;
    }

    internal static bool HasOpenBlockingRequest(Goal goal, TaskSpec task, IEnumerable<HumanInputRequest> requests) =>
        requests.Any(candidate =>
            candidate.GoalId == goal.Id &&
            candidate.TaskId == task.Id &&
            !candidate.IsCompleted &&
            candidate.IsCurrentForBrief(goal.AuthoritativeBrief.Version) &&
            HumanWaitPolicyDefaults.BlocksActiveWork(candidate.Kind));

    internal static bool RetainsRejectedPlannerFailure(TaskSpec task, HumanInputRequest request) =>
        request.PlannerIdentity is not null && task.RequiredRole == AgentRole.Planner &&
        task.Status == WorkTaskStatus.Failed && task.LastVerification is { Succeeded: false };

    internal static bool FailsHistoricalPlannerAnswer(Goal goal, TaskSpec task, HumanInputRequest request) =>
        request.PlannerIdentity is { } identity &&
        identity.BriefVersion != goal.AuthoritativeBrief.Version &&
        task.RequiredRole == AgentRole.Planner &&
        task.Status is WorkTaskStatus.WaitingForHuman or WorkTaskStatus.Failed &&
        (task.LastDispatch is null || task.LastDispatch.BriefVersion != goal.AuthoritativeBrief.Version) &&
        task.LastProcess is not { IsRunning: true };

    internal static WorkTaskStatus GetRetryResetStatus(TaskSpec task) =>
        task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned;

    internal static WorkTaskStatus GetRestoreStatus(TaskSpec task, RetryAdmissionReceipt? refusedDispatch) =>
        task.LastProcess is { IsRunning: true } ||
        (task.LastDispatch is not null && task.LastProcess is null && refusedDispatch is null)
            ? WorkTaskStatus.Running
            : WorkTaskStatus.Assigned;
}

internal static class PassingVerificationCompletion
{
    internal static bool IsEligible(
        Goal goal, TaskSpec task, IEnumerable<HumanInputRequest> requests, bool allowPlannerArtifactPromotion,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TaskVerificationRecord? verification)
    {
        verification = task.LastVerification;
        if (task.RequiredRole == AgentRole.Planner && verification?.PlannerEvidenceBatch?.Directives
                .Any(directive => directive.Kind == HumanWaitKind.PlannerBriefAmendment) == true) return false;
        if (PlannerEvidenceRecorder.IsObsoletePlannerEvidenceRound(goal, task)) return false;
        if (task.Status == WorkTaskStatus.Completed ||
            verification is not { Succeeded: true }) return false;
        if (verification.EvidenceSource == VerificationEvidenceSource.Dispatch && task.LastDispatch is { } dispatch &&
            HasStaleDispatchTimestamps(verification, dispatch.DispatchedAt)) return false;

        var terminalContract = WorkerResultBlockers.AssessSubscriptionVerification(task, verification);
        if (!terminalContract.AllowsCompletion ||
            (terminalContract.Status == VerificationTerminalContractStatus.Valid &&
             DispatchFailureClassifier.Classify(task, verification).Kind != DispatchOutcomeKind.VerifiedSuccess &&
             !VerificationFindingEvidencePolicy.HasOnlyAuthoritativelyDeferredOffWorkerFindings(goal, task, verification)) ||
            (task.RequiredRole == AgentRole.Developer &&
             WorkerResultBlockers.GetAssignedScopeComplete(verification) is false)) return false;

        if (HumanInputAnswerRouting.HasOpenBlockingRequest(goal, task, requests)) return false;
        if (task.RequiredRole != AgentRole.Planner) return true;

        if (verification.PendingPlannerArtifact is { } pending)
        {
            var promoted = allowPlannerArtifactPromotion ? pending.Promote(goal, task, verification, requests) : null;
            if (promoted is null) return false;
            verification = verification with { PendingPlannerArtifact = promoted };
        }
        else if (verification.DispatchStartedAt is not null &&
            verification.PlannerEvidenceBatch?.Directives.Any(PendingPlannerArtifact.IsBlockingDirective) == true)
        {
            return false;
        }

        return true;
    }

    internal static bool HasMismatchedDispatchAttempt(TaskVerificationRecord verification, DateTimeOffset currentDispatchAt) =>
        verification.DispatchAttemptAt is { } attemptAt && attemptAt != currentDispatchAt;

    private static bool HasStaleDispatchTimestamps(TaskVerificationRecord verification, DateTimeOffset currentDispatchAt) =>
        HasMismatchedDispatchAttempt(verification, currentDispatchAt) ||
        (verification.DispatchStartedAt is { } startedAt && startedAt < currentDispatchAt);

    internal static string? GetStaleDispatchEntryNote(
        TaskSpec task, TaskVerificationRecord verification, TaskDispatchRecord dispatch)
    {
        // An old process may finish after a retry with the identical command and directory.
        // Reject it before assigning current candidate context, recording findings or verdicts.
        if (IsStaleVerificationRoleDispatch(task, verification, dispatch))
            return "Ignored stale verification-role dispatch completion; current attempt is unchanged.";

        if (task.RequiredRole != AgentRole.Planner && HasMismatchedDispatchAttempt(verification, dispatch.DispatchedAt))
            return "Ignored dispatch completion for a different attempt; current attempt is unchanged.";

        return null;
    }

    internal static bool RejectStaleDispatchCompletion(
        TaskVerificationRecord verification, TaskDispatchRecord dispatch, Action<string> recordNote)
    {
        if (!HasStaleDispatchTimestamps(verification, dispatch.DispatchedAt)) return false;

        recordNote("Ignored dispatch success with stale attempt timestamps; task status is unchanged.");
        return true;
    }

    internal static bool IsStaleVerificationRoleDispatch(
        TaskSpec task, TaskVerificationRecord verification, TaskDispatchRecord dispatch) =>
        task.RequiredRole is AgentRole.Reviewer or AgentRole.Tester &&
        (dispatch.FindingContractVersion is not null || SubscriptionLimitEvidence.IsSubscriptionProviderCliDispatch(dispatch)) &&
        (HasStaleDispatchTimestamps(verification, dispatch.DispatchedAt) ||
         (task.LastProcess is { } currentProcess && verification.StandardOutputPath is not null &&
          (verification.DispatchStartedAt != currentProcess.StartedAt ||
           !string.Equals(verification.StandardOutputPath, currentProcess.StandardOutputPath, StringComparison.OrdinalIgnoreCase))));

    internal static HumanInputDirectiveParseResult? GetPlannerEvidenceBatch(
        TaskSpec task, TaskVerificationRecord verification) =>
        task.RequiredRole == AgentRole.Planner && verification.PlannerEvidenceBatch is { } batch &&
        batch.Directives.Any(item => item.PlannerEvidence is not null) ? batch : null;
}

internal static class TaskRetryValidation
{
    internal static void EnsureNoRunningDownstreamTasks(Goal goal, TaskSpec retriedTask)
    {
        var runningDownstream = goal.Tasks.FirstOrDefault(task =>
            IsDownstreamRole(retriedTask.RequiredRole, task.RequiredRole) &&
            task.LastProcess is { IsRunning: true });
        if (runningDownstream is not null)
        {
            throw new InvalidOperationException(
                $"Cannot retry {retriedTask.RequiredRole} task '{retriedTask.Id}' while downstream {runningDownstream.RequiredRole} task '{runningDownstream.Id}' has a running process.");
        }
    }

    internal static bool IsDownstreamRole(AgentRole upstream, AgentRole candidate) =>
        SdlcRoleOrder(candidate) > SdlcRoleOrder(upstream);

    private static int SdlcRoleOrder(AgentRole role) => role switch
    {
        AgentRole.Researcher => 0,
        AgentRole.Planner => 1,
        AgentRole.Ideation => 2,
        AgentRole.Developer => 3,
        AgentRole.Tester => 4,
        AgentRole.Reviewer => 5,
        _ => int.MaxValue
    };

    internal static void ValidateInterruptedWorkCheckpoint(
        GoalId goalId,
        TaskSpec task,
        RetryCause retryCause,
        string? interruptedDispatchId,
        InterruptedWorkCheckpoint? checkpoint)
    {
        if (checkpoint is null)
        {
            return;
        }

        var violation = retryCause != RetryCause.ProviderInterruption ? "checkpoint-retry-cause-mismatch" :
            !string.Equals(checkpoint.GoalId, goalId.Value, StringComparison.Ordinal) ? "checkpoint-goal-mismatch" :
            !string.Equals(checkpoint.TaskId, task.Id.Value, StringComparison.Ordinal) ? "checkpoint-task-mismatch" :
            checkpoint.Role != task.RequiredRole ? "checkpoint-role-mismatch" :
            string.IsNullOrWhiteSpace(interruptedDispatchId) ||
                !string.Equals(checkpoint.DispatchId, interruptedDispatchId, StringComparison.Ordinal) ? "checkpoint-dispatch-mismatch" :
            task.LastDispatch is null ? "checkpoint-dispatch-missing" :
            !string.Equals(checkpoint.ParentCommit, task.LastDispatch.BaseCommit, StringComparison.Ordinal) ? "checkpoint-parent-mismatch" :
            !PathsEqual(checkpoint.WorktreePath, task.LastDispatch.WorkingDirectory) ? "checkpoint-worktree-mismatch" :
            string.IsNullOrWhiteSpace(checkpoint.CheckpointSha) ? "checkpoint-sha-missing" :
            checkpoint.Cause != ProviderFailureKind.Connectivity ? "checkpoint-cause-mismatch" :
            null;
        if (violation is not null)
        {
            throw new InvalidOperationException(
                $"Interrupted-work checkpoint cannot be applied: {violation}; task={task.Id.Value}; dispatch={interruptedDispatchId ?? "none"}.");
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
