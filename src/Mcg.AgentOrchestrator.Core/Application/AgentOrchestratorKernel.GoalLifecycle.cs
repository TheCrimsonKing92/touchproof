namespace Mcg.AgentOrchestrator.Core;

public sealed partial class AgentOrchestratorKernel
{
    public const int DuplicateHumanInputDistinctTaskThreshold = 2;

    public Goal CreateGoal(string objective, IReadOnlyList<TaskSpec>? tasks = null)
        => CreateGoal(GoalId.New(), objective, tasks, sliceBatchParentId: null);

    public Goal CreateGoal(
        string objective,
        IReadOnlyList<TaskSpec>? tasks,
        GoalId? sliceBatchParentId)
        => CreateGoal(GoalId.New(), objective, tasks, sliceBatchParentId);

    public Goal CreateGoal(GoalId id, string objective, IReadOnlyList<TaskSpec>? tasks = null)
        => CreateGoal(id, objective, tasks, sliceBatchParentId: null);

    public Goal CreateGoal(
        GoalId id,
        string objective,
        IReadOnlyList<TaskSpec>? tasks,
        GoalId? sliceBatchParentId)
    {
        ValidateSliceBatchParent(id, sliceBatchParentId);
        var goal = new Goal(
            id,
            objective,
            tasks ?? CreateDefaultSoftwareDevelopmentTasks(),
            _clock.UtcNow,
            sliceBatchParentId);
        _goals.Add(goal.Id, goal);
        Append(goal, null, ProgressKind.GoalCreated, "Goal created.");
        return goal;
    }

    private void ValidateSliceBatchParent(GoalId childId, GoalId? sliceBatchParentId)
    {
        if (sliceBatchParentId is null)
        {
            return;
        }

        if (sliceBatchParentId == childId)
        {
            throw new InvalidOperationException("A slice-batch goal cannot be its own parent.");
        }

        if (!_goals.TryGetValue(sliceBatchParentId, out var parent))
        {
            throw new InvalidOperationException($"Slice-batch parent '{sliceBatchParentId.Value}' was not found.");
        }

        if (parent.SliceBatchParentId is not null)
        {
            throw new InvalidOperationException(
                $"Slice-batch parent '{sliceBatchParentId.Value}' is already a child; nested slice batches are not supported.");
        }
    }

    public DelegationPlan ActivateGoal(GoalId goalId, IReadOnlyList<AgentDefinition> availableAgents)
    {
        var goal = GetGoal(goalId);
        EnsureGoalCanResumeWork(goal);
        var assignments = new List<TaskAssignment>();

        foreach (var task in goal.Tasks.Where(task => task.Status == WorkTaskStatus.Pending))
        {
            var agent = SelectAgentForTask(task, goal.Objective, availableAgents, goal.SliceBatchParentId is not null);

            if (agent is null)
            {
                continue;
            }

            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.AssignTo(agent.Id), TaskStatusTransitionRecorder.GoalLifecycleActivateGoal);
            assignments.Add(new TaskAssignment(task.Id, agent.Id, agent.Role));
            Append(goal, task.Id, ProgressKind.TaskDelegated, $"Delegated {task.RequiredRole} task to {agent.Name}.");
        }

