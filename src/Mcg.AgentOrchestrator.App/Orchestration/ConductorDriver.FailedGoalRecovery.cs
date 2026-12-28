using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal ProviderHoldFailedGoalRedispatch? ProviderHoldRedispatch { get; set; }
    internal ProviderSignInFailover? SignInFailover { get; set; }
    internal Func<Goal, string?>? RecoveryCandidateRevision { get; set; }
    internal Func<string, AcceptanceTestSourceResolver.Request> FindingFailureSources { get; set; } = root => new(root);
    internal string? ReadRecoveryCandidateRevision(Goal goal) => ConductorTickStepLedger.MeasureWithinWalk("walk-candidate-revision",
        () => RecoveryCandidateRevision is { } read ? read(goal) : _getPreReviewEvidenceContext(goal).CandidateSha);
    internal Func<Goal, FailedGoalRecoveryDecision, string?, AttributedFailureRouteDecision>? InconclusiveRedRoute { get; set; }

    private ConductorAdvanceResult ExecuteFailedGoalRecovery(
        Goal goal,
        string goalPrefix,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState state)
    {
        var facts = ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-facts", () => BuildFailedGoalRecoveryFacts(goal, policy, state));
        var decision = ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-facts", () => FailedGoalRecoveryPolicy.Evaluate(facts));
        if (decision.Action != FailedGoalRecoveryAction.ReconcileExitedDispatch &&
            Application.InventoryAssignedDispatchAgents.FailedGoalHold(goal, state) is { } inventoryHold)
            return MakeResult(goal.Id.Value, goalPrefix, policy, inventoryHold);
        IReadOnlyList<FailedGoalPendingNote> pendingNotes = [];
        FailedGoalFindingObservation? reviewContractObservation = null;
        FailedGoalFindingObservation? verifyingFindingObservation = null;
        var reviewContractObservationCompleted = false;
        var verifyingFindingObservationCompleted = false;
        while (decision.Action is FailedGoalRecoveryAction.ObserveReviewContract or
               FailedGoalRecoveryAction.ObserveVerifyingFinding)
        {
            FailedGoalFindingObservation observation;
            bool hasObservation;
            if (decision.Action == FailedGoalRecoveryAction.ObserveReviewContract)
            {
                if (reviewContractObservationCompleted)
                    throw new InvalidOperationException("Review-contract observation repeated after it was fulfilled.");
                hasObservation = TryObserveReviewContractRecovery(goal, out observation);
                reviewContractObservationCompleted = true;
                reviewContractObservation = hasObservation ? observation : null;
            }
            else
            {
                if (verifyingFindingObservationCompleted)
                    throw new InvalidOperationException("Verifying-finding observation repeated after it was fulfilled.");
                observation = ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-evidence-attempt", () => FindingBaselineAttemptObservation.Read(this, goal, policy))!;
                hasObservation = observation is not null;
                if (!hasObservation)
                {
                    var landingFileScopes = _getLandingFileScopes(goal);
                    FailedGoalFindingObservation observed = FailedGoalFindingObservation.None;
                    hasObservation = ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-observe-finding", () =>
                        FindingEvidenceContinuationCoordinator.TryObserveFindingEvidenceContinuation(this, goal, policy, out observed) ||
                        TryObserveVerifyingFindingRecovery(goal, policy, landingFileScopes, out observed));
                    observation = observed;
                }
                verifyingFindingObservationCompleted = true;
                verifyingFindingObservation = hasObservation ? observation : null;
            }
            if (hasObservation && !observation.PendingNotes.IsDefaultOrEmpty)
                pendingNotes = pendingNotes.Concat(observation.PendingNotes).ToArray();
            goal = GetCurrentGoal(goal);
            state = GoalLifecycle.ResolveState(goal, GetFacts(goal));
            if (state != GoalLifecycleState.Failed)
            {
                ApplyPendingFailedGoalNotes(goal, pendingNotes);
                const string observationHeldReason = "Failed-goal observation changed lifecycle authority; recovery will be re-observed on the next tick (stale-recovery-facts).";
                return MakeResult(goal.Id.Value, goalPrefix, policy,
                    new ConductorAdvanceOutcome.Held(state, observationHeldReason)
                    { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, observationHeldReason) });
            }
            facts = ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-facts", () => BuildFailedGoalRecoveryFacts(goal, policy, state));
            if (reviewContractObservationCompleted)
                facts = facts.WithReviewContractObservation(reviewContractObservation);
            if (verifyingFindingObservationCompleted)
                facts = facts.WithVerifyingFindingObservation(verifyingFindingObservation);
            decision = FailedGoalRecoveryPolicy.Evaluate(facts);
        }
        if (TryHoldWorkerBuildEvidence(goal, goalPrefix, policy, state, decision, pendingNotes) is { } buildHold)
            return buildHold;
        if (decision.Action is (FailedGoalRecoveryAction.CriterionRetry or FailedGoalRecoveryAction.Escalate) &&
            TryRecoverFailedWorkerBuildCheck(goal, goalPrefix, policy, state, decision, pendingNotes) is { } buildRecovery)
            return buildRecovery;
        if ((InconclusiveRedRoute ?? InconclusiveTesterRedRoute.Decide)(goal, decision, ReadRecoveryCandidateRevision(goal)) is { IsRoute: true } inconclusiveRoute)
        { ApplyPendingFailedGoalNotes(goal, pendingNotes); return RouteAttributedFailure(goal, goalPrefix, policy, inconclusiveRoute); }
        if (decision.Action is FailedGoalRecoveryAction.ReconcileExitedDispatch or
            FailedGoalRecoveryAction.RetryTransient or
            FailedGoalRecoveryAction.RetryStale or
            FailedGoalRecoveryAction.CriterionRetry or
            FailedGoalRecoveryAction.FindingRetry)
            _beforeFailedGoalRecoveryEffect?.Invoke(goal, decision);
        if (decision.Action == FailedGoalRecoveryAction.ReconcileExitedDispatch)
            return ReconcileFailedGoalExitedDispatches(goal, goalPrefix, policy, state, facts, decision);
        if (decision.Action == FailedGoalRecoveryAction.RerunTimedOutSelections) return ExecuteTimedOutSelectionRerun(goal, goalPrefix, policy, state, decision, pendingNotes);
        if (decision.Action == FailedGoalRecoveryAction.Hold)
        {
            ApplyPendingFailedGoalNotes(goal, pendingNotes);
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(state, decision.Reason)
                { Owner = decision.HoldOwner, Decision = FailedGoalRecoveryDecisionRecords.FromPolicy(decision) });
        }
        if (decision.Action == FailedGoalRecoveryAction.Escalate &&
            IsFailedGoalRecoveryContextCurrent(goal, policy, state, decision, out _) &&
            ((SignInFailover ?? ProviderSignInFailover.ForWorkspace(_cohortKernel, _cohortWorkspace))?.TryFailover(goal, decision, _retryTask) == true ||
             (ProviderHoldRedispatch ?? ProviderHoldFailedGoalRedispatch.ForWorkspace(_cohortKernel, _cohortWorkspace, policy))?.TryRedispatch(goal, facts, _retryTask) == true))
        {
            ApplyPendingFailedGoalNotes(goal, pendingNotes);
            return ExecuteDispatchAndStart(GetCurrentGoal(goal), goalPrefix, policy, GoalLifecycleState.WorkspaceReady);
        }
        if (decision.Action == FailedGoalRecoveryAction.Escalate)
        {
            if (TryResumeTimedOutSelectionRerun(goal, goalPrefix, policy, state, facts, decision, pendingNotes) is { } resumed)
                return resumed;
            ApplyPendingFailedGoalNotes(goal, pendingNotes);
            if (decision.DiscriminatingEvidence == "failed-terminal-fallthrough" && goal.Tasks.LastOrDefault(task => task.RequiredRole == AgentRole.Tester && task.Status == WorkTaskStatus.Failed) is { } tester &&
                _getPreReviewEvidenceContext(goal).CandidateSha is { } candidate)
            {
                if (AttributedFailureDeveloperRoute.Decide(goal, AttributedFailureDeveloperRoute.ReadTesterReceipt(goal, tester, candidate), candidate) is { IsRoute: true } route)
                    return RouteAttributedFailure(goal, goalPrefix, policy, route);
                if (_executionDirectory is { } root)
                {
                    var worktree = GoalWorktrees.WorktreePath(root, goal.Id);
                    (goal, var recovery) = FailedTesterOutOfDiffRedRecovery.DecideWithRerun(goal, tester, candidate, worktree, root,
                        _getLandingFileScopes, OutOfDiffRerun, policy, GetCurrentGoal);
                    if (recovery is FailedTesterOutOfDiffRedDecision.Route routed)
                        return RouteAttributedFailure(goal, goalPrefix, policy, routed.Decision);
                    if (FailedTesterOutOfDiffRedRecovery.TryApplyRecoveryHold(recovery, _conductorTickKernel ?? _cohortKernel,
                        goal, tester.Id, worktree, state, _utcNow, GetFacts) is { } held)
                        return MakeResult(goal.Id.Value, goalPrefix, policy, held);
                }
            }
            return EscalateFailedGoalRecovery(goal, goalPrefix, policy, state, decision,
                verifyingFindingObservation?.BatchClosure, decision.Reason == facts.TerminalEscalationReason);
        }
        if (decision.Backoff > TimeSpan.Zero)
            _emptyOutputBackoffDelay(decision.Backoff);
        if (!IsFailedGoalRecoveryContextCurrent(goal, policy, state, decision, out var staleReason))
        {
            ApplyPendingFailedGoalNotes(goal, pendingNotes);
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(state, staleReason)
                { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, staleReason) });
        }
        ApplyPendingFailedGoalNotes(goal, pendingNotes);
        var targetTaskId = SandboxPreparationStartStatus.RecoveryTarget(goal, decision, _recordTaskNote);
        var application = FindingRoundBatchCoordinator.ApplyRetry(this, goal, verifyingFindingObservation?.BatchClosure,
            () => IsFailedGoalRecoveryContextCurrent(goal, policy, state, decision, out _),
            () =>
            {
                FindingEvidenceContinuationCoordinator.RecordObservation(this, goal, targetTaskId, decision, verifyingFindingObservation);
                return FailedGoalRetryApplicationExecutor.Apply(goal.Id, targetTaskId, decision,
                    () => BuildCriterionRetryFeedback(goal, targetTaskId, decision),
                    _recordTaskNote, _recordCriterionRetryFeedback, _retryTask, _retryTaskWithCauseReceipt);
            });
        if (!application.Applied && application.Conflict is null) return MakeResult(goal.Id.Value, goalPrefix, policy, FindingRoundBatchCoordinator.ClosedHold(state, decision.Identity));
        if (application.Conflict is { } conflictMessage)
        {
            if (conflictMessage.StartsWith("unchanged-candidate-recovery-retry-not-issued:", StringComparison.Ordinal) &&
                goal.FindTask(targetTaskId) is { RequiredRole: AgentRole.Developer,
                    LastVerification: { AssignedScopeComplete: false, CandidateIdentity: { } candidate } verdict })
            {
                var hold = new UnchangedCandidateHoldReason(AgentRole.Developer, targetTaskId, verdict.CompletedAt,
                    "revision-requested", candidate);
                return EscalateRecoveryRetry(goal, goalPrefix, policy, state, UnchangedCandidateFacts.From(goal.Id, hold), conflictMessage);
            }
            var conflictReason = $"ACTIONABLE_CANDIDATE_RED_LIFECYCLE_CONFLICT: {decision.Reason} " +
                $"Developer retry was not applied because {conflictMessage} No additional downstream dispatch was started.";
            var escalated = Escalate(goal, goalPrefix, policy, state, conflictReason);
            return escalated with
            {
                Outcome = ((ConductorAdvanceOutcome.Escalated)escalated.Outcome) with
                {
                    Decision = FailedGoalRecoveryDecisionRecords.CandidateRedLifecycleConflict(decision.Identity, conflictReason)
                }
            };
        }
        var refreshedGoal = GetCurrentGoal(goal);
        var refreshedTarget = refreshedGoal.Tasks.FirstOrDefault(task => task.Id == targetTaskId);
        if (refreshedTarget is null || refreshedTarget.Status is not (WorkTaskStatus.Assigned or WorkTaskStatus.Pending) ||
            refreshedGoal.Tasks.Any(task => task.LastProcess is { IsRunning: true }))
        {
            var targetChangedReason = $"{decision.Reason} Dispatch start was re-observed and held because the target attempt changed after retry application (stale-recovery-facts).";
            return MakeResult(refreshedGoal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(
                    GoalLifecycle.ResolveState(refreshedGoal, GetFacts(refreshedGoal)),
                    targetChangedReason)
                { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, targetChangedReason) });
        }
        return ExecuteDispatchAndStart(refreshedGoal, goalPrefix, policy, GoalLifecycleState.WorkspaceReady);
    }

    private ConductorAdvanceResult ReconcileFailedGoalExitedDispatches(Goal goal, string goalPrefix,
        ConductorAutonomyPolicy policy, GoalLifecycleState state, FailedGoalRecoveryFacts facts, FailedGoalRecoveryDecision decision)
    {
        var exitedTaskIds = facts.Tasks
            .Where(task => task.IsExitedWithoutAppliedCompletion)
            .Select(task => task.TaskId)
            .ToArray();
        foreach (var taskId in exitedTaskIds)
        {
            if (!IsFailedGoalRecoveryContextCurrent(goal, policy, state, decision, out var staleReason))
            {
                return MakeResult(goal.Id.Value, goalPrefix, policy,
                    new ConductorAdvanceOutcome.Held(state, staleReason)
                    { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, staleReason) });
            }
            _reconcileExitedDispatch(goal, taskId);
            goal = GetCurrentGoal(goal);
            if (taskId != exitedTaskIds[^1])
            {
                var currentState = GoalLifecycle.ResolveState(goal, GetFacts(goal));
                if (currentState != GoalLifecycleState.Failed)
                {
                    const string reconcileHeldReason = "Exited-dispatch reconciliation changed lifecycle authority; recovery will be re-observed on the next tick (stale-recovery-facts).";
                    return MakeResult(goal.Id.Value, goalPrefix, policy,
                        new ConductorAdvanceOutcome.Held(currentState, reconcileHeldReason)
                        { Decision = FailedGoalRecoveryDecisionRecords.StaleRecoveryFacts(decision.Identity, reconcileHeldReason) });
                }
                facts = BuildFailedGoalRecoveryFacts(goal, policy, currentState);
                decision = FailedGoalRecoveryPolicy.Evaluate(facts);
                if (decision.Action != FailedGoalRecoveryAction.ReconcileExitedDispatch)
                    break;
            }
        }

        state = GoalLifecycle.ResolveState(goal, GetFacts(goal));
        var stillUnapplied = goal.Tasks.FirstOrDefault(task =>
            task.LastProcess is { } process &&
            DispatchProcessCompletionState.IsExitedWithoutAppliedCompletion(task, process));
        if (stillUnapplied is not null)
        {
            var unappliedReason = $"Failure handling deferred for task {ShortTaskId(stillUnapplied.Id)}: latest process record exited without an applied completion (exited-unapplied-process-record).";
            return MakeResult(goal.Id.Value, goalPrefix, policy,
                new ConductorAdvanceOutcome.Held(state, unappliedReason)
                { Decision = FailedGoalRecoveryDecisionRecords.ExitedUnappliedProcessRecord(decision.Identity, unappliedReason) });
        }

        var reconciledReason = $"Reconciled exited dispatch for task {ShortTaskId(exitedTaskIds[0])} before failure handling (reconcile-before-failure-handling); deferring the retry decision to the next tick.";
        return MakeResult(goal.Id.Value, goalPrefix, policy,
            new ConductorAdvanceOutcome.Held(state, reconciledReason)
            { Decision = FailedGoalRecoveryDecisionRecords.ReconcileBeforeFailureHandling(decision.Identity, reconciledReason) });
    }

    internal FailedGoalRecoveryFacts BuildFailedGoalRecoveryFacts(Goal goal, ConductorAutonomyPolicy policy, GoalLifecycleState state)
    {
        var maxTransientAttempts = policy.MaxEmptyOutputDispatchRetries * policy.MaxEmptyOutputAutoRecoverCycles;
        var taskFacts = goal.Tasks.Select(task =>
        {
            var outcome = task.LastVerification is { } verification ? DispatchFailureClassifier.Classify(task, verification) : null;
            var outcomeClass = outcome is null
                ? TaskOutcomeClass.UnknownEra
                : TaskOutcomeClassifier.Classify(
                    task.Status,
                    TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt)).Class;
            var staleDisposition = FailedGoalStaleRecoveryDisposition.None;
            string? staleDiagnostic = null;
            if (task.Status == WorkTaskStatus.Failed &&
                TryGetDispatchRecoveryAction(task.LastVerification, out var recoveryAction) &&
                recoveryAction is DispatchRecoveryAction.RetryStale or DispatchRecoveryAction.BudgetExhausted or DispatchRecoveryAction.MarkStale)
            {
                staleDisposition = IsRetryableStaleRecovery(task.LastVerification!)
                    ? FailedGoalStaleRecoveryDisposition.Retry
                    : FailedGoalStaleRecoveryDisposition.Escalate;
                staleDiagnostic = ExtractDispatchRecoveryDiagnostic(task.LastVerification!);
            }

            return new FailedGoalRecoveryTaskFacts(
                task.Id,
                task.RequiredRole,
                task.Status,
                task.LastProcess is { IsRunning: true },
                task.LastProcess is { } process && DispatchProcessCompletionState.IsExitedWithoutAppliedCompletion(task, process),
                BuildFailedGoalAttemptIdentity(task),
                outcome?.Kind,
                outcome?.RecoveryRecommendation ?? RecoveryRecommendation.None,
                outcomeClass,
                outcome?.EvidenceSummary,
                staleDisposition,
                staleDiagnostic,
                task.EmptyOutputRetryCount,
                task.CriterionRetryCount,
                outcome is null ? null : AutomaticWorkerRetryCause.Resolve(task, outcome),
                task.LastVerification?.ProviderFailureKind,
                task.LastVerification?.ExitCode,
                task.LastVerification?.Command,
                ComputeEmptyOutputBackoff(policy, task.EmptyOutputRetryCount),
                TesterInconclusiveRoundInputsReader.Read(goal, task), BuildTimedOutSelectionFacts(goal, task));
        });
        return new FailedGoalRecoveryFacts(
            goal.Id,
            state,
            goal.AutomaticAcceptanceRetryCount,
            policy.MaxCriterionRetries,
            maxTransientAttempts,
            FailedGoalRecoveryContextVersion.Build(goal, state),
            taskFacts,
            BuildTerminalEscalationReason(goal, state),
            transientAttemptsPerCycle: policy.MaxEmptyOutputDispatchRetries,
            transientRecoveryCycles: policy.MaxEmptyOutputAutoRecoverCycles,
            docsOnlyTesterCriteria: TesterStageApplicability.ReadDocsOnlyTesterCriteria(goal, _executionDirectory, _integrationBranch));
    }

    private bool IsFailedGoalRecoveryContextCurrent(Goal goal, ConductorAutonomyPolicy policy, GoalLifecycleState expectedState,
        FailedGoalRecoveryDecision decision, out string reason) =>
        FailedGoalRecoveryContextVersion.IsCurrent(this, GetCurrentGoal(goal), policy, expectedState, decision, out reason);

    private void ApplyPendingFailedGoalNotes(Goal goal, IReadOnlyList<FailedGoalPendingNote> notes)
    {
        foreach (var note in notes)
            _recordTaskNote(goal.Id, note.TaskId, note.Message);
    }

    internal static string BuildFailedGoalAttemptIdentity(TaskSpec task) =>
        FailedGoalFindingObservation.BuildAttemptIdentity(task);

    private static string ShortTaskId(TaskId taskId) => taskId.Value[..Math.Min(8, taskId.Value.Length)];
}