        if (assignments.Count > 0)
        {
            GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.Activate)), GoalStatusTransitionRecorder.GoalLifecycleActivateGoal);
        }

        return new DelegationPlan(goal.Id, assignments);
    }

    public GoalBriefRevisionResult ReviseGoalBrief(
        GoalId goalId,
        string newBrief,
        string? reason = null,
        IReadOnlyList<GoalBriefAnswerSupersession>? answerSupersessions = null,
        bool discardFailedRefinement = false)
    {
        lock (_humanInputRequestLock)
        {
            return ReviseGoalBriefCore(goalId, newBrief, reason, answerSupersessions, discardFailedRefinement);
        }
    }

    internal GoalBriefRevisionResult ReviseGoalBriefForCriterionOwnerMapping(
        GoalId goalId, string newBrief, string reason)
    {
        lock (_humanInputRequestLock)
        {
            return ReviseGoalBriefCore(goalId, newBrief, reason, answerSupersessions: null,
                discardFailedRefinement: false, allowUnchanged: true);
        }
    }

    private GoalBriefRevisionResult ReviseGoalBriefCore(
        GoalId goalId, string newBrief, string? reason,
        IReadOnlyList<GoalBriefAnswerSupersession>? answerSupersessions,
        bool discardFailedRefinement, bool allowUnchanged = false)
    {
        var goal = GetGoal(goalId);
        var supersessions = answerSupersessions ?? [];
        GoalBriefAnswerSupersessionValidation.Validate(goal.Id, supersessions, _humanInputRequests);

        var recordedAt = _clock.UtcNow;
        if (discardFailedRefinement)
            goal.EnsureFailedRefinementCanBeDiscarded();
        if (!allowUnchanged)
            RenderedPromptPlaceholderBriefGuard.Validate(newBrief);
        var version = goal.ReviseBrief(newBrief, reason, recordedAt, allowUnchanged);
        int? refinedCriteriaCount = null;
        IReadOnlyList<HumanInputRequestId> closedPlannerEvidenceRequestIds = [];
        var removalSet = DeclaredTestRemovalSet.FromObjective(newBrief);
        var declaredCriteria = CommittedArtifactCriterionOwner.RewriteAll(removalSet.Ordinary);
        if (discardFailedRefinement)
        {
            goal.DiscardRefinedSpecForFailedRefinement();
        }
        else if ((declaredCriteria.Count > 0 || removalSet.Count > 0) &&
            goal.RefinedSpec is { } currentSpec &&
            !currentSpec.AcceptanceCriteria.SequenceEqual(declaredCriteria, StringComparer.Ordinal))
        {
            goal.RecordRefinedSpec(
                CriterionOwnershipDerivation.DeriveSpecForRevision(
                    goal.Id, version.Version, currentSpec, newBrief, declaredCriteria),
                recordedAt);
            refinedCriteriaCount = declaredCriteria.Count;
            closedPlannerEvidenceRequestIds = RevisedBriefPlannerEvidenceSupersession.Complete(
                _humanInputRequests.Values, goal, version, recordedAt, _eventWriter);
        }
        foreach (var supersession in supersessions)
            SupersedeHumanInput(
                goal.Id,
                supersession.RequestId,
                supersession.ReplacementAnswer,
                HumanInputAnswerOrigin.Operator);

        PlannerRoundRecovery.RequeueAfterRevision(goal, _humanInputRequests.Values, _eventWriter, _clock);
        if (discardFailedRefinement || refinedCriteriaCount.HasValue)
            RevisedBriefCompletedPlannerReopening.Reopen(goal, _eventWriter, _clock);

        var result = GoalBriefRevisionResult.Capture(goal, version, refinedCriteriaCount,
            refinedCriteriaCount.HasValue, closedPlannerEvidenceRequestIds);
        var retryResetSuffix = string.Empty;
        if (goal.Tasks.Any(t => t.RequiredRole == AgentRole.Planner && t.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned))
        {
            retryResetSuffix = $"; retryBudgetReset={goal.AutomaticAcceptanceRetryCount}";
            goal.ResetAutomaticAcceptanceRetryCount();
        }
        var reasonSuffix = version.Reason is null ? string.Empty : $" reason={version.Reason}";
        Append(goal, null, ProgressKind.GoalBriefRevised,
            $"Goal brief revised: v{version.Version - 1} superseded by v{version.Version}; " +
            $"notYetStarted={result.NotYetStartedTaskIds.Count}; inFlight={result.InFlightTaskIds.Count}; " +
            $"completed={result.CompletedTaskIds.Count}{retryResetSuffix}.{reasonSuffix}");
        return result;
    }

    public TaskSpec AddTask(
        GoalId goalId,
        AgentRole requiredRole,
        string description,
        IReadOnlyList<AgentDefinition>? availableAgents = null,
        string? verificationPlan = null,
        AgentRole? beforeRole = null)
    {
        var goal = GetGoal(goalId);
        EnsureGoalCanResumeWork(goal);
        var task = new TaskSpec(TaskId.New(), description, requiredRole, verificationPlan);
        if (beforeRole is { } targetRole)
        {
            goal.AddTaskBeforeRole(task, targetRole);
        }
        else
        {
            goal.AddTask(task);
        }

        Append(
            goal,
            task.Id,
            ProgressKind.TaskAdded,
            beforeRole is null
                ? $"Added {requiredRole} task."
                : $"Added {requiredRole} task before {beforeRole}.");

        if (availableAgents is not null)
        {
            var agent = SelectAgentForTask(task, goal.Objective, availableAgents, goal.SliceBatchParentId is not null);

            if (agent is not null)
            {
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.AssignTo(agent.Id), TaskStatusTransitionRecorder.GoalLifecycleAddTask);
                GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.AddTask)), GoalStatusTransitionRecorder.GoalLifecycleAddTask);
                Append(goal, task.Id, ProgressKind.TaskDelegated, $"Delegated {task.RequiredRole} task to {agent.Name}.");
            }
        }

        return task;
    }

    public TaskSpec AddSliceBatchParentFixUpTask(GoalId parentId, string findings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(findings);
        var parent = GetGoal(parentId);
        if (parent.SliceBatchParentId is not null ||
            !_goals.Values.Any(goal => goal.SliceBatchParentId == parentId))
        {
            throw new InvalidOperationException($"Goal '{parentId.Value}' is not a slice-batch parent.");
        }

        if (parent.Tasks.Any(task =>
                task.RequiredRole == AgentRole.Developer &&
                task.Description.StartsWith("Fix-up:", StringComparison.Ordinal) &&
                task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Failed or WorkTaskStatus.Cancelled)))
        {
            throw new InvalidOperationException($"Slice-batch parent '{parentId.Value}' already has an open fix-up task.");
        }

        return AddTask(parentId, AgentRole.Developer, $"Fix-up: {findings.Trim()}");
    }

    // Selects the most cost-effective agent for a task:
    // Simple tasks prefer local (LocalBridge) agents; Complex tasks prefer capable paid agents.
    private static AgentDefinition? SelectAgentForTask(
        TaskSpec task,
        string goalObjective,
        IReadOnlyList<AgentDefinition> availableAgents,
        bool isSliceBatchChild)
    {
        var eligible = availableAgents
            .Where(candidate => candidate.Status == AgentStatus.Available && candidate.Role == task.RequiredRole)
            .ToList();

        if (eligible.Count == 0)
        {
            return null;
        }

        var complexity = TaskComplexityEstimator.Estimate(task.Description, goalObjective, task.RequiredRole);

        AgentDefinition? SelectPreferredAgent(IEnumerable<AgentDefinition> candidates) =>
            candidates.FirstOrDefault(candidate => complexity switch
            {
                TaskComplexity.Simple => candidate.Model.SubscriptionMode == SubscriptionMode.LocalBridge,
                TaskComplexity.Complex => candidate.Model.SubscriptionMode != SubscriptionMode.LocalBridge,
                _ => true
            });

        var baseline = SelectPreferredAgent(eligible) ?? eligible[0];
        if (!isSliceBatchChild || task.RequiredRole != AgentRole.Reviewer)
        {
            return baseline;
        }

        var remaining = eligible.Where(candidate => candidate.Id != baseline.Id).ToArray();
        return SelectPreferredAgent(remaining) ?? remaining.FirstOrDefault() ?? baseline;
    }

    public TaskSpec SetTaskVerificationPlan(GoalId goalId, TaskId taskId, string verificationPlan)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        task.SetVerificationPlan(verificationPlan);
        Append(goal, taskId, ProgressKind.TaskVerificationPlanUpdated, "Verification plan updated.");
        return task;
    }

    public TaskSpec RecordTaskNote(
        GoalId goalId, TaskId taskId, string message, CriteriaCorrectionSource correctionSource = CriteriaCorrectionSource.Operator,
        DateTimeOffset? operatorIntentCreatedAt = null, ProviderUnavailableHoldReceipt? providerUnavailableHold = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var noteMessage = message.Trim();
        if (string.IsNullOrWhiteSpace(noteMessage))
        {
            throw new ArgumentException("Task note message cannot be empty.", nameof(message));
        }
        RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, ProgressKind.TaskNote, noteMessage, correctionSource);
        Append(goal, taskId, ProgressKind.TaskNote, noteMessage,
            operatorIntentCreatedAt: operatorIntentCreatedAt, providerUnavailableHold: providerUnavailableHold);
        return task;
    }

    public TaskSpec RecordOperatorTaskNote(
        GoalId goalId,
        TaskId taskId,
        string message,
        IReadOnlyList<string>? gatedDeliverableIds = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var noteMessage = message.Trim();
        if (string.IsNullOrWhiteSpace(noteMessage))
        {
            throw new ArgumentException("Task note message cannot be empty.", nameof(message));
        }

        var recordedAt = _clock.UtcNow;
        var sourceRecordId = $"task-note:{taskId.Value}:{recordedAt.UtcTicks}";
        var gates = (gatedDeliverableIds ?? [])
            .Select(deliverableId => deliverableId.Trim())
            .Where(deliverableId => deliverableId.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(deliverableId => new OperatorGateRecord(deliverableId, sourceRecordId, recordedAt))
            .ToArray();
        RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, ProgressKind.OperatorTaskNote, noteMessage);
        Append(goal, taskId, ProgressKind.OperatorTaskNote, noteMessage, gates, recordedAt);
        return task;
    }

    public TaskSpec RecordReviewerEvidenceRequestReceived(GoalId goalId, TaskId taskId, string message)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var trimmed = message.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Reviewer evidence request message cannot be empty.", nameof(message));
        }

        Append(goal, taskId, ProgressKind.ReviewerEvidenceRequestReceived, trimmed);
        return task;
    }

    public TaskSpec RecordReviewerEvidenceRunRecorded(GoalId goalId, TaskId taskId, string message)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var trimmed = message.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Reviewer evidence run message cannot be empty.", nameof(message));
        }

        Append(goal, taskId, ProgressKind.ReviewerEvidenceRunRecorded, trimmed);
        return task;
    }

    public TaskSpec RecordFindingEvidenceRequest(GoalId goalId, TaskId taskId, string message) =>
        RecordFindingEvidence(goalId, taskId, message, null, ProgressKind.FindingEvidenceRequestRecorded, "request");

    public TaskSpec RecordFindingEvidenceRequest(GoalId goalId, TaskId taskId, PreTesterEvidenceEntry entry, string message) =>
        RecordFindingEvidence(goalId, taskId, message, entry, ProgressKind.FindingEvidenceRequestRecorded, "request");

    public TaskSpec RecordFindingEvidenceRequest(GoalId goalId, TaskId taskId, FindingEvidenceRequestReceipt receipt, string message) =>
        RecordFindingEvidence(goalId, taskId, message, null, ProgressKind.FindingEvidenceRequestRecorded, "request", receipt);

    public TaskSpec RecordFindingEvidenceRun(GoalId goalId, TaskId taskId, string message) =>
        RecordFindingEvidence(goalId, taskId, message, null, ProgressKind.FindingEvidenceRunRecorded, "run");

    public TaskSpec RecordFindingEvidenceRun(GoalId goalId, TaskId taskId, PreTesterEvidenceEntry entry, string message) =>
        RecordFindingEvidence(goalId, taskId, message, entry, ProgressKind.FindingEvidenceRunRecorded, "run");

    private TaskSpec RecordFindingEvidence(GoalId goalId, TaskId taskId, string message,
        PreTesterEvidenceEntry? entry, ProgressKind kind, string description, FindingEvidenceRequestReceipt? receipt = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var trimmed = message.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException($"Finding evidence {description} message cannot be empty.", nameof(message));
        }

        Append(goal, taskId, kind, trimmed, preTesterEvidence: entry, findingEvidenceRequest: receipt);
        return task;
    }

    public TaskSpec RecordFindingEvidenceSuppressed(
        GoalId goalId,
        TaskId taskId,
        string candidateSha,
        IReadOnlyList<string> blockerIds,
        string evidenceRequestId,
        AgentRole chosenOwner,
        string reason,
        string suppressionIdentity)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var message = FindingEvidenceSuppression.Message(goalId, taskId, candidateSha, blockerIds,
            evidenceRequestId, chosenOwner, reason, suppressionIdentity);
        if (goal.Timeline.Any(evt =>
                evt.Kind == ProgressKind.FindingEvidenceSuppressed &&
                evt.Message.Contains(
                    $"suppression_identity={suppressionIdentity.Trim()}",
                    StringComparison.Ordinal)))
        {
            return task;
        }

        Append(
            goal,
            taskId,
            ProgressKind.FindingEvidenceSuppressed,
            message);
        return task;
    }

    public TaskSpec RecordFindingEvidenceRequestDispositions(
        GoalId goalId, TaskId taskId,
        IReadOnlyList<FindingEvidenceRequestDisposition> dispositions)
    {
        var task = GetGoal(goalId).FindTask(taskId);
        task.RecordFindingEvidenceRequestDispositions(dispositions);
        return task;
    }

    public TaskSpec RecordFindingEvidenceOutcome(
        GoalId goalId,
        TaskId taskId,
        string stableId,
        FindingEvidenceOutcome outcome,
        FindingEvidenceReceipt? receipt = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        task.RecordFindingEvidenceOutcome(stableId, outcome, receipt);
        return task;
    }

    public TaskSpec RecordPreReviewEvidence(
        GoalId goalId,
        TaskId reviewerTaskId,
        PreReviewEvidenceReceipt receipt)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(reviewerTaskId);
        if (task.RequiredRole != AgentRole.Reviewer)
        {
            throw new InvalidOperationException("Pre-review evidence can only be attached to a Reviewer task.");
        }

        if (!string.Equals(receipt.GoalId, goalId.Value, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Pre-review evidence goal identity does not match the target goal.");
        }

        if (task.RecordPreReviewEvidence(receipt))
        {
            Append(
                goal,
                reviewerTaskId,
                ProgressKind.PreReviewEvidenceRecorded,
                $"Pre-review evidence {receipt.Disposition} for round {receipt.ReviewerRound}, candidate {receipt.CandidateSha}; " +
                $"selected={receipt.SelectedFocusedTests.Count}, passed={receipt.PassedCheckCount}, failed={receipt.FailedCheckCount}, " +
                $"pointer={receipt.EvidencePointer ?? "none"}.");
        }

        return task;
    }

    public TaskSpec RecordPreReviewMappingEscalationSuppressed(
        GoalId goalId,
        TaskId reviewerTaskId,
        string candidateSha,
        int suppressedCount)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(reviewerTaskId);
        Append(goal, reviewerTaskId, ProgressKind.PreReviewMappingEscalationSuppressed,
            $"Pre-review mapping escalation suppressed: goal={goalId.Value}; candidate_sha={candidateSha}; " +
            $"disposition={PreReviewEvidenceDisposition.MappingNeedsInput}; suppressed_count={suppressedCount}.",
            preReviewMappingSuppression: new(goalId.Value, reviewerTaskId.Value, candidateSha,
                PreReviewEvidenceDisposition.MappingNeedsInput, suppressedCount));
        return task;
    }

    public TaskSpec RetryTask(
        GoalId goalId,
        TaskId taskId,
        string message,
        RetryCause retryCause,
        bool invalidateDownstream = true,
        RetryRoundKind? retryRoundKind = null) =>
        RetryTaskCore(goalId, taskId, message, retryCause, invalidateDownstream, retryRoundKind, authoritativeRetryFeedback: false);

    public TaskSpec RetryTaskWithAuthoritativeFeedback(
        GoalId goalId,
        TaskId taskId,
        string message,
        RetryCause retryCause,
        bool invalidateDownstream = true,
        RetryRoundKind? retryRoundKind = null,
        CriteriaCorrectionSource correctionSource = CriteriaCorrectionSource.Operator) =>
        RetryTaskCore(goalId, taskId, message, retryCause, invalidateDownstream, retryRoundKind,
            authoritativeRetryFeedback: true, correctionSource: correctionSource);

    public TaskSpec RetryTaskAfterWorkerBuildCheckRecovery(GoalId goalId, TaskId taskId, string message)
    {
        var task = GetGoal(goalId).FindTask(taskId);
        var capacity = WorkerBuildInfrastructureEvidence.LastDispatchEndedOnQueueCapacity(task) && !(task.CompletionBuildEvidence is { Phase: CompletionBuildEvidencePhase.CompilerFailure } build && build.DispatchAt == task.LastDispatch?.DispatchedAt);
        if (task.RequiredRole != AgentRole.Developer || !capacity && task.WorkerBuildCheckRecoveryCount >= 2)
            throw new InvalidOperationException("Worker build check recovery is unavailable for this task.");
        var retried = RetryTaskCore(goalId, taskId, message, RetryCause.NewSourceFinding, invalidateDownstream: true, RetryRoundKind.Mechanical, authoritativeRetryFeedback: true, retryFeedbackSource: CriteriaCorrectionSource.Escalation);
        if (!capacity) retried.IncrementWorkerBuildCheckRecoveryCount();
        return retried;
    }

    public TaskSpec RetryTaskAutomatically(
        GoalId goalId,
        TaskId taskId,
        string message,
        RetryCause retryCause,
        bool invalidateDownstream = true,
        RetryRoundKind? retryRoundKind = null,
        bool authoritativeRetryFeedback = false, RetryCorrectionObligation? obligation = null,
        TaskRetryCauseReceipt? retryCauseReceipt = null) =>
        RetryTaskCore(goalId, taskId, message, retryCause, invalidateDownstream, retryRoundKind,
            authoritativeRetryFeedback: authoritativeRetryFeedback, preserveEquivalentPendingRetry: true,
            correctionSource: CriteriaCorrectionSource.Escalation, obligation: obligation, retryCauseReceipt: retryCauseReceipt);

    private TaskSpec RetryTaskCore(
        GoalId goalId,
        TaskId taskId,
        string message,
        RetryCause retryCause,
        bool invalidateDownstream,
        RetryRoundKind? retryRoundKind,
        bool authoritativeRetryFeedback,
        bool preserveEquivalentPendingRetry = false,
        CriteriaCorrectionSource correctionSource = CriteriaCorrectionSource.Operator, CriteriaCorrectionSource? retryFeedbackSource = null,
        RetryCorrectionObligation? obligation = null, TaskRetryCauseReceipt? retryCauseReceipt = null)
    {
        var goal = GetGoal(goalId);
        EnsureGoalCanResumeWork(goal);
        var task = goal.FindTask(taskId);
        var retryMessage = message.Trim();
        if (string.IsNullOrWhiteSpace(retryMessage))
        {
            throw new ArgumentException("Retry message cannot be empty.", nameof(message));
        }

        if (task.Status == WorkTaskStatus.Running || task.LastProcess is { IsRunning: true })
        {
            throw new InvalidOperationException($"Task '{taskId}' is already running; refresh or cancel it before retrying.");
        }

        if (PlannerEvidenceRecorder.HasCurrentBlockingHumanInput(goal, task, _humanInputRequests.Values))
        {
            throw new InvalidOperationException($"Task '{taskId}' is waiting for human input; answer it before retrying.");
        }

        if (invalidateDownstream)
        {
            TaskRetryValidation.EnsureNoRunningDownstreamTasks(goal, task);
        }

        ApplyTaskRetry(goal, task, retryMessage, retryCause, invalidateDownstream, retryRoundKind,
            authoritativeRetryFeedback, preserveEquivalentPendingRetry, correctionSource, retryFeedbackSource,
            obligation, retryCauseReceipt);
        return task;
    }

    private void ApplyTaskRetry(
        Goal goal,
        TaskSpec task,
        string retryMessage,
        RetryCause retryCause,
        bool invalidateDownstream,
        RetryRoundKind? retryRoundKind,
        bool authoritativeRetryFeedback,
        bool preserveEquivalentPendingRetry = false,
        CriteriaCorrectionSource correctionSource = CriteriaCorrectionSource.Operator,
        CriteriaCorrectionSource? retryFeedbackSource = null,
        RetryCorrectionObligation? obligation = null,
        TaskRetryCauseReceipt? retryCauseReceipt = null)
    {
        var taskId = task.Id;
        var retryAt = _clock.UtcNow;
        var priorCandidate = task.LastDispatch?.ResultCommit;
        var reusePendingRetry = preserveEquivalentPendingRetry && !authoritativeRetryFeedback && retryCause != RetryCause.Unknown &&
            task.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned && task.LatestRetryAt is not null &&
            task.LastDispatch is null && task.LastProcess is null && task.LastVerification is null &&
            task.LastExecution is null && task.PendingRetryCause == retryCause && task.PendingRetryRoundKind == retryRoundKind;
        if (reusePendingRetry)
        {
            // Accrue feedback without replacing an untouched retry's identity. Downstream
            // results may have arrived since admission, so invalidation below still runs.
            if (!goal.Timeline.Any(evt => evt.TaskId == taskId && evt.OccurredAt >= task.LatestRetryAt!.Value &&
                evt.Kind is ProgressKind.TaskRetried or ProgressKind.TaskRetryFeedbackUpdated && evt.Message == retryMessage))
            {
                RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, ProgressKind.TaskRetryFeedbackUpdated, retryMessage, correctionSource);
                Append(goal, taskId, ProgressKind.TaskRetryFeedbackUpdated, retryMessage);
            }
        }
        else
        {
            var previousRetryAt = task.LatestRetryAt;
            var preserveFinding = !authoritativeRetryFeedback && PendingRoutedFindingRetention.ShouldPreserve(task, retryCause);
            ResetTaskForRetry(goal.Id, task, retryAt, preserveFinding ? task.PendingRetryCause : retryCause,
                preserveFinding ? task.PendingRetryRoundKind : retryRoundKind);
            if (authoritativeRetryFeedback)
            {
                task.RecordCriterionRetryFeedback([retryMessage], previousRetryAt);
                task.RecordAcceptedRetryFeedback(retryMessage, retryAt, retryFeedbackSource ?? correctionSource, obligation);
            }
            else if (!preserveFinding)
                ReplaceEarlierRoundCriterionRetryFeedback(task, previousRetryAt, retryAt, retryMessage);
            RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, ProgressKind.TaskRetried, retryMessage, correctionSource);
            Append(goal, taskId, ProgressKind.TaskRetried, retryMessage, taskRetryCause: retryCauseReceipt);
            if (TerminalContractRepairStreak.OperatorRetryResetNote(task, correctionSource) is { } resetNote)
                Append(goal, taskId, ProgressKind.TaskNote, resetNote);
        }
        if (invalidateDownstream)
        {
            InvalidateDownstreamTasks(goal, task, retryAt, priorCandidate, retryCause);
        }
        ReopenAcceptanceFailedGoalWithRetry(goal, task, $"Retry cleared failed acceptance gate because task {task.Id.Value[..8]} is dispatchable.");
        ReopenTerminalGoalWithNonTerminalTasks(goal, $"Retry reopened goal because task {task.Id.Value[..8]} is dispatchable.");
        RefreshGoalStatus(goal);
    }

    public bool NormalizeGoalLifecycleState(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        if (IsReopenProtectedGoalStatus(goal.Status) ||
            IsTerminalGoalStatus(goal.LifecycleStatus) && PlannerOwnership.HasRecordedExecutionRequests(goal))
            return false;
        var plannerStateReconciled = false;
        lock (_humanInputRequestLock)
        {
            foreach (var planner in goal.Tasks.Where(task => task.RequiredRole == AgentRole.Planner))
            {
                plannerStateReconciled |= RouteAnsweredPlannerBriefAmendment(goal, planner, out _);
                plannerStateReconciled |= PlannerEvidenceWaitWithdrawal.Reconcile(this, goal, planner, _clock, _eventWriter);
            }
        }
        var operatorConsistency = this.GetPlannerOperatorEvidenceConsistencyHold(goalId);
        var ownershipReconciled = PlannerOwnership.Reconcile(goal, (ownerGoal, reviewer) =>
            operatorConsistency is null &&
            !TryFailWorkerResultBlocker(ownerGoal.Id, reviewer, reviewer.LastVerification!, enforceFailureEvidenceRule: true) &&
            TryCompleteTaskWithPassingVerification(ownerGoal, reviewer,
                "Reconciled passing source review after accepted Planner execution ownership projection; full acceptance evidence remains pending."));
        var reconciled = ReconcileSupersededFailedDownstreamTasks(goal, _clock.UtcNow) ||
            ownershipReconciled || plannerStateReconciled;

        if (reconciled)
        {
            RefreshGoalStatus(goal);
        }

        return ReopenTerminalGoalWithNonTerminalTasks(goal, reason) || reconciled;
    }

    public bool ReopenVerifyingGoalAfterAcceptanceAttemptInvalidated(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        var reopenReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(reopenReason))
        {
            throw new ArgumentException("Acceptance invalidation reason cannot be empty.", nameof(reason));
        }

        if (goal.Status != GoalStatus.Verifying ||
            goal.Tasks.All(task => task.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled))
        {
            return false;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.ReopenAfterInvalidatedAcceptance)), GoalStatusTransitionRecorder.GoalLifecycleReopenVerifyingGoalAfterAcceptanceAttemptInvalidated);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reopenReason);
        return true;
    }

    public bool NormalizePrematureCompletedGoalForAcceptance(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        if (goal.Status != GoalStatus.Completed ||
            !goal.Tasks.All(task => BuildTaskVerificationGate(goal, task).GateStatus == VerificationGateStatus.Passed))
        {
            return false;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleNormalizePrematureCompletedGoalForAcceptance);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool ReconcileGoalVerificationStatus(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        if (goal.Status is GoalStatus.Verifying or GoalStatus.Verified or GoalStatus.Parked or GoalStatus.WaitingForHuman)
        {
            return false;
        }

        if (IsTerminalGoalStatus(goal.Status))
        {
            return false;
        }

        if (_humanInputRequests.Values.Any(candidate =>
                candidate.GoalId == goal.Id &&
                !candidate.IsCompleted &&
                candidate.IsCurrentForBrief(goal.AuthoritativeBrief.Version) && HumanWaitPolicyDefaults.BlocksActiveWork(candidate.Kind)))
        {
            return false;
        }

        if (!goal.Tasks.All(task => task.Status == WorkTaskStatus.Completed))
        {
            return false;
        }

        if (!goal.Tasks.All(task => BuildTaskVerificationGate(goal, task).GateStatus == VerificationGateStatus.Passed))
        {
            return false;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleReconcileGoalVerificationStatus);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool BeginGoalAcceptanceVerification(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        if (goal.LifecycleStatus == GoalStatus.Verifying)
        {
            return false;
        }

        if (goal.LifecycleStatus != GoalStatus.Verified)
        {
            throw new InvalidOperationException($"Goal '{goalId}' is {goal.Status}; only Verified goals can start acceptance verification.");
        }

        if (!goal.Tasks.All(task => task.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled) ||
            !goal.Tasks.All(task => BuildTaskVerificationGate(goal, task).GateStatus == VerificationGateStatus.Passed))
        {
            throw new InvalidOperationException($"Goal '{goalId}' cannot enter Verifying until all task verification gates have passed.");
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verifying), GoalStatusTransitionRecorder.GoalLifecycleBeginGoalAcceptanceVerification);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool ReconcileGoalAcceptanceVerified(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        if (goal.LifecycleStatus != GoalStatus.Verifying)
        {
            return false;
        }

        goal.ClearAcceptanceFailure();
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleReconcileGoalAcceptanceVerified);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool ReconcileGoalAcceptanceFailed(
        GoalId goalId,
        IReadOnlyList<string> failedChecks,
        string reason,
        string? branchHeadSha = null,
        string? mainHeadSha = null,
        IReadOnlyList<AcceptanceCheckAttribution>? checkAttributions = null,
        string? baselineAttestation = null)
    {
        var goal = GetGoal(goalId);
        if (goal.LifecycleStatus != GoalStatus.Verifying)
        {
            return false;
        }

        RecordAcceptanceFailure(
            goalId,
            failedChecks,
            branchHeadSha,
            mainHeadSha,
            checkAttributions,
            baselineAttestation);
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.AcceptanceFailed), GoalStatusTransitionRecorder.GoalLifecycleReconcileGoalAcceptanceFailed);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool RouteRecordedAcceptanceFailure(GoalId goalId, string reason) => RouteRecordedAcceptanceFailure(goalId, reason, _ => true);
    public bool RouteRecordedAcceptanceFailure(GoalId goalId, string reason, Func<AcceptanceFailureSummary, bool> canConsume)
    {
        var goal = GetGoal(goalId);
        if (goal.Status != GoalStatus.Verified || goal.LatestAcceptanceFailure is not { } failure || !canConsume(failure))
            return false;
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.AcceptanceFailed), GoalStatusTransitionRecorder.GoalLifecycleRouteRecordedAcceptanceFailure);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public TaskSpec RequeueInterruptedDispatch(
        GoalId goalId,
        TaskId taskId,
        string message,
        RetryCause retryCause,
        string? interruptedDispatchId = null,
        InterruptedWorkCheckpoint? checkpoint = null)
    {
        var goal = GetGoal(goalId);
        EnsureGoalCanResumeWork(goal);
        var task = goal.FindTask(taskId);
        var retryMessage = message.Trim();
        if (string.IsNullOrWhiteSpace(retryMessage))
        {
            throw new ArgumentException("Retry message cannot be empty.", nameof(message));
        }

        if (PlannerEvidenceRecorder.HasCurrentBlockingHumanInput(goal, task, _humanInputRequests.Values))
        {
            throw new InvalidOperationException($"Task '{taskId}' is waiting for human input; answer it before retrying.");
        }

        TaskRetryValidation.ValidateInterruptedWorkCheckpoint(goalId, task, retryCause, interruptedDispatchId, checkpoint);

        task.ClearLatestVerification();
        task.ClearLastExecution();
        task.ClearLastDispatch();
        task.ClearLastProcess();
        if (retryCause != RetryCause.ProviderInterruption)
        {
            task.ClearSubscriptionRetryAfter();
        }
        else if (checkpoint is not null && task.SubscriptionRetryAfter is null)
        {
            var connectivityFailures = Math.Max(
                1,
                ProviderFailureSignals.CountRecoverableProviderConnectivityFailures(task));
            task.SetSubscriptionRetryAfter(
                _clock.UtcNow + BuildProviderConnectivityBackoff(connectivityFailures));
        }
        task.RecordRetry(_clock.UtcNow, retryCause);
        task.SetInterruptedDispatchRecovery(interruptedDispatchId);
        task.SetInterruptedWorkCheckpoint(checkpoint);
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.GoalLifecycleRequeueInterruptedDispatch);
        Append(goal, taskId, ProgressKind.TaskRetried, retryMessage);
        ReopenTerminalGoalWithNonTerminalTasks(goal, $"Interrupted dispatch recovery reopened goal because task {task.Id.Value[..8]} is dispatchable.");
        RefreshGoalStatus(goal);
        return task;
    }

    public int RecordCriterionRetryFeedback(GoalId goalId, TaskId taskId, IReadOnlyList<string> feedback) =>
        AcceptanceRetryFeedbackRecorder.Record(GetGoal(goalId), taskId, feedback);

    public void RecordAcceptanceFailure(
        GoalId goalId,
        IReadOnlyList<string> failedChecks,
        string? branchHeadSha = null,
        string? mainHeadSha = null,
        IReadOnlyList<AcceptanceCheckAttribution>? checkAttributions = null,
        string? baselineAttestation = null,
        string? attemptId = null,
        SoloAcceptanceFailureReceipt? soloFailureReceipt = null)
    {
        var goal = GetGoal(goalId);
        goal.RecordAcceptanceFailure(
            failedChecks,
            _clock.UtcNow,
            branchHeadSha,
            mainHeadSha,
            checkAttributions,
            baselineAttestation, attemptId, soloFailureReceipt);
        RecordCarriedAcceptanceFindingGateOutcome(goalId, branchHeadSha, passed: false, source: "deterministic acceptance failure");
    }

    public void ClearAcceptanceFailure(GoalId goalId)
    {
        var goal = GetGoal(goalId);
        goal.ClearAcceptanceFailure();
    }

    public bool RestoreVerifiedForClassifiedAcceptanceFailure(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        goal.ClearAcceptanceFailure();
        if (goal.Status != GoalStatus.AcceptanceFailed)
        {
            return false;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleRestoreVerifiedForClassifiedAcceptanceFailure);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    public bool RestoreVerifiedForSupersededAcceptanceFailure(
        GoalId goalId,
        string? currentBranchHeadSha,
        string? currentMainHeadSha)
    {
        var goal = GetGoal(goalId);
        if (goal.Status is not (GoalStatus.AcceptanceFailed or GoalStatus.Verified or GoalStatus.Active) ||
            goal.LatestAcceptanceFailure is not { } failure ||
            string.IsNullOrWhiteSpace(failure.BranchHeadSha) ||
            string.IsNullOrWhiteSpace(failure.MainHeadSha) ||
            string.IsNullOrWhiteSpace(currentBranchHeadSha) ||
            string.IsNullOrWhiteSpace(currentMainHeadSha))
        {
            return false;
        }

        if (string.Equals(failure.BranchHeadSha, currentBranchHeadSha, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(failure.MainHeadSha, currentMainHeadSha, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (goal.Tasks.Any(task => task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled)) ||
            goal.Tasks.Any(task =>
                task.Status == WorkTaskStatus.Completed &&
                task.LastVerification is not { Succeeded: true }))
        {
            return false;
        }

        goal.ClearAcceptanceFailure();
        goal.ResetAcceptanceIdentityStale();
        if (goal.Status != GoalStatus.Verified)
            GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleRestoreVerifiedForSupersededAcceptanceFailure);
        Append(
            goal,
            null,
            ProgressKind.GoalPolicyDecision,
            $"Superseded acceptance failure restored Verified: " +
            $"recorded branch={failure.BranchHeadSha} main={failure.MainHeadSha}; " +
            $"current branch={currentBranchHeadSha} main={currentMainHeadSha}.");
        return true;
    }

    public int RetryAcceptanceGate(GoalId goalId, string operatorReason)
    {
        var goal = GetGoal(goalId);
        var reason = ValidateAcceptanceGateRetry(goal, operatorReason);

        goal.ClearAcceptanceFailure();
        goal.ResetAutomaticAcceptanceRetryCount();
        goal.ResetAcceptanceIdentityStale();
        var operatorRegateCount = goal.IncrementOperatorAcceptanceRegateCount();
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Verified), GoalStatusTransitionRecorder.GoalLifecycleRetryAcceptanceGate);
        Append(
            goal,
            null,
            ProgressKind.GoalPolicyDecision,
            $"Operator requested acceptance re-gate ({operatorRegateCount}/{Goal.OperatorAcceptanceRegateCap}): {reason}");
        return operatorRegateCount;
    }

    public void ValidateAcceptanceGateRetry(GoalId goalId, string operatorReason) =>
        ValidateAcceptanceGateRetry(GetGoal(goalId), operatorReason);

    private static string ValidateAcceptanceGateRetry(Goal goal, string operatorReason)
    {
        var reason = operatorReason.Trim();
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Acceptance retry reason cannot be empty.", nameof(operatorReason));
        }

        var hasRetryableGoalState = goal.Status == GoalStatus.AcceptanceFailed || SoloAcceptanceCorrectionHold.IsHeld(goal) ||
            (goal.Status == GoalStatus.Verified && goal.LatestAcceptanceFailure is { IsEnvironmentalApparatus: true });
        if (!hasRetryableGoalState)
        {
            throw new InvalidOperationException(
                $"Goal '{goal.Id.Value[..8]}' is {goal.Status}, not AcceptanceFailed, " +
                "a typed Verified apparatus hold, or a Verified solo acceptance correction hold. " +
                "acceptance-retry is only valid after a failed acceptance gate.");
        }

        var incompleteTask = goal.Tasks.FirstOrDefault(task =>
            task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled));
        if (incompleteTask is not null)
        {
            var taskNumber = TaskDisplayNumber.Resolve(goal, incompleteTask.Id);
            var correctLever = incompleteTask.Status switch
            {
                WorkTaskStatus.Failed => $"retry {goal.Id.Value[..8]} {taskNumber} <reason>",
                WorkTaskStatus.WaitingForHuman => "answer <request-id> <answer>",
                WorkTaskStatus.Running => $"refresh-dispatch {goal.Id.Value[..8]} {taskNumber}",
                _ => $"conduct {goal.Id.Value[..8]} --loop"
            };
            throw new InvalidOperationException(
                $"Goal '{goal.Id.Value[..8]}' task {taskNumber} is {incompleteTask.Status}, not Completed or Cancelled; use '{correctLever}' instead of acceptance-retry.");
        }

        var unverifiedTask = goal.Tasks.FirstOrDefault(task =>
            task.Status == WorkTaskStatus.Completed &&
            task.LastVerification is not { Succeeded: true });
        if (unverifiedTask is not null)
        {
            var taskNumber = TaskDisplayNumber.Resolve(goal, unverifiedTask.Id);
            var verificationState = unverifiedTask.LastVerification is null
                ? "has no verification"
                : "latest verification did not pass";
            throw new InvalidOperationException(
                $"Goal '{goal.Id.Value[..8]}' task {taskNumber} is Completed but {verificationState}; " +
                $"use 'verify-manual {goal.Id.Value[..8]} {taskNumber} passed <note>' after validating the work, " +
                "or retry the task if the work is wrong.");
        }

        if (goal.OperatorAcceptanceRegateCount >= Goal.OperatorAcceptanceRegateCap)
        {
            throw new InvalidOperationException(
                $"Goal '{goal.Id.Value[..8]}' has reached the acceptance-retry cap of {Goal.OperatorAcceptanceRegateCap} operator re-gates; inspect and repair the persistent gate failure before retrying.");
        }

        return reason;
    }

    public void ClearCriterionRetryFeedback(GoalId goalId, TaskId taskId)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        task.ClearCriterionRetryFeedback();
    }

    public TaskSpec RedelegateTask(GoalId goalId, TaskId taskId, IReadOnlyList<AgentDefinition> availableAgents)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);

        if (task.Status == WorkTaskStatus.Running || task.LastProcess is { IsRunning: true })
        {
            throw new InvalidOperationException($"Task '{taskId}' is running; cancel or refresh it before re-delegating.");
        }

        if (task.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Failed))
        {
            throw new InvalidOperationException($"Task '{taskId}' status is {task.Status}; only Assigned or Failed tasks can be re-delegated.");
        }

        var currentAgentId = task.AssignedAgentId;
        var agent = availableAgents.FirstOrDefault(candidate =>
            candidate.Status == AgentStatus.Available &&
            candidate.Role == task.RequiredRole &&
            candidate.Id != currentAgentId) ??
            availableAgents.FirstOrDefault(candidate =>
                candidate.Status == AgentStatus.Available && candidate.Role == task.RequiredRole);
        if (agent is null)
        {
            throw new KeyNotFoundException($"No available {task.RequiredRole} agent was found for task '{taskId}'.");
        }

        var previousAgentId = task.AssignedAgentId?.Value ?? "none";
        var assignmentChanged = task.AssignedAgentId != agent.Id;
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.AssignTo(agent.Id), TaskStatusTransitionRecorder.GoalLifecycleRedelegateTask);
        if (assignmentChanged)
        {
            task.AdvanceConductorRoutingRevision();
        }
        Append(
            goal,
            task.Id,
            ProgressKind.TaskRedelegated,
            $"Re-delegated {task.RequiredRole} task from agent '{previousAgentId}' to agent '{agent.Id.Value}' ({agent.Name}).");
        if (assignmentChanged)
        {
            ReleaseCrossProviderSubscriptionDeferral(goal, task, agent);
        }
        RefreshGoalStatus(goal);
        return task;
    }

    public TaskSpec ReassignTaskAgent(GoalId goalId, TaskId taskId, AgentDefinition agent, string? reason = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);

        if (agent.Role != task.RequiredRole)
        {
            throw new InvalidOperationException($"Agent '{agent.Id.Value}' has role {agent.Role}; task '{taskId}' requires {task.RequiredRole}.");
        }

        var previousAgentId = task.AssignedAgentId?.Value ?? "none";
        var preparedDispatchRequiresRebuild = task.Status == WorkTaskStatus.Running &&
            task.LastDispatch is not null &&
            task.LastProcess is null;
        var authorizedAttemptUnaffected = task.Status == WorkTaskStatus.Running &&
            task.LastDispatch is not null &&
            task.LastProcess is not null;
        var authorizedHarness = task.LastDispatch?.WorkerName;
        var assignmentChanged = task.AssignedAgentId != agent.Id;
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.AssignTo(agent.Id), TaskStatusTransitionRecorder.GoalLifecycleReassignTaskAgentAssign);
        if (assignmentChanged)
        {
            task.AdvanceConductorRoutingRevision();
        }
        if (preparedDispatchRequiresRebuild || authorizedAttemptUnaffected)
        {
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Running), TaskStatusTransitionRecorder.GoalLifecycleReassignTaskAgentRunning);
        }

        var routingEffect = authorizedAttemptUnaffected
            ? $" Authorized attempt on harness '{authorizedHarness}' remains unchanged; the acknowledged assignment applies to the next attempt."
            : preparedDispatchRequiresRebuild
                ? " The prepared command is invalidated and will be rebuilt from the acknowledged assignment at the final pre-start boundary."
                : " The acknowledged assignment applies to the next dispatch.";
        var operatorReason = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Reason: {reason.Trim()}";
        Append(
            goal,
            task.Id,
            ProgressKind.TaskRedelegated,
            $"Reassigned {task.RequiredRole} task from agent '{previousAgentId}' to agent '{agent.Id.Value}' ({agent.Name})." +
            routingEffect +
            operatorReason);
        if (assignmentChanged)
        {
            ReleaseCrossProviderSubscriptionDeferral(goal, task, agent);
        }
        RefreshGoalStatus(goal);
        return task;
    }

    public TaskSpec SubstituteProviderHeldTaskAgent(GoalId goalId, TaskId taskId, AgentDefinition substitute, string heldBindingKey,
        string evidenceReceipt, ProviderSubscriptionCooldown? subscriptionCooldown = null, string? unavailableProviderDetails = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (goal.Timeline.Any(evt => evt.TaskId == taskId && evt.Kind == ProgressKind.ProviderHoldSubstituted))
            throw new InvalidOperationException("A provider-held task may be substituted only once.");
        if (task.AssignedAgentId == substitute.Id)
            throw new InvalidOperationException("A provider hold substitute must change the assigned agent.");
        var provenance = ProviderHoldSubstitutionProvenance.Create(task.AssignedAgentId, substitute.Id, heldBindingKey, evidenceReceipt, subscriptionCooldown, unavailableProviderDetails);
        task = ReassignTaskAgent(goalId, taskId, substitute, provenance.ReassignmentReason);
        Append(goal, taskId, ProgressKind.ProviderHoldSubstituted, provenance.Message + subscriptionCooldown?.DescribeLimit());
        return task;
    }

    public TaskSpec SubstituteCapabilityBlockedTaskAgent(GoalId goalId, TaskId taskId, AgentDefinition substitute,
        string capabilityCode)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (goal.Timeline.Any(evt => evt.TaskId == taskId && evt.Kind == ProgressKind.ProviderCapabilitySubstituted))
            throw new InvalidOperationException("A capability-blocked task may be substituted only once.");
        var heldAgentId = task.AssignedAgentId?.Value ?? "none";
        if (task.AssignedAgentId == substitute.Id)
            throw new InvalidOperationException("A capability substitute must change the assigned agent.");
        task = ReassignTaskAgent(goalId, taskId, substitute, "Provider capability substitution.");
        Append(goal, taskId, ProgressKind.ProviderCapabilitySubstituted,
            $"capability={capabilityCode}; held agent={heldAgentId}; substitute={substitute.Id.Value}");
        return task;
    }

    private void ReleaseCrossProviderSubscriptionDeferral(Goal goal, TaskSpec task, AgentDefinition newAgent)
    {
        if (!ProviderLimitSignals.TryGetSubscriptionLimitRetryAfter(task, out var retryAfter))
            return;

        var releasedProvider = ProviderLimitSignals.GetSubscriptionDeferralProvider(task);
        var newProvider = newAgent.Model.ProviderName;
        if (string.IsNullOrWhiteSpace(releasedProvider) || string.IsNullOrWhiteSpace(newProvider))
            return;

        if (string.Equals(releasedProvider, newProvider, StringComparison.OrdinalIgnoreCase))
        {
            var newModel = ProviderLimitSignals.GetSubscriptionModelName(newAgent);
            if (!ProviderLimitSignals.TryGetTaskSubscriptionCooldown(task, _clock.UtcNow, out var cooldown) ||
                cooldown.ModelName is null || cooldown.AppliesToModel(newModel))
                return;
            task.ClearSubscriptionRetryAfter();
            task.RecordSubscriptionDeferralRelease(_clock.UtcNow);
            Append(goal, task.Id, ProgressKind.TaskNote,
                $"Released subscription deferral on provider '{releasedProvider}' until {retryAfter.ToUniversalTime():O} after reassignment to provider '{newProvider}'." +
                $" Limited model '{cooldown.ModelName}'; reassigned model '{newModel}'.");
            return;
        }

        task.ClearSubscriptionRetryAfter();
        task.RecordSubscriptionDeferralRelease(_clock.UtcNow);
        Append(goal, task.Id, ProgressKind.TaskNote,
            $"Released subscription deferral on provider '{releasedProvider}' until {retryAfter.ToUniversalTime():O} after reassignment to provider '{newProvider}'.");
    }

    public TaskSpec AcknowledgeSubscriptionLimitReview(GoalId goalId, TaskId taskId, string note)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        var reviewNote = note.Trim();
        if (string.IsNullOrWhiteSpace(reviewNote))
        {
            throw new ArgumentException("Subscription limit review note cannot be empty.", nameof(note));
        }

        var failureCount = SubscriptionLimitEvidence.CountRecoverableSubscriptionLimitFailures(task);
        if (failureCount < DispatchFailureClassifier.RecoverableSubscriptionLimitReviewThreshold)
        {
            throw new InvalidOperationException($"Task '{taskId}' does not have repeated recoverable subscription usage-limit failures to review.");
        }

        task.RecordSubscriptionLimitReview(reviewNote, _clock.UtcNow, failureCount);
        if (task.Status == WorkTaskStatus.Failed &&
            task.VerificationHistory.LastOrDefault() is { Succeeded: false } latest &&
            SubscriptionLimitEvidence.IsRecoverableSubscriptionLimitFailure(latest))
        {
            task.ClearLatestVerification();
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.GoalLifecycleAcknowledgeSubscriptionLimitReview);
        }

        Append(
            goal,
            taskId,
            ProgressKind.TaskSubscriptionLimitReviewAcknowledged,
            $"Subscription usage-limit review acknowledged after {failureCount} recoverable failure(s): {reviewNote}");
        RefreshGoalStatus(goal);
        return task;
    }

    public Goal CancelGoal(GoalId goalId, string reason) => StopGoal(goalId, GoalStatus.Cancelled, reason);

    public Goal CancelGoal(GoalId goalId, string reason, bool allowLiveDispatches) =>
        StopGoal(goalId, GoalStatus.Cancelled, reason, allowLiveDispatches);

    public Goal SupersedeGoal(GoalId goalId, string reason) => StopGoal(goalId, GoalStatus.Superseded, reason);

    public Goal SupersedeGoal(GoalId goalId, string reason, bool allowLiveDispatches) =>
        StopGoal(goalId, GoalStatus.Superseded, reason, allowLiveDispatches);

    public Goal ParkGoal(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        var parkReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(parkReason))
        {
            throw new ArgumentException("Goal park reason cannot be empty.", nameof(reason));
        }

        if (goal.Status == GoalStatus.Completed)
        {
            throw new InvalidOperationException($"Goal '{goalId}' is Completed and cannot be parked.");
        }

        if (IsTerminalGoalStatus(goal.Status))
        {
            throw new InvalidOperationException($"Goal '{goalId}' is already {goal.Status}.");
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.ApplyExplicitDisposition(GoalExplicitDispositionAction.Park), GoalStatusTransitionRecorder.ApplyExplicitDispositionPark);
        var resolution = GoalParkResolution.Build(parkReason);
        CompleteOpenHumanInputRequestsForGoal(goal.Id, resolution);
        Append(goal, null, ProgressKind.GoalPolicyDecision, resolution);
        return goal;
    }

    public Goal UnparkGoal(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        var unparkReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(unparkReason))
        {
            throw new ArgumentException("Goal unpark reason cannot be empty.", nameof(reason));
        }

        if (goal.Status != GoalStatus.Parked)
        {
            throw new InvalidOperationException(
                $"unpark-goal only applies to Parked goals; goal '{goalId}' is {goal.Status}. " +
                "No state changed. Use status <goal> to inspect the current lifecycle state.");
        }

        var hadExplicitDisposition = goal.ExplicitDisposition is not null;
        // An escalated acceptance episode needs ordinary readmission after unpark, not
        // restoration of its stale gate-running state. Keep RED and terminal outcomes.
        var resumeAcceptanceEscalation = goal.LifecycleStatus is GoalStatus.Verifying or GoalStatus.Verified &&
            goal.Timeline.LastOrDefault(evt => evt.TickOutcome is not null)?.TickOutcome is
            { OutcomeKind: "Escalated", LifecycleState: nameof(GoalLifecycleState.Verified),
              EscalationKind: nameof(Conductor.ConductorEscalationKind.BackgroundAcceptanceFailed) or
                  nameof(Conductor.ConductorEscalationKind.AcceptanceVerificationFailed) };
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.ApplyExplicitDisposition(GoalExplicitDispositionAction.Unpark), GoalStatusTransitionRecorder.ApplyExplicitDispositionUnpark);
        if (resumeAcceptanceEscalation)
            GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.UnparkResumedAcceptanceEscalation)), GoalStatusTransitionRecorder.GoalLifecycleUnparkGoal);
        else if (hadExplicitDisposition && !IsTerminalGoalStatus(goal.Status) &&
            goal.Status is not (GoalStatus.Verifying or GoalStatus.AcceptanceFailed))
            RefreshGoalStatus(goal, allowParkedRefresh: true);
        Append(goal, null, ProgressKind.GoalPolicyDecision, $"Goal unparked: {unparkReason}");
        return goal;
    }

    public int RefreshParkedGoalsWithResolvedHumanWaits()
    {
        var promoted = 0;
        foreach (var goal in _goals.Values.Where(goal => goal.Status == GoalStatus.Parked).ToArray())
        {
            if (_humanInputRequests.Values.Any(request =>
                    request.GoalId == goal.Id &&
                    !request.IsCompleted &&
                    request.IsCurrentForBrief(goal.AuthoritativeBrief.Version) && HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind)) ||
                !HasHumanInputResolvedAfterLatestParkDecision(goal))
            {
                continue;
            }

            RestoreTasksAfterResolvedHumanInput(goal);
            RefreshGoalStatus(goal, allowParkedRefresh: true);
            if (goal.Status != GoalStatus.Parked)
            {
                promoted++;
                Append(goal, null, ProgressKind.GoalPolicyDecision, "Goal unparked: resolved parked human wait.");
            }
        }

        return promoted;
    }

    public Goal CompleteGoal(GoalId goalId, string reason)
    {
        var goal = GetGoal(goalId);
        var completeReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(completeReason))
        {
            throw new ArgumentException("Goal completion reason cannot be empty.", nameof(reason));
        }

        if (goal.LifecycleStatus == GoalStatus.Completed)
        {
            return goal;
        }

        if (goal.LifecycleStatus is not (GoalStatus.Verifying or GoalStatus.Verified))
        {
            throw new InvalidOperationException($"Goal '{goalId}' is {goal.Status}; only Verifying or Verified goals can be completed.");
        }

        if (CriterionEvidenceLifecycle.DescribeCompletionRefusal(goal) is { } evidenceRefusal)
        {
            throw new InvalidOperationException(evidenceRefusal);
        }

        if (goal.LifecycleStatus == GoalStatus.Verifying &&
            !goal.Tasks.All(task => task.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled))
        {
            throw new InvalidOperationException($"Goal '{goalId}' cannot complete from Verifying until every task is terminal.");
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Completed), GoalStatusTransitionRecorder.GoalLifecycleCompleteGoal);
        DismissOpenDismissibleHumanInputForTerminalGoal(goal, GoalStatus.Completed);
        Append(goal, null, ProgressKind.GoalPolicyDecision, completeReason);
        return goal;
    }

    public Goal CompleteGoalFromMergeEvidence(
        GoalId goalId,
        string integrateSha,
        string reason,
        bool recoveringFromReceipt = false)
    {
        var goal = GetGoal(goalId);
        var normalizedIntegrateSha = integrateSha?.Trim() ?? string.Empty;
        var completeReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedIntegrateSha))
        {
            throw new ArgumentException("Integrate commit SHA cannot be empty.", nameof(integrateSha));
        }

        if (string.IsNullOrWhiteSpace(completeReason))
        {
            throw new ArgumentException("Goal completion reason cannot be empty.", nameof(reason));
        }

        if (goal.LifecycleStatus == GoalStatus.Completed)
        {
            return goal;
        }

        var refusal = DescribeMergeEvidenceCompletionRefusal(goal);
        if (refusal is not null)
        {
            throw new InvalidOperationException(refusal);
        }

        foreach (var task in goal.Tasks.Where(task =>
                     !recoveringFromReceipt &&
                     task.Status is (WorkTaskStatus.Cancelled or WorkTaskStatus.Failed)))
        {
            Append(
                goal,
                task.Id,
                ProgressKind.GoalPolicyDecision,
                $"MERGE_EVIDENCE_CONFLICT task={task.Id.Value} status={task.Status} " +
                $"terminalization=landed integrateSha={normalizedIntegrateSha}");
        }

        if (!recoveringFromReceipt && goal.Status is not (GoalStatus.Verifying or GoalStatus.Verified))
        {
            Append(
                goal,
                null,
                ProgressKind.GoalPolicyDecision,
                $"MERGE_EVIDENCE_CONFLICT goalStatus={goal.Status} terminalization=landed " +
                $"integrateSha={normalizedIntegrateSha}");
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Completed), GoalStatusTransitionRecorder.GoalLifecycleCompleteGoalFromMergeEvidence);
        DismissOpenDismissibleHumanInputForTerminalGoal(goal, GoalStatus.Completed);
        if (!recoveringFromReceipt)
        {
            // The landing sweep reads the final progress entry as its committed decision.
            Append(goal, null, ProgressKind.GoalPolicyDecision, completeReason);
        }
        return goal;
    }

    public string? DescribeMergeEvidenceCompletionRefusal(GoalId goalId) =>
        DescribeMergeEvidenceCompletionRefusal(GetGoal(goalId));

    private static string? DescribeMergeEvidenceCompletionRefusal(Goal goal)
    {
        if (goal.LifecycleStatus == GoalStatus.Completed)
        {
            return null;
        }

        if (IsTerminalGoalStatus(goal.LifecycleStatus))
        {
            return $"Goal '{goal.Id}' is already terminal as {goal.Status}; merge evidence cannot rewrite that terminal outcome.";
        }

        if (CriterionEvidenceLifecycle.DescribeCompletionRefusal(goal, fromMergeEvidence: true) is { } evidenceRefusal)
        {
            return evidenceRefusal;
        }

        if (goal.Tasks.Any(task =>
                task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled or WorkTaskStatus.Failed) ||
                task.LastProcess is { IsRunning: true }))
        {
            return $"Goal '{goal.Id}' cannot complete from merge evidence while any task is non-terminal or has a live process.";
        }

        return null;
    }

    public void RecordGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha)
    {
        _eventWriter.AppendGoalLandedFromAncestry(
            goalId,
            goalBranch,
            branchTip,
            mainSha);
    }

    public void RecordGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha)
    {
        _eventWriter.AppendGoalLandedFromMergeEvidence(
            goalId,
            goalBranch,
            integrateSha,
            mainSha);
    }

    private Goal StopGoal(GoalId goalId, GoalStatus terminalStatus, string reason, bool allowLiveDispatches = false)
    {
        var goal = GetGoal(goalId);
        var stopReason = reason?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(stopReason))
        {
            throw new ArgumentException("Goal stop reason cannot be empty.", nameof(reason));
        }

        if (goal.LifecycleStatus == GoalStatus.Completed)
        {
            throw new InvalidOperationException($"Goal '{goalId}' is Completed and cannot be cancelled or superseded.");
        }

        if (IsTerminalGoalStatus(goal.LifecycleStatus))
        {
            throw new InvalidOperationException($"Goal '{goalId}' is already {goal.LifecycleStatus}.");
        }

        var runningTasks = goal.Tasks
            .Where(task => task.LastProcess is { IsRunning: true })
            .ToList();
        if (runningTasks.Count > 0 && !allowLiveDispatches)
        {
            var taskList = string.Join(", ", runningTasks.Select(task => $"{task.Id.Value[..8]} pid={task.LastProcess!.ProcessId}"));
            throw new InvalidOperationException($"Goal '{goalId}' has running dispatch process(es): {taskList}. Cancel or refresh them before stopping the goal.");
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(terminalStatus), GoalStatusTransitionRecorder.GoalLifecycleStopGoal);
        DismissOpenDismissibleHumanInputForTerminalGoal(goal, terminalStatus);
        // Stop callers read the final progress entry as their committed lifecycle event.
        Append(
            goal,
            null,
            terminalStatus == GoalStatus.Superseded ? ProgressKind.GoalSuperseded : ProgressKind.GoalCancelled,
            stopReason);
        return goal;
    }

    public void ReportTaskProgress(
        GoalId goalId,
        TaskId taskId,
        WorkTaskStatus status,
        string message,
        string? observedCandidate = null,
        CriteriaCorrectionSource correctionSource = CriteriaCorrectionSource.Operator,
        ProgressFailurePayload? failure = null)
    {
        if (status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned or WorkTaskStatus.WaitingForHuman)
        {
            throw new ArgumentException($"Status '{status}' is not a reportable agent progress state.", nameof(status));
        }

        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(status), TaskStatusTransitionRecorder.GoalLifecycleReportTaskProgress);

        var kind = status switch
        {
            WorkTaskStatus.Running => ProgressKind.TaskStarted,
            WorkTaskStatus.Completed => ProgressKind.TaskCompleted,
            WorkTaskStatus.Failed => ProgressKind.TaskFailed,
            WorkTaskStatus.Cancelled => ProgressKind.TaskCancelled,
            _ => ProgressKind.TaskUpdated
        };

        RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, kind, message, correctionSource);
        Append(goal, taskId, kind, message, failure: failure);
        if (status is WorkTaskStatus.Completed or WorkTaskStatus.Failed or WorkTaskStatus.Cancelled)
        {
            ReconcileRetainedDownstreamTasks(
                goal,
                task,
                _clock.UtcNow,
                observedCandidate: observedCandidate);
        }

        RefreshGoalStatus(goal);
    }

    public void EscalateTaskFailure(GoalId goalId, TaskId taskId, string message)
    {
        var escalationMessage = message?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(escalationMessage))
        {
            throw new ArgumentException("Escalation message cannot be empty.", nameof(message));
        }

        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (task.Status is WorkTaskStatus.Running || task.LastProcess is { IsRunning: true })
        {
            throw new InvalidOperationException($"Task '{taskId}' is still running and cannot be escalated.");
        }

        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Failed), TaskStatusTransitionRecorder.GoalLifecycleEscalateTaskFailure);
        RecordEffectiveAcceptanceCriteriaCorrections(goal, taskId, ProgressKind.TaskFailed, escalationMessage,
            CriteriaCorrectionSource.Escalation);
        Append(goal, taskId, ProgressKind.TaskFailed, escalationMessage);
        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Failed), GoalStatusTransitionRecorder.GoalLifecycleEscalateTaskFailure);
        Append(
            goal,
            null,
            ProgressKind.GoalPolicyDecision,
            $"Goal failed because task {task.Id.Value[..8]} reached an explicit terminal escalation.");
    }

    private void ResetTaskForRetry(GoalId goalId,
        TaskSpec task,
        DateTimeOffset retryAt,
        RetryCause retryCause,
        RetryRoundKind? retryRoundKind = null,
        bool inherited = false)
    {
        task.ClearLatestVerification();
        task.ClearLastExecution();
        task.ClearLastDispatch();
        task.ClearLastProcess();
        task.ClearSubscriptionRetryAfter();
        task.SetInterruptedDispatchRecovery(null);
        task.RecordRetry(retryAt, retryCause, retryRoundKind, inherited);
        TaskStatusTransitionRecorder.Record(_eventWriter, goalId, task.SetStatus(HumanInputAnswerRouting.GetRetryResetStatus(task)), TaskStatusTransitionRecorder.GoalLifecycleResetTaskForRetry);
    }

    internal bool ReopenTerminalGoalWithNonTerminalTasks(Goal goal, string reason)
    {
        if (goal.IsExplicitlyParked || IsReopenProtectedGoalStatus(goal.LifecycleStatus) ||
            !IsTerminalGoalStatus(goal.Status) ||
            goal.Tasks.All(task => task.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled))
        {
            return false;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.ReopenTerminalWithNonTerminalTasks)), GoalStatusTransitionRecorder.GoalLifecycleReopenTerminalGoalWithNonTerminalTasks);
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
        return true;
    }

    private void ReopenAcceptanceFailedGoalWithRetry(Goal goal, TaskSpec retriedTask, string reason)
    {
        if (goal.LifecycleStatus != GoalStatus.AcceptanceFailed ||
            retriedTask.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled)
        {
            return;
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalReopenStatusDerivation.Derive(goal.Status, GoalReopenReason.ReopenAcceptanceFailedWithRetry)), GoalStatusTransitionRecorder.GoalLifecycleReopenAcceptanceFailedGoalWithRetry);
        goal.DeferAcceptanceFailureForRetry();
        goal.ResetAcceptanceIdentityStale();
        Append(goal, null, ProgressKind.GoalPolicyDecision, reason);
    }

    private void InvalidateDownstreamTasks(
        Goal goal,
        TaskSpec retriedTask,
        DateTimeOffset retryAt,
        string? priorCandidate,
        RetryCause retryCause)
    {
        foreach (var downstream in goal.Tasks.Where(task => IsDownstreamRole(retriedTask.RequiredRole, task.RequiredRole)))
        {
            if (downstream.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned &&
                downstream.LastVerification is null &&
                downstream.LastExecution is null &&
                downstream.LastDispatch is null &&
                downstream.LastProcess is null &&
                downstream.SubscriptionRetryAfter is null)
            {
                continue;
            }

            if (DownstreamVerdictPatchEquivalence.TryPreserveForRetry(
                    _candidatePatchEquivalence, goal, downstream, retriedTask, priorCandidate,
                    SameNonEmptyReviewedCommit, out var preservationMessage))
            {
                Append(goal, downstream.Id, ProgressKind.TaskUpdated, preservationMessage);
                continue;
            }

            ResetTaskForRetry(goal.Id, downstream, retryAt, retryCause, inherited: true);
            Append(
                goal,
                downstream.Id,
                ProgressKind.TaskRetried,
                DownstreamInvalidationMessage.UpstreamRetried(downstream.RequiredRole, retriedTask.RequiredRole, retriedTask.Id));
        }
    }

    private void ReconcileRetainedDownstreamTasks(
        Goal goal,
        TaskSpec retriedTask,
        DateTimeOffset reconciledAt,
        string? provenCancelledCandidate = null,
        string? observedCandidate = null)
    {
        if (retriedTask.LatestRetryAt is null)
        {
            return;
        }

        var currentCandidateSha = retriedTask.Status == WorkTaskStatus.Completed
            ? retriedTask.LastDispatch?.ResultCommit ?? observedCandidate
            : retriedTask.Status == WorkTaskStatus.Cancelled
                ? provenCancelledCandidate
                : null;
        var currentCandidateKnown = !string.IsNullOrWhiteSpace(currentCandidateSha);
        var currentCandidate = !currentCandidateKnown
            ? "unknown"
            : currentCandidateSha!.Trim();
        foreach (var downstream in goal.Tasks.Where(task =>
                     IsDownstreamRole(retriedTask.RequiredRole, task.RequiredRole) &&
                     task.Status == WorkTaskStatus.Completed &&
                     task.LastVerification is not null))
        {
            if (DownstreamVerdictPatchEquivalence.TryPreserveForCompletion(
                    _candidatePatchEquivalence, goal, downstream, retriedTask, currentCandidateSha,
                    SameNonEmptyReviewedCommit, out var preservationMessage))
            {
                Append(goal, downstream.Id, ProgressKind.TaskUpdated, preservationMessage);
                continue;
            }

            var reviewedCandidate = string.IsNullOrWhiteSpace(downstream.LastVerification!.ReviewedCommit)
                ? "unknown"
                : downstream.LastVerification.ReviewedCommit.Trim();
            var invalidationReason = currentCandidateKnown
                ? $"changed candidate from {reviewedCandidate} to {currentCandidate}"
                : $"did not prove candidate {reviewedCandidate} unchanged (result {currentCandidate}; status {retriedTask.Status})";
            ResetTaskForRetry(goal.Id, downstream, reconciledAt, retriedTask.PendingRetryCause, inherited: true);
            Append(
                goal,
                downstream.Id,
                ProgressKind.TaskRetried,
                DownstreamInvalidationMessage.RetriedWithReason(downstream.RequiredRole, retriedTask.RequiredRole, retriedTask.Id, invalidationReason));
        }

        ReconcileSupersededFailedDownstreamTasks(goal, reconciledAt);
    }

    private bool ReconcileSupersededFailedDownstreamTasks(
        Goal goal,
        DateTimeOffset reconciledAt)
    {
        if (goal.Status is GoalStatus.Parked or GoalStatus.WaitingForHuman)
        {
            return false;
        }

        var reconciled = false;
        foreach (var downstream in goal.Tasks.Where(task =>
                     task.RequiredRole is AgentRole.Tester or AgentRole.Reviewer &&
                     task.Status == WorkTaskStatus.Failed &&
                     task.LastProcess is not { IsRunning: true } &&
                     task.LastVerification is not null))
        {
            var decision = VerifyingFindingCurrency.Evaluate(goal, downstream, downstream.LastVerification!);
            if (decision.Disposition == VerifyingFindingDisposition.Current)
            {
                continue;
            }

            var reviewedCandidate = string.IsNullOrWhiteSpace(downstream.LastVerification!.ReviewedCommit)
                ? "unknown"
                : downstream.LastVerification.ReviewedCommit.Trim();
            var repairTask = decision.RepairTaskId is { } repairTaskId
                ? goal.FindTask(repairTaskId)
                : null;
            ResetTaskForRetry(goal.Id, downstream, reconciledAt, repairTask?.PendingRetryCause ?? downstream.PendingRetryCause, inherited: true);
            var reason = decision.Disposition == VerifyingFindingDisposition.SupersededByCompletedRepair
                ? $"completed Developer repair {repairTask!.Id.Value[..8]} produced candidate {decision.RepairedCandidate}"
                : "a later verification superseded that stored verdict";
            Append(
                goal,
                downstream.Id,
                ProgressKind.TaskRetried,
                DownstreamInvalidationMessage.SupersededVerdict(downstream.RequiredRole, reviewedCandidate, reason));
            reconciled = true;
        }

        return reconciled;
    }

    private static bool IsDownstreamRole(AgentRole upstream, AgentRole candidate) =>
        TaskRetryValidation.IsDownstreamRole(upstream, candidate);

    public HumanInputRequest RequestHumanInput(
        GoalId goalId,
        TaskId? taskId,
        string question,
        HumanWaitKind kind = HumanWaitKind.SpecClarification,
        bool? isAutoDefaultable = null,
        bool? isDismissible = null,
        bool isAnswerRequired = true,
        bool? isExternallyBlocked = null,
        string? suggestedDefaultAnswer = null,
        string? resumeCommand = null)
    {
        return RequestHumanInputDeduplicated(
            goalId,
            taskId,
            question,
            kind,
            isAutoDefaultable,
            isDismissible,
            isAnswerRequired,
            isExternallyBlocked,
            suggestedDefaultAnswer,
            resumeCommand).Request;
    }

    public HumanInputRequest RecordAnsweredOperatorHumanInput(GoalId goalId, string question, string answer,
        HumanWaitKind kind = HumanWaitKind.Other)
    {
        lock (_humanInputRequestLock)
        {
            return AnsweredOperatorHumanInputRecorder.Record(GetGoal(goalId), question, answer, _clock.UtcNow,
                _humanInputRequests, (g, t, k, message) => Append(g, t, k, message), kind);
        }
    }

    public HumanInputRequestCreationResult RequestHumanInputDeduplicated(
        GoalId goalId,
        TaskId? taskId,
        string question,
        HumanWaitKind kind = HumanWaitKind.SpecClarification,
        bool? isAutoDefaultable = null,
        bool? isDismissible = null,
        bool isAnswerRequired = true,
        bool? isExternallyBlocked = null,
        string? suggestedDefaultAnswer = null,
        string? resumeCommand = null,
        string? questionFingerprint = null,
        string? blockerFingerprint = null,
        int? completedRound = null,
        string? workerResultLogReference = null,
        bool recordDuplicateSuppression = true,
        string? evidenceOwner = null,
        PlannerEvidenceStoreReference? storeReference = null,
        IReadOnlyList<string>? testNames = null, PlannerEvidenceIdentity? plannerIdentity = null, PlannerEvidencePayload? plannerEvidence = null,
        int? amendmentCriterionIndex = null, string? amendmentProposedText = null) =>
        CreateHumanInputRegistrar().Request(GetGoal(goalId), taskId, question, kind, isAutoDefaultable, isDismissible,
            isAnswerRequired, isExternallyBlocked, suggestedDefaultAnswer, resumeCommand, questionFingerprint,
            blockerFingerprint, completedRound, workerResultLogReference, recordDuplicateSuppression,
            evidenceOwner, storeReference, testNames, plannerIdentity, plannerEvidence, amendmentCriterionIndex, amendmentProposedText);

    internal HumanInputRequestRegistrar CreateHumanInputRegistrar() =>
        new(_humanInputRequestLock, _humanInputRequests, _clock,
            EnsureGoalCanResumeWork, HoldTaskForExistingHumanInput, ResetAnsweredHumanInputSuppressionStreaks,
            AppendDuplicateHumanInputSuppressed, RestoreTaskAfterSuppressedAnsweredInput,
            (g, t, k, message) => Append(g, t, k, message));

    private void RestoreTaskAfterSuppressedAnsweredInput(Goal goal, TaskId? taskId,
        HumanInputRequest request, int? completedRound, string? workerResultLogReference)
    {
        if (request.Kind == HumanWaitKind.PlannerBriefAmendment && taskId is not null)
        {
            HoldTaskForExistingHumanInput(goal, taskId, request.Kind);
            RestoreTaskAfterHumanInput(goal, goal.FindTask(taskId));
            RefreshGoalStatus(goal);
            return;
        }
        HumanInputSuppression.RestoreTaskAfterSuppressedAnsweredInput(_eventWriter, goal, taskId, request,
            completedRound, workerResultLogReference, (g, t, k, message) => Append(g, t, k, message));
        RefreshGoalStatus(goal);
    }

    private void AppendDuplicateHumanInputSuppressed(Goal goal, TaskId? taskId,
        HumanInputRequest request, bool answered, int? completedRound = null, string? workerResultLogReference = null) =>
        HumanInputSuppression.AppendDuplicateHumanInputSuppressed(goal, taskId, request, answered,
            (g, t, k, message) => Append(g, t, k, message), completedRound, workerResultLogReference);

    internal void HoldTaskForExistingHumanInput(Goal goal, TaskId? taskId, HumanWaitKind kind)
    {
        if (!HumanWaitPolicyDefaults.BlocksActiveWork(kind))
        {
            return;
        }

        if (taskId is not null)
        {
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, goal.FindTask(taskId).SetStatus(WorkTaskStatus.WaitingForHuman), TaskStatusTransitionRecorder.GoalLifecycleHoldTaskForExistingHumanInput);
        }

        GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.WaitingForHuman), GoalStatusTransitionRecorder.GoalLifecycleHoldTaskForExistingHumanInput);
    }

    private void ResetAnsweredHumanInputSuppressionStreaks(
        GoalId goalId, TaskId? taskId, HumanInputRequestId? exceptRequestId) =>
        HumanInputSuppression.ResetAnsweredStreaks(_humanInputRequests.Values, goalId, taskId, exceptRequestId);

    internal void ResetAnsweredHumanInputSuppressionStreaks(GoalId goalId, TaskId taskId)
    {
        lock (_humanInputRequestLock)
        {
            ResetAnsweredHumanInputSuppressionStreaks(goalId, taskId, exceptRequestId: null);
        }
    }

    /// <summary>Predicts a successful Operator answer using the current request state and selected retry option.</summary>
    public HumanInputAnswerOutcome PredictHumanInputAnswerOutcome(
        HumanInputRequestId requestId, bool reopen = false, bool routeDeveloper = false)
    {
        lock (_humanInputRequestLock)
        {
            var request = HumanInputSubmission.GetPendingRequest(_humanInputRequests, requestId);
            var goal = GetGoal(request.GoalId);
            var task = request.TaskId is { } taskId ? goal.FindTask(taskId) : null;
            var routedDeveloper = routeDeveloper ? HumanInputAnswerRouting.ValidateDeveloperRoute(goal, request, task,
                reopen, supersedeSiblings: true, _humanInputRequests.Values, EnsureGoalCanResumeWork) : null;
            if (reopen) HumanInputAnswerRouting.ValidateReopen(goal, request, task, EnsureGoalCanResumeWork);
            return HumanInputAnswerOutcomePredictor.Predict(goal, task, request, _humanInputRequests.Values,
                _clock.UtcNow, ShouldRequeueAnsweredTesterBlocker, GetRefusedUnstartedDispatch, reopen, routedDeveloper, EnsureGoalCanResumeWork);
        }
    }

    public void SubmitHumanInput(
        HumanInputRequestId requestId,
        string answer,
        IReadOnlyList<string>? gatedDeliverableIds = null,
        HumanInputAnswerOrigin origin = HumanInputAnswerOrigin.Operator,
        bool supersedeSiblings = true,
        PlannerBriefAmendmentDisposition? amendmentDisposition = null, OperatorScopeGrantBriefEdit? scopeGrantEdit = null,
        bool reopen = false)
        => SubmitHumanInputCore(requestId, answer, gatedDeliverableIds, origin, supersedeSiblings, isAutoDefaulted: false,
            amendmentDisposition: amendmentDisposition, scopeGrantEdit: scopeGrantEdit, reopen: reopen);

    internal HumanInputAnswerOutcome? SubmitHumanInputCore(
        HumanInputRequestId requestId,
        string answer,
        IReadOnlyList<string>? gatedDeliverableIds,
        HumanInputAnswerOrigin origin,
        bool supersedeSiblings,
        bool isAutoDefaulted, Func<int, bool>? hasCurrentSelectorlessGateReceipt = null,
        PlannerBriefAmendmentDisposition? amendmentDisposition = null, OperatorScopeGrantBriefEdit? scopeGrantEdit = null,
        bool reopen = false, bool routeDeveloper = false)
    {
        lock (_humanInputRequestLock)
        {
            var request = HumanInputSubmission.GetPendingRequest(_humanInputRequests, requestId);
            var goal = GetGoal(request.GoalId);
            var routedDeveloper = routeDeveloper
                ? HumanInputAnswerRouting.ValidateDeveloperRoute(goal, request,
                    request.TaskId is { } reviewerId ? goal.FindTask(reviewerId) : null, reopen, supersedeSiblings,
                    _humanInputRequests.Values, EnsureGoalCanResumeWork)
                : null;
            PlannerBriefAmendmentAnswer.ValidateDisposition(request, amendmentDisposition);
            if (!PlannerHumanInputAnswerAuthorization.IsAuthorized(request, goal, origin, supersedeSiblings, isAutoDefaulted, hasCurrentSelectorlessGateReceipt))
                throw new UnauthorizedAccessException("Typed Planner human-input evidence requires an authorized explicit Operator answer.");
            if (reopen)
                HumanInputAnswerRouting.ValidateReopen(goal, request, request.TaskId is { } taskId ? goal.FindTask(taskId) : null, EnsureGoalCanResumeWork);
            if (amendmentDisposition == PlannerBriefAmendmentDisposition.Accept)
                PlannerBriefAmendmentAnswer.Apply(this, goal, request, answer, origin, scopeGrantEdit);
            var answeredAt = _clock.UtcNow;
            if (HumanInputSubmission.TryCompleteGateEvidence(request, goal, answer, answeredAt,
                    gatedDeliverableIds, origin, supersedeSiblings, _eventWriter.AppendTimelineEvent, () => RefreshGoalStatus(goal)))
                return null;
            var transcription = OperatorAnswerTranscriptionRoute.ValidateTarget(goal, request,
                _humanInputRequests.Values, EnsureGoalCanResumeWork, origin, isAutoDefaulted);
            request.Complete(answer, answeredAt, gatedDeliverableIds, origin, briefVersion: goal.AuthoritativeBrief.Version,
                isAutoDefaulted: isAutoDefaulted, amendmentDisposition: amendmentDisposition);
            if (request.TaskId is not null)
                RecordRetryAdmissionRecoveryEvidence(goal, goal.FindTask(request.TaskId), request, answeredAt);
            var siblingCount = HumanInputSubmission.CompleteSiblings(
                _humanInputRequests.Values, request, answer, answeredAt,
                goal.AuthoritativeBrief.Version, supersedeSiblings, isAutoDefaulted);

            var retryTarget = routedDeveloper;
            TaskSpec? answeredTesterToRequeue = null;
            if (routedDeveloper is null && request.TaskId is not null && HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))
            {
                var task = goal.FindTask(request.TaskId);
                if (!HumanInputAnswerRouting.HasOpenBlockingRequest(goal, task, _humanInputRequests.Values))
                {
                    if (HumanInputAnswerRouting.RetainsRejectedPlannerFailure(task, request))
                    {
                        Append(goal, task.Id, ProgressKind.TaskNote,
                            "Planner answer recorded; the rejected Planner round remains failed and requires a planning retry.");
                    }
                    else if (HumanInputAnswerRouting.FailsHistoricalPlannerAnswer(goal, task, request))
                    {
                        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Failed), TaskStatusTransitionRecorder.GoalLifecycleSubmitHumanInputCoreSuppressionThreshold);
                        Append(goal, task.Id, ProgressKind.TaskFailed,
                            $"Historical Planner answer retained for brief v{request.PlannerIdentity!.BriefVersion}; retry planning against current brief v{goal.AuthoritativeBrief.Version}.");
                    }
                    else if (reopen)
                        retryTarget = task;
                    else if (ShouldRequeueAnsweredTesterBlocker(goal, task, request, answer))
                        answeredTesterToRequeue = task;
                    else
                        RestoreTaskAfterHumanInput(goal, task, request.IsCurrentForBrief(goal.AuthoritativeBrief.Version));
                }
            }

            if (retryTarget is null)
                RefreshGoalStatus(goal);

            var siblingReceipt = siblingCount == 0 ? string.Empty : $" Resolved {siblingCount} sibling duplicate request(s).";
            Append(goal, request.TaskId, ProgressKind.HumanInputReceived, answer + siblingReceipt);
            if (transcription is not null && OperatorAnswerTranscriptionRoute.TryAppend(transcription, request))
            {
                RecordEffectiveAcceptanceCriteriaCorrections(goal, transcription.Id, ProgressKind.TaskRetryFeedbackUpdated, answer.Trim());
                Append(goal, transcription.Id, ProgressKind.TaskRetryFeedbackUpdated, answer.Trim());
            }
            else if ((retryTarget ?? transcription) is { } target)
                ApplyTaskRetry(goal, target, answer.Trim(),
                    routedDeveloper is null ? RetryCause.ContractClarification : RetryCause.NewSourceFinding,
                    invalidateDownstream: true, retryRoundKind: null, authoritativeRetryFeedback: true);
            else if (answeredTesterToRequeue is not null)
                RequeueAnsweredTesterBlocker(goal, answeredTesterToRequeue, answer);

            return (routedDeveloper ?? transcription) is { } routed
                ? new(HumanInputAnswerEffect.RoutesOwningDeveloper, routed.Status) { RoutedTaskId = routed.Id } : null;
        }
    }

    public HumanInputAnswerRecord SupersedeHumanInput(
        GoalId goalId,
        HumanInputRequestId requestId,
        string replacementAnswer,
        HumanInputAnswerOrigin origin,
        PlannerBriefAmendmentDisposition? amendmentDisposition = null, OperatorScopeGrantBriefEdit? scopeGrantEdit = null)
    {
        lock (_humanInputRequestLock)
        {
            var goal = GetGoal(goalId);
            if (!_humanInputRequests.TryGetValue(requestId, out var request) || request.GoalId != goal.Id)
            {
                throw new KeyNotFoundException(
                    $"Human input request '{requestId}' was not found on goal '{goal.Id.Value}'.");
            }

            PlannerBriefAmendmentAnswer.ValidateDisposition(request, amendmentDisposition);
            var previousAnswer = request.AuthoritativeAnswer
                ?? throw new InvalidOperationException(
                    $"Human input request '{requestId}' has no answered clarification to supersede.");
            var matchingRequests = _humanInputRequests.Values
                .Where(candidate =>
                    candidate.GoalId == goal.Id &&
                    candidate.Id != request.Id &&
                    candidate.Kind == request.Kind &&
                    candidate.HasSameIdentity(request))
                .OrderBy(candidate => candidate.RequestedAt)
                .ThenBy(candidate => candidate.Id.Value, StringComparer.Ordinal)
                .ToArray();
            var allMatchingRequests = matchingRequests.Append(request).ToArray();
            var retractionTerms = allMatchingRequests
                .Select(candidate => candidate.DerivedBlockerEvidence)
                .Where(term => !string.IsNullOrWhiteSpace(term))
                .Select(term => NormalizeRetractionMatch(term!))
                .Where(term => term.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var resolvedStableIds = GetReviewFindingState(goal.Id)
                .Where(finding =>
                    finding.State == ReviewFindingState.Open &&
                    retractionTerms.Any(term =>
                    {
                        var description = NormalizeRetractionMatch(finding.Description);
                        return description.Equals(term, StringComparison.Ordinal);
                    }))
                .Select(finding => finding.StableId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(stableId => stableId, StringComparer.Ordinal)
                .ToArray();
            var thresholdAffectedTaskIds = allMatchingRequests
                .Where(candidate => candidate.SuppressionCount >= HumanInputSuppression.Threshold)
                .Where(candidate => candidate.TaskId is not null)
                .Select(candidate => candidate.TaskId!)
                .ToArray();
            if (amendmentDisposition == PlannerBriefAmendmentDisposition.Accept)
                PlannerBriefAmendmentAnswer.Apply(this, goal, request, replacementAnswer, origin, scopeGrantEdit);
            var supersededAt = _clock.UtcNow;
            var replacement = request.Supersede(
                replacementAnswer,
                supersededAt,
                origin,
                goal.AuthoritativeBrief.Version, amendmentDisposition);
            var resolvedRequests = matchingRequests.Where(candidate => !candidate.IsCompleted).ToArray();
            foreach (var related in resolvedRequests)
            {
                related.CompleteAsSuperseded(
                    replacement.Text,
                    supersededAt,
                    request.Id,
                    goal.AuthoritativeBrief.Version);
            }

            var affectedTasks = resolvedRequests
                .Where(candidate => candidate.TaskId is not null)
                .Select(candidate => candidate.TaskId!)
                .Concat(request.Amendment is not null && !request.AmendmentReplanRouted && request.TaskId is not null &&
                    goal.FindTask(request.TaskId).Status == WorkTaskStatus.WaitingForHuman &&
                    (goal.FindTask(request.TaskId).LatestRetryAt is not { } retryAt || request.RequestedAt >= retryAt)
                    ? [request.TaskId] : [])
                .Concat(thresholdAffectedTaskIds)
                .Distinct()
                .Select(goal.FindTask)
                .Where(task => task.Status is WorkTaskStatus.WaitingForHuman or WorkTaskStatus.Failed)
                .ToArray();
            foreach (var task in affectedTasks)
            {
                if (!_humanInputRequests.Values.Any(candidate =>
                        candidate.GoalId == goal.Id &&
                        candidate.TaskId == task.Id &&
                        !candidate.IsCompleted &&
                        candidate.IsCurrentForBrief(goal.AuthoritativeBrief.Version) && HumanWaitPolicyDefaults.BlocksActiveWork(candidate.Kind)))
                {
                    RestoreTaskAfterHumanInput(goal, task);
                }
            }

            RefreshGoalStatus(goal);
            var clearedBlockerCount = allMatchingRequests
                .Select(candidate => candidate.BlockerFingerprint)
                .Where(fingerprint => !string.IsNullOrWhiteSpace(fingerprint))
                .Distinct(StringComparer.Ordinal)
                .Count();
            var progressEvent = new ProgressEvent(
                goal.Id,
                request.TaskId,
                ProgressKind.HumanInputSuperseded,
                $"kind=human-input-superseded request={request.Id.Value} replacedAnswer={previousAnswer.Id} " +
                $"authoritativeAnswer={replacement.Id} clearedFindings={clearedBlockerCount} " +
                $"resolvedStableIds={(resolvedStableIds.Length == 0 ? "none" : string.Join(',', resolvedStableIds))} " +
                $"resolvedRequests={resolvedRequests.Length} unblockedTasks={affectedTasks.Length}",
                _clock.UtcNow,
                HumanInputSuperseded: new HumanInputSupersededPayload(resolvedStableIds));
            goal.Append(progressEvent);
            return replacement;
        }
    }

    private static string NormalizeRetractionMatch(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    public void MarkOperatorGateSatisfied(
        HumanInputRequestId requestId,
        string deliverableId,
        string evidence)
    {
        lock (_humanInputRequestLock)
        {
            if (!_humanInputRequests.TryGetValue(requestId, out var request))
            {
                throw new KeyNotFoundException($"Human input request '{requestId}' was not found.");
            }

            var satisfiedGate = request.MarkOperatorGateSatisfied(deliverableId, evidence, _clock.UtcNow);
            var goal = GetGoal(request.GoalId);
            Append(
                goal,
                request.TaskId,
                ProgressKind.OperatorGateSatisfied,
                $"Operator gate satisfied: source=clarification:{request.Id.Value}; deliverable={deliverableId.Trim()}; evidence={evidence.Trim()}",
                [satisfiedGate]);
        }
    }

    public void MarkOperatorGateSatisfied(
        GoalId goalId,
        string sourceRecordId,
        string deliverableId,
        string evidence)
    {
        var goal = GetGoal(goalId);
        var normalizedSource = string.IsNullOrWhiteSpace(sourceRecordId)
            ? throw new ArgumentException("Gate source record id cannot be empty.", nameof(sourceRecordId))
            : sourceRecordId.Trim();
        var normalizedDeliverable = string.IsNullOrWhiteSpace(deliverableId)
            ? throw new ArgumentException("Gate deliverable id cannot be empty.", nameof(deliverableId))
            : deliverableId.Trim();
        var normalizedEvidence = string.IsNullOrWhiteSpace(evidence)
            ? throw new ArgumentException("Gate satisfaction evidence cannot be empty.", nameof(evidence))
            : evidence.Trim();
        var matches = goal.Timeline
            .Where(evt => evt.Kind == ProgressKind.OperatorTaskNote)
            .SelectMany(evt => (evt.OperatorGates ?? []).Select(gate => (evt, gate)))
            .Where(item =>
                string.Equals(item.gate.SourceRecordId, normalizedSource, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.gate.DeliverableId, normalizedDeliverable, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length == 0)
        {
            throw new KeyNotFoundException(
                $"Operator task-note gate '{normalizedDeliverable}' from '{normalizedSource}' was not found on goal '{goal.Id.Value[..8]}'.");
        }

        var alreadySatisfied = goal.Timeline
            .Where(evt => evt.Kind == ProgressKind.OperatorGateSatisfied)
            .SelectMany(evt => evt.OperatorGates ?? [])
            .Any(gate =>
                !gate.IsActive &&
                string.Equals(gate.SourceRecordId, normalizedSource, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(gate.DeliverableId, normalizedDeliverable, StringComparison.OrdinalIgnoreCase));
        if (alreadySatisfied)
        {
            throw new InvalidOperationException(
                $"Operator task-note gate '{normalizedDeliverable}' from '{normalizedSource}' is already satisfied.");
        }

        var satisfiedAt = _clock.UtcNow;
        var satisfiedGate = matches[0].gate with
        {
            SatisfiedAt = satisfiedAt,
            SatisfactionEvidence = normalizedEvidence
        };
        Append(
            goal,
            matches[0].evt.TaskId,
            ProgressKind.OperatorGateSatisfied,
            $"Operator gate satisfied: source={normalizedSource}; deliverable={normalizedDeliverable}; evidence={normalizedEvidence}",
            [satisfiedGate],
            satisfiedAt);
    }

    private void RestoreTaskAfterHumanInput(Goal goal, TaskSpec task, bool allowPlannerArtifactPromotion = false)
    {
        if (RouteAnsweredPlannerBriefAmendment(goal, task, out var amendmentPending) || amendmentPending) return;
        if (PlannerRoundRecovery.TryRequeueAfterAnswer(goal, task, _eventWriter, _clock, out var premiseInvalidPlanner))
            return;

        if (!premiseInvalidPlanner &&
            TryCompleteTaskWithPassingVerification(goal, task, "Task completed after required human input was answered.",
                allowPlannerArtifactPromotion))
        {
            return;
        }

        var refusedDispatch = GetRefusedUnstartedDispatch(task);
        var restoredStatus = HumanInputAnswerRouting.GetRestoreStatus(task, refusedDispatch);
        if (restoredStatus == WorkTaskStatus.Assigned) ClearStaleVerificationForAnsweredRestore(task);
        if (task.Status == restoredStatus)
        {
            return;
        }

        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(restoredStatus), TaskStatusTransitionRecorder.GoalLifecycleRestoreTaskAfterHumanInput);
        var message = refusedDispatch is not null
            ? $"Human input resolved; returned task to Assigned for redispatch; abandoned unstarted dispatch {refusedDispatch.LinkedDispatchAt:O} whose start retry admission refused."
            : $"Human input resolved; restored task status to {restoredStatus}.";
        Append(goal, task.Id, ProgressKind.TaskUpdated, message);
    }

    private bool RouteAnsweredPlannerBriefAmendment(Goal goal, TaskSpec task, out bool pending)
    {
        var decision = PlannerBriefAmendmentRouting.Evaluate(goal, task, _humanInputRequests.Values);
        pending = decision is { Replan: false };
        if (decision is not { Replan: true }) return false;
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Failed), TaskStatusTransitionRecorder.GoalLifecycleReplanBriefAmendment);
        RetryTaskCore(goal.Id, task.Id, decision.RetryMessage(goal), RetryCause.ContractClarification,
            invalidateDownstream: true, retryRoundKind: null, authoritativeRetryFeedback: true);
        decision.Request.MarkAmendmentReplanRouted();
        return true;
    }

    public PlannerBriefAmendmentRevisionPendingHold? GetPlannerBriefAmendmentRevisionPending(GoalId goalId)
    {
        lock (_humanInputRequestLock)
            return PlannerBriefAmendmentRouting.GetPendingHold(GetGoal(goalId), _humanInputRequests.Values);
    }

    public void DismissHumanInput(HumanInputRequestId requestId)
    {
        if (!_humanInputRequests.TryGetValue(requestId, out var request))
        {
            throw new KeyNotFoundException($"Human input request '{requestId}' was not found.");
        }

        if (request.IsCompleted)
        {
            throw new InvalidOperationException($"Human input request '{requestId}' has already been answered.");
        }

        if (!request.IsDismissible)
        {
            throw new InvalidOperationException($"Human input request '{requestId}' is not dismissible.");
        }

        var goal = GetGoal(request.GoalId);
        request.Dismiss(_clock.UtcNow);

        if (!IsReopenProtectedGoalStatus(goal.LifecycleStatus))
        {
            if (request.TaskId is not null)
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, goal.FindTask(request.TaskId).SetStatus(WorkTaskStatus.Running), TaskStatusTransitionRecorder.GoalLifecycleDismissHumanInput);
            RefreshGoalStatus(goal);
        }
        Append(goal, request.TaskId, ProgressKind.HumanInputReceived, $"Dismissed human wait {request.Id.Value[..8]}.");
    }

    public int SweepParkedGoalHumanWaits() => SweepParkedGoalHumanWaits(null);

    private int SweepParkedGoalHumanWaits(GoalId? onlyGoalId)
    {
        var resolved = 0;
        foreach (var goal in _goals.Values.Where(goal => onlyGoalId is null || goal.Id == onlyGoalId))
        {
            var parkResolution = ResolveParkResolution(goal);
            if (parkResolution is null)
            {
                continue;
            }

            if (goal.Status != GoalStatus.Parked)
            {
                GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(GoalStatus.Parked), GoalStatusTransitionRecorder.GoalLifecycleSweepParkedGoalHumanWaits);
                Append(goal, null, ProgressKind.GoalPolicyDecision, parkResolution);
            }

            resolved += CompleteOpenHumanInputRequestsForGoal(goal.Id, parkResolution);
        }

        return resolved;
    }

    public int SweepTerminalPlannerEvidenceWaits()
    {
        lock (_humanInputRequestLock)
            return PlannerEvidenceWaitRetirement.Retire(_humanInputRequests.Values,
                id => _goals.GetValueOrDefault(id), _clock.UtcNow, AppendHumanWaitReceipt);
    }

    private void AppendHumanWaitReceipt(Goal goal, TaskId? taskId, string message) =>
        Append(goal, taskId, ProgressKind.HumanInputReceived, message);

    public IReadOnlyList<HumanWaitPolicyResult> SweepStaleHumanWaits(TimeSpan specClarificationStaleAfter)
    {
        var resolved = new List<HumanWaitPolicyResult>();
        foreach (var request in _humanInputRequests.Values
            .Where(request => !request.IsCompleted)
            .OrderBy(request => request.RequestedAt)
            .ToList())
        {
            var age = _clock.UtcNow - request.CreatedAt;
            if (!HumanWaitPolicyDefaults.IsSpecClarificationClass(request.Kind) || age < specClarificationStaleAfter)
            {
                continue;
            }
            // Brief amendments change acceptance criteria and must never be auto-defaulted.
            if (request.IsAutoDefaultable && request.Kind != HumanWaitKind.PlannerBriefAmendment && !string.IsNullOrWhiteSpace(request.SuggestedDefaultAnswer))
            {
                SubmitHumanInputCore(request.Id, request.SuggestedDefaultAnswer, null,
                    HumanInputAnswerOrigin.Operator, supersedeSiblings: true, isAutoDefaulted: true);
                resolved.Add(new HumanWaitPolicyResult(request.Id, request.GoalId, request.TaskId, request.Kind, HumanWaitPolicyResolution.Defaulted));
                continue;
            }

            if (!request.IsAnswerRequired && request.IsDismissible)
            {
                DismissHumanInput(request.Id);
                resolved.Add(new HumanWaitPolicyResult(request.Id, request.GoalId, request.TaskId, request.Kind, HumanWaitPolicyResolution.Dismissed));
            }
        }

        return resolved;
    }

    private void DismissOpenDismissibleHumanInputForTerminalGoal(Goal goal, GoalStatus outcome) =>
        TerminalHumanInputCleanup.Run(this, goal, outcome, AppendHumanWaitReceipt);

    private int CompleteOpenHumanInputRequestsForGoal(GoalId goalId, string resolution)
    {
        var goal = GetGoal(goalId);
        var completed = 0;
        foreach (var request in _humanInputRequests.Values
            .Where(request =>
                request.GoalId == goalId &&
                !request.IsCompleted &&
                HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))
            .OrderBy(request => request.RequestedAt)
            .ToList())
        {
            request.Complete(resolution, _clock.UtcNow, briefVersion: goal.AuthoritativeBrief.Version);
            completed++;
            Append(goal, request.TaskId, ProgressKind.HumanInputReceived, resolution);
        }

        RestoreTasksAfterResolvedHumanInput(goal);
        return completed;
    }

    private void RestoreTasksAfterResolvedHumanInput(Goal goal)
    {
        foreach (var task in goal.Tasks.Where(task =>
                     task.Status == WorkTaskStatus.WaitingForHuman &&
                     !_humanInputRequests.Values.Any(request =>
                         request.GoalId == goal.Id &&
                         request.TaskId == task.Id &&
                         !request.IsCompleted &&
                         HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))))
        {
            RestoreTaskAfterHumanInput(goal, task);
        }
    }

    private static bool HasHumanInputResolvedAfterLatestParkDecision(Goal goal)
    {
        DateTimeOffset? latestParkDecisionAt = null;
        DateTimeOffset? latestHumanInputReceivedAt = null;
        foreach (var evt in goal.Timeline)
        {
            if (evt.Kind == ProgressKind.GoalPolicyDecision && GoalParkResolution.IsParkResolution(evt.Message))
                latestParkDecisionAt = evt.OccurredAt;
            else if (evt.Kind == ProgressKind.HumanInputReceived && !GoalParkResolution.IsParkResolution(evt.Message))
                latestHumanInputReceivedAt = evt.OccurredAt;
        }

        return latestParkDecisionAt is not null && latestHumanInputReceivedAt > latestParkDecisionAt;
    }

    private string? ResolveParkResolution(Goal goal) => goal.Status switch
    {
        GoalStatus.Parked => goal.Timeline.LastOrDefault(evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision && GoalParkResolution.IsParkResolution(evt.Message))
            ?.Message ?? GoalParkResolution.Fallback,
        GoalStatus.WaitingForHuman => _humanInputRequests.Values
            .Where(request => request.GoalId == goal.Id && !request.IsCompleted)
            .OrderByDescending(request => request.RequestedAt)
            .Select(request => request.Question)
            .FirstOrDefault(GoalParkResolution.IsParkResolution),
        _ => null
    };

    public Goal GetGoal(GoalId goalId)
    {
        return _goals.TryGetValue(goalId, out var goal)
            ? goal
            : throw new KeyNotFoundException($"Goal '{goalId}' was not found.");
    }

    public Goal? FindGoalBySourceBacklogItemId(string backlogItemId) =>
        GoalSourceBacklogLookup.Find(_goals.Values, backlogItemId);

    public IReadOnlyList<ProgressEvent> GetTimeline(GoalId goalId) => GetGoal(goalId).Timeline;

    public GoalPriority SetGoalPriority(GoalId goalId, GoalPriority priority, string actor, string rationale)
    {
        var goal = GetGoal(goalId);
        var previous = goal.Priority;
        GoalEffectivePriorityIndex.SetOwnPriority(_goals.Values, goal, priority);
        Append(goal, null, ProgressKind.GoalPolicyDecision,
            $"Goal priority set: previous={GoalPriorities.Format(previous)} new={GoalPriorities.Format(priority)} actor={actor} reason={(string.IsNullOrEmpty(rationale) ? "(no reason given)" : rationale)}");
        return previous;
    }

    public void RecordGoalDeliveredForReview(GoalId goalId, GoalDeliveredForReview delivery) =>
        GetGoal(goalId).RecordDeliveredForReview(delivery, _eventWriter.AppendTimelineEvent);

    public void RecordRemovalReferenceCensus(GoalId goalId, string renderedCensus) =>
        Append(GetGoal(goalId), null, ProgressKind.RemovalReferenceCensusRecorded,
            RemovalReferenceCensusBriefSection.StoredPrefix + "\n" + renderedCensus);

    public void DeclareGoalRepositories(GoalId goalId, GoalRepositoryDeclaration declaration) =>
        GetGoal(goalId).DeclareRepositories(declaration);

    public void RecordGoalPolicyDecision(GoalId goalId, string message) =>
        RecordGoalPolicyDecision(goalId, message, null);

    public void RecordGoalPolicyDecision(GoalId goalId, string message, ConductorTickOutcomePayload? tickOutcome)
    {
        var goal = GetGoal(goalId);
        Append(goal, null, ProgressKind.GoalPolicyDecision, message, tickOutcome: tickOutcome);
    }

    public GoalHoldObservation ObserveGoalHold(
        GoalId goalId,
        string state,
        string blocker,
        DateTimeOffset observedAt,
        TimeSpan stallThreshold,
        string? stableIdentity = null) =>
        GetGoal(goalId).ObserveHold(state, blocker, observedAt, stallThreshold, stableIdentity);

    public bool ClearGoalHold(GoalId goalId) => GetGoal(goalId).ClearHold();

    public void SetGoalSourceBacklogItemId(GoalId goalId, string backlogItemId)
    {
        GetGoal(goalId).SetSourceBacklogItemId(backlogItemId);
    }

    public void SetGoalSourceBacklogItemLink(
        GoalId goalId,
        string backlogItemId,
        SourceBacklogCoverage coverage)
    {
        GetGoal(goalId).SetSourceBacklogItemLink(backlogItemId, coverage);
    }

    public void SetGoalRefinedSpec(GoalId goalId, RefinedSpec spec)
    {
        GetGoal(goalId).SetRefinedSpec(spec, _clock.UtcNow);
    }

    public CriterionEvidenceObligation MapCriterionEvidenceOwner(
        GoalId goalId,
        int criterionIndex,
        int criterionVersion,
        CriterionEvidenceOwner owner,
        string actor,
        string? requiredScope = null,
        string? findingStableId = null,
        string? expectedCandidateSha = null) =>
        GetGoal(goalId).MapCriterionEvidenceOwner(
            criterionIndex,
            criterionVersion,
            owner,
            actor,
            _clock.UtcNow,
            requiredScope,
            findingStableId,
            expectedCandidateSha);

    public CriterionEvidenceObligation RecordCriterionEvidence(
        GoalId goalId,
        string obligationId,
        CriterionEvidenceOwner owner,
        string candidateSha,
        string receiptId,
        string scope,
        bool passed,
        string detail,
        CriterionPostLandingObservation? observation = null,
        string? actor = null, OperatorActorKind? observationActorKind = null) =>
        GetGoal(goalId).RecordCriterionEvidence(
            obligationId, owner, candidateSha, receiptId, scope, passed, detail, _clock.UtcNow, observation, actor, observationActorKind);

    public void BindPostLandingPublication(GoalId goalId, GoalPromotionFact publication) =>
        GetGoal(goalId).BindPostLandingPublication(publication);

    public CriterionEvidenceObligation RephaseCriterionEvidenceObligation(
        GoalId goalId, string obligationId, CriterionObservationScope? scope, string actor, string reason) =>
        GetGoal(goalId).RephaseCriterionEvidenceObligation(obligationId, scope, actor, reason, _clock.UtcNow);

    public CriterionEvidenceObligation RepairMalformedCriterionEvidenceObligation(
        GoalId goalId,
        string malformedObligationId,
        int criterionIndex,
        int criterionVersion,
        CriterionEvidenceOwner owner,
        string actor,
        string reason,
        string? requiredScope = null,
        string? findingStableId = null,
        string? expectedCandidateSha = null) =>
        GetGoal(goalId).RepairMalformedCriterionEvidenceObligation(
            malformedObligationId, criterionIndex, criterionVersion, owner, actor, reason, _clock.UtcNow,
            requiredScope, findingStableId, expectedCandidateSha);

    public RefinedSpecVersion RecordGoalRefinement(GoalId goalId, RefinedSpec spec)
    {
        return GetGoal(goalId).RecordRefinedSpec(spec, _clock.UtcNow);
    }

    public void RecordGoalClarificationRound(GoalId goalId)
    {
        GetGoal(goalId).RecordClarificationRound();
    }

    public void SetGoalDependency(GoalId dependentId, GoalId dependencyId)
    {
        if (dependentId == dependencyId)
            throw new InvalidOperationException($"Goal '{dependentId.Value[..8]}' cannot depend on itself.");

        var dependent = GetGoal(dependentId);
        GetGoal(dependencyId); // validate exists

        // Cycle detection: would adding dependent → dependency create a cycle?
        // A cycle exists if dependencyId can reach dependentId through existing edges.
        if (WouldCreateCycle(dependentId, dependencyId))
            throw new InvalidOperationException(
                $"Adding dependency {dependentId.Value[..8]} → {dependencyId.Value[..8]} would create a cycle.");

        dependent.AddDependency(dependencyId);
    }

    public void RemoveGoalDependency(GoalId dependentId, GoalId dependencyId)
    {
        var dependent = GetGoal(dependentId);
        if (!TryGetKnownDependencyGoalStatus(dependencyId, out _)) GetGoal(dependencyId);
        if (!dependent.RemoveDependency(dependencyId))
            throw new InvalidOperationException(
                $"Goal '{dependentId.Value[..8]}' does not depend on '{dependencyId.Value[..8]}'.");
    }

    public void ClearGoalDependencies(GoalId dependentId)
    {
        var dependent = GetGoal(dependentId);
        if (dependent.ClearDependencies() == 0)
            throw new InvalidOperationException($"Goal '{dependentId.Value[..8]}' has no dependencies to clear.");
    }

    private bool WouldCreateCycle(GoalId dependentId, GoalId newDependencyId)
    {
        // DFS from newDependencyId following DependsOn edges; if we reach dependentId, it's a cycle.
        var visited = new HashSet<GoalId>();
        var stack = new Stack<GoalId>();
        stack.Push(newDependencyId);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == dependentId)
                return true;
            if (!visited.Add(current))
                continue;
            if (!_goals.TryGetValue(current, out var currentGoal))
                continue;
            foreach (var dep in currentGoal.DependsOn)
                stack.Push(dep);
        }

        return false;
    }

    public IReadOnlyList<HumanInputRequest> GetPendingHumanInput(GoalId goalId)
    {
        return _humanInputRequests.Values
            .Where(request => request.GoalId == goalId && !request.IsCompleted &&
                request.IsCurrentForBrief(GetGoal(goalId).AuthoritativeBrief.Version))
            .OrderBy(request => request.RequestedAt)
            .ToList();
    }

    public IReadOnlyList<HumanInputRequest> GetPendingBlockingHumanInput(GoalId goalId)
    {
        return GetPendingHumanInput(goalId)
            .Where(request => HumanWaitPolicyDefaults.BlocksActiveWork(request.Kind))
            .ToList();
    }

    public HumanInputRequestCounts GetHumanInputRequestCounts(GoalId goalId, TaskId? taskId)
    {
        var requests = _humanInputRequests.Values
            .Where(request => request.GoalId == goalId && request.TaskId == taskId)
            .ToList();
        return new HumanInputRequestCounts(requests.Count, requests.Count(request => !request.IsCompleted));
    }

    public GoalMonitor BuildMonitor(GoalId goalId) =>
        KernelGoalMonitoring.BuildMonitor(this, GetGoal(goalId), BuildTaskVerificationGate);

    public GoalNextActions BuildNextActions(GoalId goalId)
    {
        var goal = GetGoal(goalId);
        return KernelGoalMonitoring.BuildNextActions(this, goal, _clock, IsTerminalGoalStatus(goal.Status), BuildTaskVerificationGate);
    }

    private static string BuildDirtyDispatchRecoveryMessage(DirtyDispatchRecovery recovery) =>
        KernelGoalMonitoring.BuildDirtyDispatchRecoveryMessage(recovery);
}

public static class PlannerEvidenceOwnerMismatchHistory
{
    public static bool RecordObservation(
        AgentOrchestratorKernel kernel, GoalId goalId, PlannerOperatorEvidenceDiscrepancy discrepancy, string message)
    {
        var goal = kernel.GetGoal(goalId);
        var plannerId = new TaskId(discrepancy.Source.RequestingTaskId);
        lock (kernel.PlannerEvidenceRequestLock)
        {
            if (ContainsNote(goal, discrepancy, repeated: false))
            {
                if (ContainsNote(goal, discrepancy, repeated: true))
                    return false;
                kernel.RecordTaskNote(goalId, plannerId, CreateNote(discrepancy, repeated: true), CriteriaCorrectionSource.Escalation);
                return true;
            }

            // Both mutations are captured by the same goal snapshot. Rejected retries
            // leave the identity available to a later conductor tick.
            kernel.RetryTaskAutomatically(goalId, plannerId, message, RetryCause.CriterionEvidenceOwnerMismatch);
            kernel.RecordTaskNote(goalId, plannerId, CreateNote(discrepancy, repeated: false), CriteriaCorrectionSource.Escalation);
            return true;
        }
    }

    private static bool ContainsNote(
        Goal goal, PlannerOperatorEvidenceDiscrepancy discrepancy, bool repeated)
    {
        var plannerId = new TaskId(discrepancy.Source.RequestingTaskId);
        var note = CreateNote(discrepancy, repeated);
        return goal.Timeline.Any(item =>
            item.TaskId == plannerId && item.Kind == ProgressKind.TaskNote && item.Message == note);
    }

    private static string CreateNote(PlannerOperatorEvidenceDiscrepancy discrepancy, bool repeated) =>
        $"planner-evidence-owner-mismatch-{(repeated ? "repeat" : "routed")} " +
        $"source={discrepancy.Source.StableId} version=v{discrepancy.CriterionVersion}";

    internal static bool HasRepeated(Goal goal, PlannerOperatorEvidenceDiscrepancy discrepancy) =>
        ContainsNote(goal, discrepancy, repeated: true);
}

internal static class PlannerEvidenceWaitWithdrawal
{
    internal static bool Reconcile(
        AgentOrchestratorKernel kernel, Goal goal, TaskSpec planner, IClock clock, IGoalLifecycleEventWriter eventWriter)
    {
        if (!PlannerEvidenceCompletion.TryGetCurrentAcceptedBatch(goal, planner, out var batch, out var brief, out var acceptedAt) ||
            batch is not { IsMalformed: false } || brief is null)
            return false;

        var acceptedStart = planner.LastDispatch?.DispatchedAt ?? acceptedAt;
        var pending = kernel.HumanInputRequests.Where(request =>
            request.GoalId == goal.Id && request.TaskId == planner.Id && !request.IsCompleted &&
            request.Kind == HumanWaitKind.ProspectiveAcceptanceEvidence &&
            string.Equals(request.EvidenceOwner, "operator", StringComparison.OrdinalIgnoreCase) &&
            request.PlannerIdentity is { } identity && identity.GoalId == goal.Id.Value &&
            identity.RequestingTaskId == planner.Id.Value && identity.BriefVersion == brief &&
            request.RequestedAt < acceptedStart).ToArray();
        if (pending.Length == 0)
            return false;

        var dispatches = planner.DispatchHistory.Where(dispatch =>
            dispatch.BriefSnapshot is not null && dispatch.BriefVersion == brief && dispatch.DispatchedAt < acceptedStart)
            .OrderBy(dispatch => dispatch.DispatchedAt).ToArray();
        if (dispatches.Length == 0)
            return false;

        var previousEvidence = planner.VerificationHistory.Where(verification =>
            verification is { Succeeded: true, CompletionVerdictVerifiedSuccess: true, PlannerEvidenceBatch.IsMalformed: false })
            .ToLookup(verification => verification.DispatchAttemptAt);
        var retained = batch.Directives.Where(directive => directive.PlannerEvidence is not null)
            .ToLookup(directive => (directive.PlannerEvidence!.CriterionIndex, directive.PlannerEvidence!.EvidenceKey));
        var acceptedCriterionVersion = goal.RefinedSpecVersions.LastOrDefault(version => version.RecordedAt <= acceptedStart)?.Version;
        var changed = false;
        foreach (var request in pending)
        {
            var identity = request.PlannerIdentity!;
            var key = (identity.CriterionIndex, identity.EvidenceKey);
            var replacement = retained[key].FirstOrDefault();
            var origin = dispatches.LastOrDefault(dispatch => dispatch.DispatchedAt <= request.RequestedAt);
            if (origin is null || !previousEvidence[origin.DispatchedAt].Any(verification =>
                    verification.PlannerEvidenceBatch!.Directives.Any(directive =>
                        directive.Kind == request.Kind && request.PlannerEvidence?.SemanticallyEquals(directive.PlannerEvidence) == true)))
                continue;

            // The stored source identity binds the brief. The originating and accepted
            // dispatch timestamps bind their respective criterion versions.
            var originVersion = goal.RefinedSpecVersions.LastOrDefault(version => version.RecordedAt <= origin.DispatchedAt)?.Version;
            if (replacement is not null &&
                (originVersion is null || acceptedCriterionVersion is null || originVersion == acceptedCriterionVersion))
                continue;

            var reason = $"withdrawn by accepted Planner re-plan task={planner.Id.Value} accepted={acceptedAt:O}: " +
                $"source={identity.StableId} criterion={identity.CriterionIndex} key={identity.EvidenceKey} " +
                "omitted from the accepted batch";
            var now = clock.UtcNow;
            request.CompleteAsBriefSuperseded(brief.Value, reason, now);
            var progress = new ProgressEvent(goal.Id, planner.Id, ProgressKind.HumanInputSuperseded,
                $"request={request.Id.Value} {reason}", now, HumanInputSuperseded: new HumanInputSupersededPayload([]));
            goal.Append(progress);
            changed = true;

            if (replacement is not null)
            {
                // A reused source key on a new criterion version still needs its own wait.
                kernel.RequestHumanInputDeduplicated(goal.Id, planner.Id, replacement.Question, kind: replacement.Kind,
                    questionFingerprint: replacement.QuestionFingerprint, blockerFingerprint: replacement.BlockerFingerprint,
                    recordDuplicateSuppression: false, evidenceOwner: replacement.EvidenceOwner,
                    storeReference: replacement.StoreReference, testNames: replacement.TestNames,
                    plannerIdentity: identity, plannerEvidence: replacement.PlannerEvidence);
            }
        }
        return changed;
    }
}
