namespace Mcg.AgentOrchestrator.Core;

public sealed partial class AgentOrchestratorKernel
{
    private readonly PlannerEvidenceSources _plannerEvidenceSources = new();
    private readonly Dictionary<GoalId, GoalSnapshot> _dispatchStartSnapshots = [];

    // The start owns only mutations after this boundary. Completion refreshes before it
    // must survive a rejected start, even when the store rebases this kernel.
    public IDisposable BeginDispatchStart(GoalId goalId)
    {
        if (!_dispatchStartSnapshots.TryAdd(goalId, ExportGoalSnapshot(goalId)))
            throw new InvalidOperationException($"Dispatch start already active for goal '{goalId}'.");
        return new DispatchStartScope(_dispatchStartSnapshots, goalId);
    }

    public GoalSnapshot? GetSnapshotBeforeDispatchStart(GoalId goalId) =>
        _dispatchStartSnapshots.GetValueOrDefault(goalId);

    // Once a start mutation is durable, its pre-start snapshot cannot own recovery.
    public void ReleaseDispatchStartRecovery(GoalId goalId) => _dispatchStartSnapshots.Remove(goalId);

    private sealed class DispatchStartScope(Dictionary<GoalId, GoalSnapshot> snapshots, GoalId goalId) : IDisposable
    {
        public void Dispose() => snapshots.Remove(goalId);
    }

    public void SetTestIdentityListingSource(Func<Goal, TaskSpec, IReadOnlyList<RunnerTestIdentity>?> source) =>
        _plannerEvidenceSources.SetTestIdentities(source);

    public void SetTestClassListingSource(Func<Goal, TaskSpec, IReadOnlyList<string>?> source) =>
        _plannerEvidenceSources.SetTestClasses(source);

    public void SetDeclaredGateCheckSource(Func<Goal, TaskSpec, IReadOnlyList<DeclaredGateCheck>> source) =>
        _plannerEvidenceSources.SetDeclaredChecks(source);

    internal string? RecordPlannerEvidenceBatch(Goal goal, TaskSpec task,
        HumanInputDirectiveParseResult batch, int? dispatchBriefVersion, out bool blocksActiveWork) =>
        new PlannerEvidenceRecorder(this, _humanInputRequestLock, _clock,
            (g, t, k, message) => Append(g, t, k, message), _plannerEvidenceSources.DeclaredChecks,
            _plannerEvidenceSources.TestIdentities, _plannerEvidenceSources.TestClasses)
            .Record(goal, task, batch, dispatchBriefVersion, out blocksActiveWork);

    private const int ProviderConnectivityRetryLimit = 3;
    private const int ProviderInterruptionRetryLimit = 3;
    private const int VerificationContractRepairLimit = 2;

    public void RecordTaskVerification(GoalId goalId, TaskId taskId, TaskVerificationRecord verification)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        verification = verification with { EvidenceSource = VerificationEvidenceSource.Manual, FindingContractVersion = null };
        verification = PrepareReviewFindingRecord(
            goal,
            task,
            ReviewFindingDispatchContext.Attach(task, verification));
        verification = verification with
        {
            CandidateIdentity = verification.CandidateIdentity ?? ResolveCandidateIdentity(goal),
            AcceptanceCriteriaVersionHash = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal),
            InconclusiveRoundInputs = TesterInconclusiveRoundInputsReader.RecordedDispatchInputs(task, verification)
        };
        task.RecordVerification(verification);

        if (verification.AuthoritativeStandardOutput is { } workerOutput)
            RecordIgnoredCriteriaCorrection(goal, taskId, CriteriaCorrectionSource.WorkerResult, workerOutput);

        var status = verification.Succeeded ? "passed" : "failed";
        Append(goal, taskId, ProgressKind.TaskVerificationRecorded, $"Verification {status} ({verification.ExitCode}): {verification.Command}");
        var outcome = DispatchFailureClassifier.Classify(task, verification);
        if (!string.IsNullOrWhiteSpace(outcome.ClassifierReceipt))
        {
            Append(goal, taskId, ProgressKind.TaskNote, outcome.ClassifierReceipt);
        }

        if (outcome.Kind == DispatchOutcomeKind.VerificationInconclusive)
        {
            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Tester verification inconclusive; same Tester retry or operator escalation required. {outcome.EvidenceSummary}");
            return;
        }

        if (TryFailWorkerResultBlocker(goalId, task, verification, enforceFailureEvidenceRule: false))
        {
            return;
        }

        TryCompleteTaskWithPassingVerification(
            goal,
            task,
            BuildCompletionMessageWithAdvisoryBlocker(
                $"Task completed with passing verification: {verification.Command}",
                task,
                verification));
        RefreshGoalStatus(goal);
    }

    public void RecordDispatchExecutionResult(GoalId goalId, TaskId taskId, TaskVerificationRecord verification,
        ProviderFailureKind providerFailureKind = ProviderFailureKind.Unknown, Func<string, string, bool>? reviewerEvidenceAncestry = null,
        Func<string, string, bool>? reviewerEvidenceMainIntegration = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);

        if (task.LastDispatch is null)
        {
            throw new InvalidOperationException($"Task '{taskId}' has no dispatch to execute.");
        }

        if (!string.Equals(task.LastDispatch.Command, verification.Command, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Dispatch execution evidence command does not match the recorded dispatch command.");
        }

        if (!string.Equals(task.LastDispatch.WorkingDirectory, verification.WorkingDirectory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Dispatch execution evidence working directory does not match the recorded dispatch working directory.");
        }

        if (PlannerEvidenceCompletion.IsStaleDispatch(goal, task, verification, out var incomingPlannerBatch))
        {
            Append(goal, taskId, ProgressKind.TaskNote, "Ignored stale Planner evidence dispatch completion; current attempt is unchanged.");
            return;
        }

        if (task.LatestRetryAt is { } latestRetryAt &&
            (task.LastDispatch.DispatchedAt < latestRetryAt ||
             (task.LastDispatch.DispatchedAt == latestRetryAt &&
              task.LastVerification is null &&
              task.Status != WorkTaskStatus.Running)))
        {
            var staleDispatchAt = task.LastDispatch.DispatchedAt;
            task.ClearLastDispatch();
            task.ClearLastProcess();
            task.ClearLatestVerification();
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RecordingRecordDispatchExecutionResultStaleDispatch);
            Append(
                goal,
                taskId,
                ProgressKind.TaskNote,
                $"Ignored stale dispatch execution evidence from {staleDispatchAt:u}; latest retry was {latestRetryAt:u}.");
            RefreshGoalStatus(goal);
            return;
        }

        if (providerFailureKind != ProviderFailureKind.Unknown &&
            verification.ProviderFailureKind == ProviderFailureKind.Unknown)
        {
            verification = verification with { ProviderFailureKind = providerFailureKind };
        }

        if (incomingPlannerBatch is not null)
            verification = verification with { PlannerEvidenceBatch = incomingPlannerBatch };

        if (PassingVerificationCompletion.GetStaleDispatchEntryNote(task, verification, task.LastDispatch) is { } staleDispatchNote)
        {
            Append(goal, taskId, ProgressKind.TaskNote, staleDispatchNote);
            return;
        }

        var capturedPlannerArtifact = verification.PendingPlannerArtifact;
        verification = verification with
        {
            EvidenceSource = VerificationEvidenceSource.Dispatch, FindingContractVersion = task.LastDispatch.FindingContractVersion,
            DispatchAttemptAt = task.RequiredRole is AgentRole.Reviewer or AgentRole.Tester &&
                SubscriptionLimitEvidence.IsSubscriptionProviderCliDispatch(task) && verification.DispatchStartedAt is not null
                ? verification.DispatchAttemptAt ?? task.LastDispatch.DispatchedAt : verification.DispatchAttemptAt,
            CompletionVerdictVerifiedSuccess = false,
            CompletionVerdictRule = null,
            PendingPlannerArtifact = null
        };
        var terminalContract = WorkerResultBlockers.AssessSubscriptionVerification(task, verification);
        if (!terminalContract.AllowsCompletion)
            verification = verification with { WorkerResultPresent = false, MergedReviewFindings = null,
                ReviewFindingContractViolation = null, ReviewedCommit = null };

        if (task.LastVerification is { } latestVerification &&
            IsDuplicateDispatchExecutionResult(latestVerification, verification))
        {
            Append(
                goal,
                taskId,
                ProgressKind.TaskNote,
                $"Ignored duplicate dispatch execution evidence for already settled dispatch: {verification.Command}");
            RefreshGoalStatus(goal);
            return;
        }

        verification = PrepareReviewFindingRecord(
            goal,
            task,
            ReviewFindingDispatchContext.Attach(task, verification));
        verification = verification with
        {
            CandidateIdentity = verification.CandidateIdentity ?? ResolveCandidateIdentity(goal),
            AcceptanceCriteriaVersionHash = EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal),
            InconclusiveRoundInputs = TesterInconclusiveRoundInputsReader.RecordedDispatchInputs(task, verification)
        };
        task.RecordVerification(verification);
        if (verification.AuthoritativeStandardOutput is { } dispatchOutput)
            RecordIgnoredCriteriaCorrection(goal, taskId, CriteriaCorrectionSource.WorkerResult, dispatchOutput);
        var completedRound = task.VerificationHistory.Count;

        var status = verification.Succeeded ? "passed" : "failed";
        Append(goal, taskId, ProgressKind.TaskVerificationRecorded, $"Dispatch execution {status} ({verification.ExitCode}): {verification.Command}");

        if (IsReopenProtectedGoalStatus(goal.Status))
        {
            var terminalOutcome = DispatchFailureClassifier.Classify(task, verification, providerFailureKind);
            if (task.Status == WorkTaskStatus.Running &&
                verification.HumanInputQuestion is null &&
                AgentOutputDirectives.ParseHumanInputRequest(verification.StandardOutput).Directives.Count == 0 &&
                terminalOutcome.Kind == DispatchOutcomeKind.VerifiedSuccess)
            {
                if (PassingVerificationCompletion.RejectStaleDispatchCompletion(
                        verification, task.LastDispatch, note => Append(goal, taskId, ProgressKind.TaskNote, note)))
                    return;
                task.RecordCompletionVerdict(true, TaskOutcomeClassifier.TryExtractRule(terminalOutcome.ClassifierReceipt));
                if (task.RequiredRole == AgentRole.Developer)
                    DeveloperReachCheck.Record(task, verification, note => Append(goal, taskId, ProgressKind.TaskNote, note));
                ReportWorkerTaskProgress(
                    goalId,
                    taskId,
                    WorkTaskStatus.Completed,
                    $"Reconciled completed dispatch on {goal.Status} goal: {task.LastDispatch.Command}");
                return;
            }

            Append(goal, taskId, ProgressKind.TaskNote,
                $"Ignored dispatch outcome for {goal.Status} goal; terminal stale-goal sweep will close stale tasks.");
            return;
        }

        if (!verification.WorkerResultPresent)
        {
            Append(
                goal,
                taskId,
                ProgressKind.HumanInputRoundEvaluationInconclusive,
                $"kind=human-input-round-evaluation-inconclusive round={completedRound} " +
                $"worker_result_log={verification.StandardOutputPath ?? "unavailable"} reason=missing-or-unparseable-worker-result");
        }

        var parsedHumanInput = verification.PlannerEvidenceBatch ?? AgentOutputDirectives.ParseHumanInputRequest(
            verification.AuthoritativeStandardOutput ?? verification.StandardOutput, task.RequiredRole);
        if (PlannerAmendmentBatchRecorder.TryHandleDispatch(this, goal, task,
            parsedHumanInput, verification, completedRound))
            return;
        if (parsedHumanInput.Directives.Any(item => item.PlannerEvidence is not null))
        {
            if (!HumanInputAnswerRouting.IsPlannerContractRejected(task, verification) && HumanInputAnswerRouting.RecordPlannerDispatchWait(
                this, goal, task, verification, parsedHumanInput, capturedPlannerArtifact, _humanInputRequestLock)) return;
            parsedHumanInput = new(null, null);
            verification = verification with { HumanInputQuestion = null };
        }
        var humanInputQuestion = verification.HumanInputQuestion ?? parsedHumanInput.Directive?.Question;
        if (humanInputQuestion is not null)
        {
            var testNames = AgentOutputDirectives.ResolveHumanInputTestNames(verification.AuthoritativeStandardOutput,
                task.RequiredRole, humanInputQuestion, parsedHumanInput.Directive?.TestNames);
            var rawQuestion = humanInputQuestion;
            string? accompanyingBlocker = null;
            if (WorkerResultBlockers.TryFindBlocker(verification, out accompanyingBlocker))
            {
                humanInputQuestion += $"{Environment.NewLine}Accompanying WORKER_RESULT blocker evidence: {accompanyingBlocker}";
            }

            var kind = verification.HumanInputKind ?? parsedHumanInput.Directive?.Kind ?? HumanWaitKind.SpecClarification;
            var owner = verification.HumanInputEvidenceOwner ?? parsedHumanInput.Directive?.EvidenceOwner;
            var fingerprint = verification.HumanInputQuestionFingerprint
                ?? parsedHumanInput.Directive?.QuestionFingerprint
                ?? HumanInputRequest.BuildQuestionFingerprint(rawQuestion);
            if (kind == HumanWaitKind.ProspectiveAcceptanceEvidence && GateTestObligation.IsAcceptanceGateOwner(owner) && testNames is { Count: > 0 })
            {
                if (!PlannerEvidenceRecorder.TryValidateLegacySelectors(this, _plannerEvidenceSources,
                        goal, task, verification, testNames)) return;
                var obligation = new GateTestObligation(fingerprint, goal.AuthoritativeBrief.Version,
                    testNames?.ToArray() ?? [], task.Id.Value, rawQuestion, _clock.UtcNow, RepositoryKey: parsedHumanInput.Directive?.PlannerEvidence?.Repository);
                goal.RecordGateTestObligation(obligation);
                Append(goal, taskId, ProgressKind.TaskNote, obligation.RecordingNote);
            }
            else
            {
                HumanInputRequestCreationResult requestResult;
                lock (_humanInputRequestLock)
                {
                    requestResult = CreateHumanInputRegistrar().Request(
                        goal,
                        task.Id,
                        humanInputQuestion,
                        isAnswerRequired: true,
                        kind: kind,
                        questionFingerprint: fingerprint,
                        blockerFingerprint: verification.HumanInputBlockerFingerprint
                            ?? parsedHumanInput.Directive?.BlockerFingerprint
                            ?? HumanInputRequest.BuildWorkerResultBlockerFingerprint(
                                task.Id,
                                task.RequiredRole,
                                rawQuestion,
                                accompanyingBlocker),
                        completedRound: verification.WorkerResultPresent ? completedRound : null,
                        workerResultLogReference: verification.StandardOutputPath,
                        recordDuplicateSuppression: verification.WorkerResultPresent,
                        evidenceOwner: owner,
                        storeReference: verification.HumanInputStoreReference ?? parsedHumanInput.Directive?.StoreReference,
                        testNames: testNames, amendmentCriterionIndex: parsedHumanInput.Directive?.AmendmentCriterionIndex,
                        amendmentProposedText: parsedHumanInput.Directive?.AmendmentProposedText,
                        amendmentKind: parsedHumanInput.Directive?.AmendmentKind ?? PlannerBriefAmendmentKind.CriterionReplacement);
                    capturedPlannerArtifact?.Bind(goal, task, verification, [requestResult.Request]);
                }
                if (verification.WorkerResultPresent &&
                    requestResult.WasSuppressedByAnswer &&
                    WorkerResultBlockers.TryGetBlockersStatus(verification, out var blockersStatus) &&
                    blockersStatus == WorkerResultBlockers.BlockersStatus.None)
                {
                    RecordHumanInputWorkerResultContradiction(
                        goal.Id,
                        taskId,
                        requestResult.Request.Id,
                        completedRound,
                        verification.StandardOutputPath);
                }
                if (HumanWaitPolicyDefaults.BlocksActiveWork(requestResult.Request.Kind) &&
                    (verification.WorkerResultPresent || !requestResult.WasSuppressedByAnswer || kind == HumanWaitKind.PlannerBriefAmendment))
                {
                    return;
                }
            }
        }

        var effectiveProviderFailureKind = verification.ProviderFailureKind;
        var outcome = DispatchFailureClassifier.Classify(task, verification, effectiveProviderFailureKind);
        if (terminalContract.AllowsCompletion) ReviewedCandidateEvidenceBinding.BindReviewerAttestations(goal, task, verification, _clock.UtcNow);
        if (terminalContract.AllowsCompletion && VerificationFindingEvidencePolicy.HasOnlyAuthoritativelyDeferredOffWorkerFindings(goal, task, verification))
        {
            // The worker still supplied a contract-conformant blocking report,
            // but its authoritative finding is pending off-worker
            // evidence rather than a paid-worker repair. Do not let the generic
            // Tester blocker classifier reopen that worker.
            outcome = outcome with
            {
                Kind = DispatchOutcomeKind.VerifiedSuccess,
                EvidenceSummary = "Authoritatively mapped off-worker evidence remains pending.",
                ClassifierReceipt = "CLASSIFIER rule=deferred-off-worker-evidence; outcome_class=success; evidence=authoritative current candidate obligation pending.",
                OutcomeClass = TaskOutcomeClass.Success
            };
        }
        if (TryAcceptEvidenceOnlyRetryRound(goal, task, verification, outcome,
                out var evidenceOnlyFindingIds, out var evidenceOnlyCandidate, out var ownRequests))
        {
            outcome = outcome with
            {
                Kind = DispatchOutcomeKind.VerifiedSuccess,
                EvidenceSummary = "Only focused finding evidence remains to be executed.",
                ClassifierReceipt = "CLASSIFIER rule=evidence-only-retry-accepted; outcome_class=success; evidence=typed requests pending at unchanged candidate.",
                OutcomeClass = TaskOutcomeClass.Success
            };
            task.SetDispatchResultCommit(evidenceOnlyCandidate);
            Append(goal, null, ProgressKind.TaskNote,
                $"EVIDENCE_ONLY_ROUND_ACCEPTED task={task.Id.Value} round={completedRound} " +
                $"finding_ids={string.Join(',', evidenceOnlyFindingIds)} candidate={evidenceOnlyCandidate}");
            foreach (var finding in ownRequests)
            {
                Append(goal, task.Id, ProgressKind.FindingEvidenceRequestRecorded,
                    $"finding-evidence disposition=evidence-only-round-accepted; role=Developer; task_id={task.Id.Value}; " +
                    $"finding_id={finding.StableId}; candidate_sha={evidenceOnlyCandidate}");
            }
        }
        if (verification.WorkerResultPresent &&
            PremiseInvalidClarification.CanRoute(task.RequiredRole, outcome.OutcomeClass == TaskOutcomeClass.Finding) &&
            WorkerResultBlockers.TryFindPremiseInvalidEvidence(verification, out var premiseEvidence))
        {
            if (task.RequiredRole is AgentRole.Developer or AgentRole.Tester &&
                !string.IsNullOrWhiteSpace(outcome.ClassifierReceipt))
            {
                Append(goal, taskId, ProgressKind.TaskNote, outcome.ClassifierReceipt);
            }
            var clarification = PremiseInvalidClarification.Create(task, premiseEvidence);
            RequestHumanInputDeduplicated(
                goal.Id,
                task.Id,
                clarification.Question,
                blockerFingerprint: clarification.BlockerFingerprint,
                completedRound: completedRound,
                workerResultLogReference: verification.StandardOutputPath);
            return;
        }

        if (verification.WorkerResultPresent)
        {
            ResetAnsweredHumanInputSuppressionStreaks(goal.Id, task.Id);
        }

        if (ProviderHoldRetry.TryRequeueInconclusiveCheck(goal, task, verification, outcome, _clock.UtcNow, _eventWriter, ProviderHoldScope))
        {
            Append(goal, taskId, ProgressKind.TaskRetried, "Provider availability check was inconclusive; the held task remains eligible.");
            RefreshGoalStatus(goal);
            return;
        }

        if (outcome.Kind == DispatchOutcomeKind.VerificationInconclusive)
        {
            if (!string.IsNullOrWhiteSpace(outcome.ClassifierReceipt))
            {
                Append(goal, taskId, ProgressKind.TaskNote, outcome.ClassifierReceipt);
            }

            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Tester verification inconclusive; same Tester retry or operator escalation required. {outcome.EvidenceSummary}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(outcome.ClassifierReceipt))
        {
            Append(goal, taskId, ProgressKind.TaskNote, outcome.ClassifierReceipt);
        }

        if (outcome.Kind == DispatchOutcomeKind.VerificationIncomplete)
        {
            task.RecordCompletionVerdict(false, TaskOutcomeRules.VerificationTerminalContractIncomplete.Token);
            var repairs = TerminalContractRepairStreak.Count(goal.Timeline, task);
            if (repairs <= VerificationContractRepairLimit)
            {
                task.RecordRetry(_clock.UtcNow, retryCause: RetryCause.ProviderInterruption);
                task.ClearLatestVerification();
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RecordingRecordDispatchExecutionResultTerminalContractRepair);
                Append(goal, taskId, ProgressKind.TaskRetried,
                    $"{task.RequiredRole} terminal contract repair {repairs}/{VerificationContractRepairLimit}; same-role retry: {outcome.EvidenceSummary}");
                RefreshGoalStatus(goal);
                return;
            }
            ReportWorkerTaskProgress(goalId, taskId, WorkTaskStatus.Failed,
                $"{task.RequiredRole} terminal contract repair budget exhausted; operator action required: {outcome.EvidenceSummary}");
            return;
        }

        if (terminalContract.AllowsCompletion && TryFailWorkerResultBlocker(goalId, task, verification, enforceFailureEvidenceRule: true))
        {
            return;
        }

        if (!verification.Succeeded &&
            outcome.Kind == DispatchOutcomeKind.RecoverableSubscriptionLimit)
        {
            Append(goal, taskId, ProgressKind.TaskRetried, ProviderHoldRetry.RequeueSubscriptionLimit(goal, task, verification, _clock.UtcNow, _eventWriter));
            RefreshGoalStatus(goal);
            return;
        }

        if (!verification.Succeeded &&
            outcome.Kind == DispatchOutcomeKind.ProviderConnectivity)
        {
            var connectivityFailures = ProviderFailureSignals.CountRecoverableProviderConnectivityFailures(task);
            if (connectivityFailures <= ProviderConnectivityRetryLimit)
            {
                task.SetSubscriptionRetryAfter(_clock.UtcNow + BuildProviderConnectivityBackoff(connectivityFailures));
                task.RecordRetry(_clock.UtcNow, retryCause: RetryCause.ProviderInterruption);
                task.ClearLatestVerification();
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RecordingRecordDispatchExecutionResultProviderConnectivity);
                Append(
                    goal,
                    taskId,
                    ProgressKind.TaskRetried,
                    $"Dispatch hit provider connectivity failure; task is ready to retry after bounded backoff (attempt {connectivityFailures}/{ProviderConnectivityRetryLimit}): {task.LastDispatch.Command}");
                RefreshGoalStatus(goal);
                return;
            }

            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Dispatch provider connectivity failed after {ProviderConnectivityRetryLimit} automatic retry attempt(s); evidence: {outcome.EvidenceSummary}: {task.LastDispatch.Command}");
            return;
        }

        if (string.Equals(
                TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt),
                TaskOutcomeRules.DetachedWithoutWorkerResult.Token,
                StringComparison.Ordinal))
        {
            task.RecordCompletionVerdict(false, TaskOutcomeRules.DetachedWithoutWorkerResult.Token);
            var detachedRounds = DetachedWithoutWorkerResultRounds.CountConsecutiveDetachedWithoutWorkerResultRounds(task);
            if (detachedRounds <= DetachedWithoutWorkerResultRounds.DetachedWithoutWorkerResultRetryLimit)
            {
                task.SetSubscriptionRetryAfter(_clock.UtcNow + BuildProviderInterruptionBackoff(detachedRounds));
                task.RecordRetry(_clock.UtcNow, retryCause: RetryCause.ProviderInterruption);
                task.ClearLatestVerification();
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RecordingRecordDispatchExecutionResultDetachedWithoutWorkerResult);
                Append(
                    goal,
                    taskId,
                    ProgressKind.TaskRetried,
                    $"Dispatch was gracefully detached and exited without a WORKER_RESULT; task is ready to retry after bounded backoff (attempt {detachedRounds}/{DetachedWithoutWorkerResultRounds.DetachedWithoutWorkerResultRetryLimit}): {task.LastDispatch.Command}");
                RefreshGoalStatus(goal);
                return;
            }

            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Dispatch detached-without-worker-result repeated {detachedRounds} consecutive time(s); automatic retry budget {DetachedWithoutWorkerResultRounds.DetachedWithoutWorkerResultRetryLimit} exhausted: {task.LastDispatch.Command}");
            return;
        }

        if (outcome.Kind == DispatchOutcomeKind.ProviderInterruption)
        {
            var interruptionFailures = ProviderFailureSignals.CountConsecutiveProviderInterruptionFailures(task);
            if (interruptionFailures <= ProviderInterruptionRetryLimit)
            {
                task.SetSubscriptionRetryAfter(_clock.UtcNow + BuildProviderInterruptionBackoff(interruptionFailures));
                task.RecordRetry(_clock.UtcNow, retryCause: RetryCause.ProviderInterruption);
                task.ClearLatestVerification();
                TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(task.AssignedAgentId is null ? WorkTaskStatus.Pending : WorkTaskStatus.Assigned), TaskStatusTransitionRecorder.RecordingRecordDispatchExecutionResultProviderInterruption);
                Append(
                    goal,
                    taskId,
                    ProgressKind.TaskRetried,
                    $"Dispatch hit ProviderInterruption; task is ready to retry after bounded backoff (attempt {interruptionFailures}/{ProviderInterruptionRetryLimit}): {task.LastDispatch.Command}");
                RefreshGoalStatus(goal);
                return;
            }

            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Dispatch ProviderInterruption repeated {interruptionFailures} consecutive time(s); automatic retry budget {ProviderInterruptionRetryLimit} exhausted: {task.LastDispatch.Command}");
            return;
        }

        if (outcome.Kind == DispatchOutcomeKind.EmptyOutputFlake &&
            verification.ExitCode == 0 &&
            string.IsNullOrWhiteSpace(verification.StandardOutput) &&
            string.IsNullOrWhiteSpace(verification.StandardError))
        {
            ReportWorkerTaskProgress(
                goalId,
                taskId,
                WorkTaskStatus.Failed,
                $"Dispatch exited 0 with no output; verification cannot be confirmed: {task.LastDispatch.Command}");
            return;
        }

        if (outcome.Kind == DispatchOutcomeKind.VerifiedSuccess && PassingVerificationCompletion.RejectStaleDispatchCompletion(
                verification, task.LastDispatch, note => Append(goal, taskId, ProgressKind.TaskNote, note)))
            return;

        if (!verification.Succeeded &&
            outcome.Kind == DispatchOutcomeKind.VerifiedSuccess)
        {
            Append(
                goal,
                taskId,
                ProgressKind.TaskNote,
                "Reconciled failed dispatch verification to Completed from structured WORKER_RESULT evidence and commit provenance.");
        }

        var outcomeRule = TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt);
        if (task.RequiredRole == AgentRole.Planner && outcome.Kind == DispatchOutcomeKind.VerifiedSuccess &&
            incomingPlannerBatch is { } acceptedBatch && acceptedBatch.Directives.Any(item => item.PlannerEvidence is not null) &&
            verification.Succeeded && terminalContract.AllowsCompletion)
        {
            PlannerEvidenceCompletion.ValidateProvenance(task, verification, out var acceptedBrief);
            var diagnostic = ProjectAcceptedPlannerOwnership(goal, task, acceptedBatch, acceptedBrief, verification.CompletedAt);
            if (diagnostic is not null)
            {
                PlannerEvidenceCompletion.Reject(this, goal, task, verification, diagnostic);
                return;
            }
        }
        var verifiedSuccess = outcome.Kind == DispatchOutcomeKind.VerifiedSuccess;
        task.RecordCompletionVerdict(verifiedSuccess, outcomeRule);
        var isVerifiedNoChangeRound = WorkerCandidateRoundCompletion.Record(goal, task, verification, outcomeRule,
            verifiedSuccess, (ownerTaskId, note) => Append(goal, ownerTaskId, ProgressKind.TaskNote, note));

        if (task.RequiredRole == AgentRole.Developer && outcome.Kind == DispatchOutcomeKind.VerifiedSuccess)
            DeveloperReachCheck.RecordWithCriteriaSelfCheck(task, verification, note => Append(goal, taskId, ProgressKind.TaskNote, note));

        if (task.RequiredRole == AgentRole.Reviewer && verifiedSuccess)
            new ReviewerVerdictEvidenceClosure(_humanInputRequestLock, _clock, (g, t, k, m) => Append(g, t, k, m))
                .Close(goal, task, verification, HumanInputRequests, ReviewerEvidenceAncestry.Bind(task.LastDispatch.WorkingDirectory, reviewerEvidenceAncestry),
                    ReviewerEvidenceMainIntegration.Bind(task.LastDispatch, reviewerEvidenceMainIntegration));
        ProgressFailurePayload? failure = null;
        ReportWorkerTaskProgress(goalId, taskId,
            outcome.Kind == DispatchOutcomeKind.VerifiedSuccess ? WorkTaskStatus.Completed : WorkTaskStatus.Failed,
            outcome.Kind == DispatchOutcomeKind.VerifiedSuccess
                 ? BuildCompletionMessageWithAdvisoryBlocker(
                      isVerifiedNoChangeRound
                          ? $"Dispatch completed with verified no change: {task.LastDispatch.Command}"
                          : $"Dispatch completed successfully: {task.LastDispatch.Command}",
                      task,
                      verification)
                : BuildDispatchFailureMessage(outcome, task, verification, out failure), failure);
    }

    private static bool TryAcceptEvidenceOnlyRetryRound(
        Goal goal,
        TaskSpec task,
        TaskVerificationRecord verification,
        DispatchOutcome outcome,
        out string[] findingIds,
        out string candidate,
        out ReviewFinding[] ownRequests)
    {
        findingIds = [];
        candidate = string.Empty;
        ownRequests = [];
        var dispatch = task.LastDispatch;
        var stderr = verification.AuthoritativeStandardError;
        if (task.RequiredRole != AgentRole.Developer ||
            !verification.WorkerResultPresent ||
            verification.HasCommittedChanges ||
            !string.Equals(TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt),
                TaskOutcomeRules.RequiredFileChangeEvidenceMissing.Token, StringComparison.Ordinal) ||
            dispatch is null ||
            string.IsNullOrWhiteSpace(dispatch.BaseCommit) ||
            (!string.IsNullOrWhiteSpace(dispatch.ResultCommit) &&
             !string.Equals(dispatch.ResultCommit, dispatch.BaseCommit, StringComparison.OrdinalIgnoreCase)) ||
            stderr is null ||
            !DispatchRejectionDiagnosticMarker.TryParse(stderr, out _, out var reason,
                out var postDispatchCommits, out var changedPaths) ||
            reason is not (DispatchRejectionDiagnosticMarker.NoChangeEvidence or
                DispatchRejectionDiagnosticMarker.VerificationPatternUnmatched) ||
            postDispatchCommits != 0 ||
            !string.IsNullOrWhiteSpace(changedPaths) &&
            !string.Equals(changedPaths.Trim(), "none", StringComparison.OrdinalIgnoreCase) ||
            !TryReadRejectedDispatchHead(stderr, out var head) ||
            !string.Equals(head, dispatch.BaseCommit, StringComparison.OrdinalIgnoreCase) ||
            !WorkerResultBlockers.TryGetBlockersStatus(verification, out var blockers) ||
            blockers != WorkerResultBlockers.BlockersStatus.None ||
            !WorkerResultBlockers.TryGetTestsStatus(verification, out var tests) ||
            tests != WorkerResultBlockers.TestsStatus.Deferred)
        {
            return false;
        }

        candidate = dispatch.BaseCommit;
        var candidateSha = candidate;
        var targets = goal.Tasks
            .Where(owner => owner.RequiredRole is AgentRole.Reviewer or AgentRole.Tester &&
                            owner.LastVerification is { } record &&
                            record.CompletedAt <= dispatch.DispatchedAt)
            .SelectMany(owner =>
            {
                var open = ReviewFindings.GetOpenBlockingFindings(
                    owner.LastVerification!.MergedReviewFindings ?? [],
                    goal.EffectiveAcceptanceCriteriaCorrections);
                return ReviewFindingRouting.Project(open)
                    .Where(projection => projection.TargetRole == AgentRole.Developer)
                    .Select(projection => (Owner: owner, Finding: projection.Finding));
            })
            .ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        ReviewFinding[] roundFindings = WorkerResultBlockers.TryFindReviewFindingRound(verification, out var round, out _, task.RequiredRole)
            ? round.Findings.Where(finding => finding.State == ReviewFindingState.Open &&
                                               HasTypedEvidenceRequest(finding)).ToArray()
            : [];
        foreach (var (owner, finding) in targets)
        {
            if (HasTypedEvidenceRequest(finding) &&
                FindingEvidenceExecutionClassifier.Classify(owner, finding, candidate) ==
                FindingEvidenceExecutionState.PendingExecution)
            {
                continue;
            }

            var coveringRequest = roundFindings.FirstOrDefault(own =>
                FindingEvidenceExecutionClassifier.Classify(task, own, candidateSha) ==
                    FindingEvidenceExecutionState.PendingExecution &&
                (string.Equals(own.StableId, finding.StableId, StringComparison.Ordinal) ||
                 finding.EvidenceRequest is { Selections.Count: > 0 } targetRequest &&
                 targetRequest.Selections.All(selection => own.EvidenceRequest!.Selections.Any(ownSelection =>
                     string.Equals(ownSelection.TestProject, selection.TestProject, StringComparison.Ordinal) &&
                     string.Equals(ownSelection.TestClass, selection.TestClass, StringComparison.Ordinal)))));
            if (coveringRequest is null)
            {
                return false;
            }
        }

        ownRequests = roundFindings
            .Where(finding => FindingEvidenceExecutionClassifier.Classify(task, finding, candidateSha) ==
                FindingEvidenceExecutionState.PendingExecution)
            .DistinctBy(finding => FindingEvidenceExecutionClassifier.BuildRequestIdentity(finding.EvidenceRequest!))
            .ToArray();
        findingIds = targets.Select(item => item.Finding.StableId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        return true;
    }

    private static bool HasTypedEvidenceRequest(ReviewFinding finding) =>
        AcceptanceOwnedFindingCarry.HasTypedEvidenceRequest(finding);

    private static bool TryReadRejectedDispatchHead(string stderr, out string head)
    {
        head = string.Empty;
        const string prefix = "Developer/Tester dispatch did not produce required relevant file-change evidence. ";
        var line = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        if (line is null)
        {
            return false;
        }
        const string headMarker = "; head=";
        var start = line.IndexOf(headMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }
        start += headMarker.Length;
        var end = line.IndexOf(';', start);
        if (end <= start)
        {
            return false;
        }
        head = line[start..end].Trim();
        return head.Length > 0 && head.All(Uri.IsHexDigit) &&
            line.Contains("; worktree=clean;", StringComparison.Ordinal);
    }

    private static string BuildDispatchFailureMessage(
        DispatchOutcome outcome,
        TaskSpec task,
        TaskVerificationRecord verification,
        out ProgressFailurePayload failure)
    {
        var rule = TaskOutcomeClassifier.TryExtractRule(outcome.ClassifierReceipt) ??
            TaskOutcomeRules.UnknownFailure.Token;
        failure = new(ProgressKind.TaskFailed.ToString(), rule,
            DispatchContractDiagnostic.ExtractEvidence(verification.StandardError, rule));
        if (!string.Equals(
                rule,
                TaskOutcomeRules.RequiredFileChangeEvidenceMissing.Token,
                StringComparison.Ordinal))
        {
            if (DispatchContractDiagnostic.TryExtract(verification.StandardError, rule, out var contractDiagnostic))
            {
                return $"Dispatch failed: rule={rule}: {contractDiagnostic} Command: {task.LastDispatch!.Command}";
            }

            var exitCode = outcome.ExitCode != 0 &&
                (string.Equals(rule, TaskOutcomeRules.SilentLaunchFailure.Token, StringComparison.Ordinal) ||
                 string.Equals(rule, TaskOutcomeRules.UnknownFailure.Token, StringComparison.Ordinal))
                    ? $"; exit code {outcome.ExitCode}"
                    : string.Empty;
            return $"Dispatch failed: rule={rule}{exitCode}: {task.LastDispatch!.Command}";
        }

        var dispatch = task.LastDispatch;
        var testsStatus = WorkerResultBlockers.TryGetTestsStatus(verification, out var parsedTestsStatus)
            ? parsedTestsStatus.ToString()
            : WorkerResultBlockers.TestsStatus.Unknown.ToString();
        var blockersStatus = WorkerResultBlockers.TryGetBlockersStatus(verification, out var parsedBlockersStatus)
            ? parsedBlockersStatus.ToString()
            : WorkerResultBlockers.BlockersStatus.Unknown.ToString();
        var missingChangeEvidence = string.Equals(
            rule,
            TaskOutcomeRules.RequiredFileChangeEvidenceMissing.Token,
            StringComparison.Ordinal);
        var hasRejectionDiagnostic = DispatchRejectionDiagnosticMarker.TryParse(
            verification.StandardError,
            out var verificationRecognized,
            out var rejectionReason,
            out var postDispatchCommits,
            out var changedPaths);
        var reason = hasRejectionDiagnostic ? rejectionReason : rule;
        var detail = BuildDispatchRejectionDetail(outcome, verification, missingChangeEvidence, verificationRecognized);
        var baselineHead = string.IsNullOrWhiteSpace(dispatch?.BaseCommit) ? "unknown" : dispatch.BaseCommit;

        return $"DISPATCH_REJECTED role={task.RequiredRole} task={task.Id.Value} " +
            $"worktree={QuoteDispatchDiagnosticValue(verification.WorkingDirectory)} " +
            $"dispatched_at={(dispatch?.DispatchedAt ?? verification.DispatchStartedAt ?? verification.CompletedAt):O} " +
            $"baseline_head={FormatDispatchDiagnosticAtom(baselineHead)} " +
            $"post_dispatch_commits={(hasRejectionDiagnostic ? postDispatchCommits.ToString() : "unknown")} " +
            $"changed_paths={FormatDispatchDiagnosticAtom(hasRejectionDiagnostic ? changedPaths : "unknown")} " +
            $"tests_status={testsStatus} blockers={blockersStatus} " +
            $"verification_recognized={(hasRejectionDiagnostic ? verificationRecognized.ToString().ToLowerInvariant() : "unknown")} " +
            $"reason={reason} detail={QuoteDispatchDiagnosticValue(detail)}";
    }

    private static string BuildDispatchRejectionDetail(
        DispatchOutcome outcome,
        TaskVerificationRecord verification,
        bool missingChangeEvidence,
        bool verificationRecognized)
    {
        if (!missingChangeEvidence)
        {
            return string.IsNullOrWhiteSpace(outcome.EvidenceSummary)
                ? "dispatch outcome was rejected"
                : outcome.EvidenceSummary;
        }

        if (verificationRecognized)
        {
            return "recognized verification evidence but no relevant post-dispatch file change was recorded";
        }

        return WorkerResultBlockers.TryFindTests(verification, out var tests)
            ? $"{tests} matched no accepted verification pattern"
            : "no structured tests value or accepted verification pattern was present";
    }

    private static string FormatDispatchDiagnosticAtom(string value) =>
        value.All(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' or '/' or ',')
            ? value
            : QuoteDispatchDiagnosticValue(value);

    private static string QuoteDispatchDiagnosticValue(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)}\"";

    private static TimeSpan BuildProviderConnectivityBackoff(int attempt)
    {
        return TimeSpan.FromMinutes(Math.Clamp(attempt, 1, ProviderConnectivityRetryLimit));
    }

    private static TimeSpan BuildProviderInterruptionBackoff(int attempt)
    {
        return TimeSpan.FromMinutes(Math.Clamp(attempt, 1, ProviderInterruptionRetryLimit));
    }

    private static bool IsDuplicateDispatchExecutionResult(
        TaskVerificationRecord latestVerification,
        TaskVerificationRecord verification)
    {
        return string.Equals(latestVerification.Command, verification.Command, StringComparison.Ordinal) &&
            string.Equals(latestVerification.WorkingDirectory, verification.WorkingDirectory, StringComparison.OrdinalIgnoreCase) &&
            latestVerification.ExitCode == verification.ExitCode &&
            string.Equals(latestVerification.StandardOutput, verification.StandardOutput, StringComparison.Ordinal) &&
            string.Equals(latestVerification.StandardError, verification.StandardError, StringComparison.Ordinal) &&
            latestVerification.CompletedAt == verification.CompletedAt &&
            latestVerification.ProviderFailureKind == verification.ProviderFailureKind;
    }

    private bool TryFailWorkerResultBlocker(
        GoalId goalId,
        TaskSpec task,
        TaskVerificationRecord verification,
        bool enforceFailureEvidenceRule)
    {
        var goal = GetGoal(goalId);
        if (verification.WorkerResultPresent &&
            task.RequiredRole == AgentRole.Reviewer &&
            WorkerResultBlockers.TryFindBlockedAtCapVerdict(verification, out _) &&
            task.LastDispatch?.ReviewRetryCap is not { IsAtCap: true })
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                "Reviewer WORKER_RESULT verdict rejected: blocked-at-cap is only valid when the system-owned dispatch receipt is at the configured review-retry cap.");
            return true;
        }

        if (verification.ReviewFindingContractViolation is { } violation)
        {
            var startedAt = task.LastProcess?.StartedAt ??
                task.LastDispatch?.DispatchedAt ??
                verification.CompletedAt;
            var reviewerWallMilliseconds = Math.Max(
                0,
                (long)(verification.CompletedAt - startedAt).TotalMilliseconds);
            Append(
                goal,
                task.Id,
                ProgressKind.ReviewFindingContractViolationRecorded,
                $"Review finding contract violation recorded: code={violation.Code}; " +
                $"prior_stable_id={violation.PriorStableId ?? "none"}; " +
                $"submitted_stable_id={violation.SubmittedStableId ?? "none"}; " +
                $"prior_location={violation.PriorLocation?.ToString() ?? "none"}; " +
                $"submitted_location={violation.SubmittedLocation?.ToString() ?? "none"}; " +
                $"reviewer_wall_ms={reviewerWallMilliseconds}.");

            if (task.RequiredRole == AgentRole.Tester &&
                !(ReviewFindingConvergence.IsRejectedIdentityTransitionRound(violation) &&
                  verification.MergedReviewFindings is not null))
            {
                ReportWorkerTaskProgress(
                    goalId,
                    task.Id,
                    WorkTaskStatus.Failed,
                    $"Tester WORKER_RESULT structured findings invalid: {violation.Message}");
                return true;
            }

            if (task.RequiredRole == AgentRole.Reviewer && violation.Code is
                ReviewFindingConvergence.OmittedOpenFindingViolationCode or ReviewFindingConvergence.FindingFormatViolationCode)
            {
                ReportWorkerTaskProgress(
                    goalId,
                    task.Id,
                    WorkTaskStatus.Failed,
                    $"Reviewer WORKER_RESULT structured findings invalid: {violation.Message}");
                return true;
            }
        }

        var attestationDiagnostic = ReviewerCriteriaAttestation.Evaluate(
            goal, task, verification, _clock, (g, t, k, m) => Append(g, t, k, m), out var nonPassingCriteriaDiagnostic);
        if (attestationDiagnostic is not null)
        {
            ReportWorkerTaskProgress(goalId, task.Id, WorkTaskStatus.Failed, attestationDiagnostic);
            return true;
        }

        IReadOnlyList<ReviewFinding> mergedFindings = verification.MergedReviewFindings ?? [];
        if (verification.WorkerResultPresent &&
            task.RequiredRole == AgentRole.Reviewer &&
            verification.MergedReviewFindings is null &&
            !TryBuildMergedReviewFindingState(
                goal,
                task,
                verification,
                task.LastDispatch?.ReviewRetryCap,
                out mergedFindings,
                out var findingDiagnostic,
                out _,
                out _,
                out _,
                out _))
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"Reviewer WORKER_RESULT structured findings invalid: {findingDiagnostic}");
            return true;
        }

        ReviewFindings.TryGetEffectiveOpenFindings(
            mergedFindings,
            goal.EffectiveAcceptanceCriteriaCorrections,
            out _,
            out var suppressedFindings);
        if (verification.WorkerResultPresent &&
            task.RequiredRole is AgentRole.Reviewer or AgentRole.Tester)
        {
            foreach (var item in suppressedFindings)
            {
                var capAudit = task.LastDispatch?.ReviewRetryCap is { IsAtCap: true } cap
                    ? $" review_cap={cap.Round}/{cap.StopRound}; candidate_sha={verification.ReviewedCommit ?? "missing"}; override=operator-waiver."
                    : string.Empty;
                Append(
                    goal,
                    task.Id,
                    ProgressKind.TaskNote,
                    $"Suppressed {task.RequiredRole} structured finding matching operator criteria correction: stable_id={item.Finding.StableId}; finding: {item.Finding.Description}; superseded criterion: {item.Correction.SupersededCriterion}; correction recorded {item.Correction.RecordedAt:u} by {item.Correction.Actor}.{capAudit}");
            }
        }

        var openBlockingFindings = ReviewFindings.GetOpenBlockingFindings(
            mergedFindings,
            goal.EffectiveAcceptanceCriteriaCorrections);
        var (workerBlockingFindings, carriedFindings) = AcceptanceOwnedFindingCarry.GetWorkerBlockingFindings(
            goal, task, verification, openBlockingFindings, message => Append(goal, task.Id, ProgressKind.TaskNote, message));
        if (verification.WorkerResultPresent &&
            task.RequiredRole == AgentRole.Reviewer &&
            workerBlockingFindings.Length > 0)
        {
            var openIds = string.Join(
                ", ",
                workerBlockingFindings.Select(finding => finding.StableId));
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"Reviewer WORKER_RESULT verdict rejected: merged structured finding state still has open blocking stable_id(s): {openIds}.");
            return true;
        }

        if (nonPassingCriteriaDiagnostic is not null)
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                nonPassingCriteriaDiagnostic);
            return true;
        }

        // A non-pass verdict is required by the worker contract when a blocking
        // finding remains. Its authoritative owner determines whether another
        // worker correction can resolve it.
        var onlyAuthoritativelyDeferredBlockingFindings =
            openBlockingFindings.Count > 0 && workerBlockingFindings.Length == 0;
        if (verification.WorkerResultPresent &&
            task.RequiredRole == AgentRole.Reviewer &&
            !WorkerResultBlockers.TryFindPassVerdict(verification) &&
            !onlyAuthoritativelyDeferredBlockingFindings)
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                "Reviewer WORKER_RESULT verdict rejected: zero open blocking structured findings requires verdict: pass.");
            return true;
        }

        // A Tester/Reviewer can report its mandatory blocker text while the
        // authoritative structured finding is already bound to an off-worker owner.
        // The binding, not the prose, is what makes this a deferral.  Keep raw
        // blockers load-bearing whenever any substantive worker finding remains.
        if (!onlyAuthoritativelyDeferredBlockingFindings &&
            WorkerResultBlockers.TryFindTesterWorkerResultBlocker(task, verification, out var testerBlocker))
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"Tester WORKER_RESULT reported blocker: {testerBlocker}; same Tester retry or operator action required.");
            return true;
        }

        if (verification.WorkerResultPresent &&
            task.RequiredRole == AgentRole.Tester &&
            workerBlockingFindings.Length > 0)
        {
            var openIds = string.Join(
                ", ",
                workerBlockingFindings.Select(finding => finding.StableId));
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"Tester WORKER_RESULT rejected: merged structured finding state still has open blocking stable_id(s): {openIds}; automatic ownership routing required.");
            return true;
        }

        if (!onlyAuthoritativelyDeferredBlockingFindings &&
            verification.Succeeded &&
            task.RequiredRole == AgentRole.Reviewer &&
            !WorkerResultBlockers.IsAdvisoryNoChangeContractBlocker(task, verification) &&
            WorkerResultBlockers.TryFindHardFailureBlocker(verification, out var blocker))
        {
            if (TrySuppressSupersededReviewerBlocker(goal, task, blocker, out var effectiveBlocker))
            {
                if (string.IsNullOrWhiteSpace(effectiveBlocker))
                {
                    return false;
                }

                blocker = effectiveBlocker;
            }

            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"Reviewer WORKER_RESULT reported blocker: {blocker}");
            return true;
        }

        if (enforceFailureEvidenceRule && !(onlyAuthoritativelyDeferredBlockingFindings && carriedFindings.Length > 0) &&
            task.RequiredRole != AgentRole.Reviewer &&
            !WorkerResultBlockers.IsAdvisoryNoChangeContractBlocker(task, verification) &&
            WorkerResultBlockers.TryFindHardFailureBlocker(verification, out blocker))
        {
            ReportWorkerTaskProgress(
                goalId,
                task.Id,
                WorkTaskStatus.Failed,
                $"WORKER_RESULT reported blocker: {blocker}");
            return true;
        }

        return false;
    }

    // Only the conductor's deterministic full gate calls the success path.
    // Failure records acceptance ownership without reopening a paid worker task.
    internal void RecordCarriedAcceptanceFindingGateOutcome(
        GoalId goalId, string? candidateSha, bool passed, string source)
    {
        var goal = GetGoal(goalId);
        foreach (var stableId in AcceptanceOwnedFindingCarry.GetOpenCarried(goal, candidateSha))
        {
            Append(goal, null, ProgressKind.TaskNote, passed
                ? AcceptanceOwnedFindingCarry.ClosureNote(stableId, candidateSha!, source)
                : $"Acceptance gate failed for carried finding: stable_id={Uri.EscapeDataString(stableId)}; candidate_sha={candidateSha}; owner=Acceptance; finding remains open.");
        }
    }

    public IReadOnlyList<ReviewFinding> GetOpenAdvisoryReviewFindings(GoalId goalId)
    {
        var goal = GetGoal(goalId);
        var finalReviewRecord = goal.Tasks
            .Where(task =>
                task.RequiredRole == AgentRole.Reviewer &&
                task.Status == WorkTaskStatus.Completed)
            .Select(task => task.LastVerification)
            .OfType<TaskVerificationRecord>()
            .OrderBy(verification => verification.CompletedAt)
            .LastOrDefault();

        return finalReviewRecord?.GetOpenAdvisoryFindings(goal.EffectiveAcceptanceCriteriaCorrections) ?? [];
    }

    private TaskVerificationRecord PrepareReviewFindingRecord(
        Goal goal,
        TaskSpec task,
        TaskVerificationRecord verification)
    {
        if (!WorkerResultBlockers.AssessSubscriptionVerification(task, verification).AllowsCompletion ||
            !verification.WorkerResultPresent ||
            task.RequiredRole is not (AgentRole.Reviewer or AgentRole.Tester))
        {
            return verification;
        }

        if (task.RequiredRole == AgentRole.Tester &&
            !WorkerResultBlockers.TryFindReviewFindingRound(verification, out _, out _, task.RequiredRole))
        {
            // Structured Tester findings are opt-in so existing Tester workers remain compatible.
            // When present they use the same stable-identity ledger as Reviewer findings.
            return verification;
        }

        WorkerResultBlockers.TryFindReviewFindingRound(
            verification, out var submittedRound, out _, out var advisoryRejections, out _, task.RequiredRole);
        foreach (var rejection in advisoryRejections)
        {
            var warning = ReviewFindingParseRejectionNote.BuildAdvisoryWarning(task.RequiredRole, rejection);
            var recordedForDispatch = goal.Timeline.Reverse()
                .TakeWhile(evt => evt.TaskId != task.Id || evt.Kind != ProgressKind.TaskDispatchRecorded)
                .Any(evt => evt.TaskId == task.Id && evt.Kind == ProgressKind.TaskNote && evt.Message == warning);
            if (!recordedForDispatch)
                Append(goal, task.Id, ProgressKind.TaskNote, warning);
        }

        if (!TryBuildMergedReviewFindingState(
                goal,
                task,
                verification,
                task.LastDispatch?.ReviewRetryCap,
                out var mergedFindings,
                out var diagnostic,
                out var violation,
                out var identityTransitionSalvaged,
                out var canonicalizations,
                out var resolvedTouchedAnchorId))
        {
            if ((violation is null || violation.Code == ReviewFindingConvergence.FindingFormatViolationCode) &&
                !string.IsNullOrWhiteSpace(diagnostic))
            {
                Append(
                    goal,
                    task.Id,
                    ProgressKind.TaskNote,
                    ReviewFindingParseRejectionNote.Build(task.RequiredRole, verification, diagnostic));
            }

            return verification with
            {
                ReviewFindingContractViolation = violation,
                MergedReviewFindings = ReviewFindingRoundSalvage.SelectRejectedLedger(
                    violation, identityTransitionSalvaged, submittedRound, mergedFindings,
                    goal.EffectiveAcceptanceCriteriaCorrections)
            };
        }

        foreach (var canonicalization in canonicalizations)
        {
            Append(
                goal,
                task.Id,
                ProgressKind.TaskNote,
                $"Canonicalized {task.RequiredRole} finding identity at exact anchor {canonicalization.Anchor}: " +
                $"submitted_stable_id={canonicalization.SubmittedStableId}; " +
                $"canonical_stable_id={canonicalization.PriorStableId}.");
        }

        if (resolvedTouchedAnchorId is not null)
        {
            Append(goal, task.Id, ProgressKind.TaskNote,
                $"Resolved {task.RequiredRole} finding stable_id={resolvedTouchedAnchorId} at its prior touched anchor after a passing worker result.");
        }

        return verification with { MergedReviewFindings = mergedFindings };
    }

    private static bool TryBuildMergedReviewFindingState(
        Goal goal,
        TaskSpec task,
        TaskVerificationRecord currentVerification,
        ReviewRetryCapReceipt? reviewRetryCap,
        out IReadOnlyList<ReviewFinding> state,
        out string diagnostic,
        out ReviewFindingContractViolation? violation,
        out bool identityTransitionSalvaged,
        out IReadOnlyList<ReviewFindingIdentityCanonicalization> canonicalizations,
        out string? resolvedTouchedAnchorId)
    {
        state = [];
        diagnostic = string.Empty;
        violation = null;
        identityTransitionSalvaged = false;
        canonicalizations = [];
        resolvedTouchedAnchorId = null;
        var role = task.RequiredRole;
        var latestFindingOccurrences = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        string? lastAcceptedReviewedCommit = null;
        var historicalVerifications = goal.Tasks
            .Where(candidate => candidate.RequiredRole == role)
            .SelectMany(candidate => candidate.VerificationHistory.Where(record =>
                WorkerResultBlockers.AssessStoredSubscriptionVerification(candidate, record).AllowsCompletion))
            .Where(candidate => !ReferenceEquals(candidate, currentVerification));
        var evidenceReceipts = historicalVerifications
            .Append(currentVerification)
            .SelectMany(candidate => candidate.FindingEvidenceReceipts ?? [])
            .ToArray();
        foreach (var verification in historicalVerifications
            .Append(currentVerification)
            .OrderBy(candidate => candidate.CompletedAt))
        {
            var isCurrentRound = ReferenceEquals(verification, currentVerification);
            if (!isCurrentRound && !ShouldReplayStoredReviewFindingRound(verification))
            {
                // The durable violation marks this worker-authored round as rejected. Replaying it would
                // let an invalid structural transition mutate the accepted ledger.
                continue;
            }

            if (!WorkerResultBlockers.TryFindReviewFindingRound(
                    verification, out var round, out var parseDiagnostic, out var advisoryRejections, out var formatViolation, role))
            {
                if (isCurrentRound)
                {
                    diagnostic = parseDiagnostic;
                    violation = formatViolation;
                    return false;
                }

                continue;
            }

            try
            {
                if (isCurrentRound && role is (AgentRole.Tester or AgentRole.Reviewer))
                {
                    var missingRequest = round.Findings.FirstOrDefault(finding =>
                        finding.State == ReviewFindingState.Open &&
                        finding.Severity == FindingSeverity.Blocking &&
                        finding.Category == FindingCategory.TestEvidence &&
                        finding.EvidenceRequest is null);
                    if (missingRequest is not null)
                    {
                        var code = $"ERR_{role.ToString().ToUpperInvariant()}_TEST_EVIDENCE_REQUEST_MISSING";
                        var message = $"stable_id={missingRequest.StableId} requires evidence_request:{{selections:[{{test_project,test_class}}]}} on an open blocking test-evidence finding.";
                        throw new ReviewFindingConvergenceException(code, state.Count, state.Count, message,
                            new ReviewFindingContractViolation(code, message,
                                SubmittedStableId: missingRequest.StableId,
                                SubmittedLocation: missingRequest.Location));
                    }
                }

                state = ReviewFindingRoundRecording.Apply(state, round, verification, isCurrentRound, advisoryRejections,
                    task, reviewRetryCap, goal.EffectiveAcceptanceCriteriaCorrections, evidenceReceipts,
                    out var roundCanonicalizations, out var roundResolvedTouchedAnchorId);
                if (isCurrentRound)
                {
                    canonicalizations = roundCanonicalizations;
                    resolvedTouchedAnchorId = roundResolvedTouchedAnchorId;
                }

                var conductorOutcomes = (verification.MergedReviewFindings ?? [])
                    .Where(finding => finding.EvidenceOutcome is not null)
                    .ToDictionary(finding => finding.StableId, StringComparer.Ordinal);
                state = state
                    .Select(finding => conductorOutcomes.TryGetValue(finding.StableId, out var authoritative)
                        ? finding with
                        {
                            EvidenceRequest = authoritative.EvidenceRequest ?? finding.EvidenceRequest,
                            EvidenceOutcome = authoritative.EvidenceOutcome
                        }
                        : finding)
                    .ToArray();
                foreach (var finding in round.Findings.Where(finding =>
                             verification.ReviewFindingContractViolation is not { } rejectedTransition ||
                             (!ReviewFindingConvergence.IsRejectedCapResolutionTransition(rejectedTransition, finding.StableId) &&
                              !ReviewFindingConvergence.IsRejectedIdentityTransition(rejectedTransition, finding.StableId))))
                {
                    latestFindingOccurrences[finding.StableId] = verification.CompletedAt;
                }
                state = ApplyHumanInputSupersedeFindingResolutions(goal, state, latestFindingOccurrences);
                if (!string.IsNullOrWhiteSpace(verification.ReviewedCommit))
                {
                    lastAcceptedReviewedCommit = verification.ReviewedCommit.Trim();
                }
            }
            catch (ReviewFindingConvergenceException ex)
            {
                // Reject only the round being recorded. A HISTORICAL round that cannot be folded was already
                // rejected when it was recorded; replaying it must not block every later review from being
                // evaluated, and must not report a stale violation as though it described the new submission.
                if (ReviewFindingConvergence.CanCanonicalizeIdentityTransitions(ex.Violation) &&
                    SameNonEmptyReviewedCommit(lastAcceptedReviewedCommit, verification.ReviewedCommit))
                {
                    var priorState = state;
                    if (isCurrentRound && role == AgentRole.Reviewer)
                    {
                        try
                        {
                            if (reviewRetryCap is { IsAtCap: true })
                            {
                                ReviewFindingConvergence.ValidateResolutionAtCap(
                                    priorState,
                                    round,
                                    goal.EffectiveAcceptanceCriteriaCorrections,
                                    currentVerification.ReviewedCommit,
                                    evidenceReceipts);
                            }
                            else if (reviewRetryCap is null)
                            {
                                ReviewFindingConvergence.ValidateResolutionWithoutCapReceipt(
                                    priorState,
                                    round,
                                    goal.EffectiveAcceptanceCriteriaCorrections,
                                    currentVerification.ReviewedCommit,
                                    evidenceReceipts);
                            }
                        }
                        catch (ReviewFindingConvergenceException validationException)
                        {
                            if (ReviewFindingConvergence.IsRejectedCapResolutionRound(validationException.Violation))
                            {
                                try
                                {
                                    state = ReviewFindingConvergence.ApplyRejectedCapResolutionRound(
                                        priorState,
                                        round,
                                        validationException.Violation);
                                }
                                catch (ReviewFindingConvergenceException)
                                {
                                    // The filtered round can still contain the identity transition that
                                    // brought execution here. Preserve the accepted ledger and record the
                                    // original cap violation instead of discarding the whole verification.
                                    state = priorState;
                                }
                            }

                            diagnostic = $"{validationException.Code}: {validationException.Message}";
                            violation = validationException.Violation;
                            return false;
                        }
                    }

                    IReadOnlyList<ReviewFindingIdentityCanonicalization> identityCanonicalizations;
                    try
                    {
                        state = ReviewFindingConvergence.ApplyCanonicalizedIdentityTransitionRound(
                            priorState,
                            round,
                            ex.Violation,
                            out identityCanonicalizations);
                    }
                    catch (ReviewFindingConvergenceException canonicalizedRoundException)
                    {
                        // Canonicalizing the identity can expose a different invalid transition that the
                        // initial identity check intentionally evaluated first (for example, an untouched
                        // resolved-to-open transition). Retain the pre-round ledger and record that typed
                        // violation instead of letting the second exception discard the verification.
                        state = priorState;
                        if (isCurrentRound)
                        {
                            diagnostic = $"{canonicalizedRoundException.Code}: {canonicalizedRoundException.Message}";
                            violation = canonicalizedRoundException.Violation;
                            identityTransitionSalvaged = true;
                            return false;
                        }

                        continue;
                    }
                    var canonicalizedOutcomes = (verification.MergedReviewFindings ?? [])
                        .Where(finding => finding.EvidenceOutcome is not null)
                        .ToDictionary(finding => finding.StableId, StringComparer.Ordinal);
                    state = state
                        .Select(finding => canonicalizedOutcomes.TryGetValue(finding.StableId, out var authoritative)
                            ? finding with
                            {
                                EvidenceRequest = authoritative.EvidenceRequest ?? finding.EvidenceRequest,
                                EvidenceOutcome = authoritative.EvidenceOutcome
                            }
                            : finding)
                        .ToArray();
                    foreach (var finding in round.Findings)
                    {
                        latestFindingOccurrences[finding.StableId] = verification.CompletedAt;
                    }
                    state = ApplyHumanInputSupersedeFindingResolutions(goal, state, latestFindingOccurrences);
                    if (isCurrentRound)
                    {
                        canonicalizations = identityCanonicalizations;
                        return true;
                    }

                    lastAcceptedReviewedCommit = verification.ReviewedCommit!.Trim();
                    continue;
                }

                if (isCurrentRound)
                {
                    if (ReviewFindingConvergence.IsRejectedCapResolutionRound(ex.Violation))
                    {
                        var priorState = state;
                        try
                        {
                            state = ReviewFindingConvergence.ApplyRejectedCapResolutionRound(
                                priorState,
                                round,
                                ex.Violation);
                        }
                        catch (ReviewFindingConvergenceException)
                        {
                            // Keep the original typed cap violation authoritative if applying the valid
                            // subset exposes another invalid transition.
                            state = priorState;
                        }
                    }

                    if (ReviewFindingConvergence.IsRejectedIdentityTransitionRound(ex.Violation) &&
                        ((!string.IsNullOrWhiteSpace(lastAcceptedReviewedCommit) &&
                          !string.IsNullOrWhiteSpace(verification.ReviewedCommit)) ||
                         ReviewFindingRoundSalvage.IsAdvisoryOnlyIdentityMove(state, round, ex.Violation)))
                    {
                        var priorState = state;
                        try
                        {
                            state = ReviewFindingRoundSalvage.ApplyIdentityRejectedRound(
                                priorState, round, ex.Violation, role, reviewRetryCap,
                                goal.EffectiveAcceptanceCriteriaCorrections,
                                currentVerification.ReviewedCommit, evidenceReceipts, out var salvagedViolation);
                            diagnostic = $"{salvagedViolation.Code}: {salvagedViolation.Message}";
                            violation = salvagedViolation;
                            identityTransitionSalvaged = true;
                            return false;
                        }
                        catch (ReviewFindingConvergenceException salvagedRoundException)
                        {
                            // Preserve the accepted ledger if salvage exposes another invalid transition.
                            state = priorState;
                            diagnostic = $"{salvagedRoundException.Code}: {salvagedRoundException.Message}";
                            violation = salvagedRoundException.Violation;
                            identityTransitionSalvaged = true;
                            return false;
                        }
                    }

                    diagnostic = $"{ex.Code}: {ex.Message}";
                    violation = ex.Violation;
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SameNonEmptyReviewedCommit(string? prior, string? current) =>
        !string.IsNullOrWhiteSpace(prior) &&
        !string.IsNullOrWhiteSpace(current) &&
        string.Equals(prior.Trim(), current.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool ShouldReplayStoredReviewFindingRound(TaskVerificationRecord verification) =>
        verification.ReviewFindingContractViolation is not { } violation ||
        ReviewFindingConvergence.IsRejectedCapResolutionRound(violation) ||
        (ReviewFindingConvergence.IsRejectedIdentityTransitionRound(violation) &&
         verification.MergedReviewFindings is not null);

    private static string BuildCompletionMessageWithAdvisoryBlocker(
        string message,
        TaskSpec task,
        TaskVerificationRecord verification)
    {
        return (WorkerResultBlockers.TryFindAdvisoryBlocker(verification, out var blocker) ||
                (WorkerResultBlockers.IsAdvisoryNoChangeContractBlocker(task, verification) &&
                 WorkerResultBlockers.TryFindBlocker(verification, out blocker)))
            ? $"{message}; advisory WORKER_RESULT blocker: {blocker}"
            : message;
    }

    public void RecordDispatchBaseCommit(GoalId goalId, TaskId taskId, string baseCommit, WorkerBuildScopeIdentity? buildScope = null) =>
        GetTask(goalId, taskId).SetDispatchBaseCommit(baseCommit, buildScope);

    public void RecordDispatchResultCommit(GoalId goalId, TaskId taskId, string resultCommit) =>
        GetTask(goalId, taskId).SetDispatchResultCommit(resultCommit);

    public void RecordDispatchSandboxLowIntegrity(GoalId goalId, TaskId taskId, bool sandboxLowIntegrity) =>
        GetTask(goalId, taskId).SetDispatchSandboxLowIntegrity(sandboxLowIntegrity);

    public void RecordDispatchSpawnReceipt(
        GoalId goalId,
        TaskId taskId,
        string command,
        string? providerSessionId,
        string? worktreeHeadSha,
        string? dirtyStateHash) =>
        GetTask(goalId, taskId).SetDispatchSpawnReceipt(command, providerSessionId, worktreeHeadSha, dirtyStateHash);

    public void RecordDispatchProviderSessionId(GoalId goalId, TaskId taskId, string providerSessionId) =>
        GetTask(goalId, taskId).SetDispatchProviderSessionId(providerSessionId);

    public void RetireDispatchProviderSession(GoalId goalId, TaskId taskId, DateTimeOffset retiredAt) =>
        GetTask(goalId, taskId).RetireDispatchProviderSession(retiredAt);

    public void RecordDispatchContextPackageReceipt(
        GoalId goalId,
        TaskId taskId,
        DateTimeOffset dispatchedAt,
        WorkerContextPackageReceipt receipt) =>
        GetTask(goalId, taskId).SetDispatchContextPackageReceipt(dispatchedAt, receipt);

    public void RecordDispatchProviderUsage(
        GoalId goalId,
        TaskId taskId,
        DateTimeOffset dispatchedAt,
        DispatchProviderUsage usage) =>
        GetTask(goalId, taskId).SetDispatchProviderUsage(dispatchedAt, usage);

    internal bool ReplaceDispatchClaudeApiHoldIdentity(
        GoalId goalId, TaskId taskId, DateTimeOffset dispatchedAt, string identity) =>
        GetTask(goalId, taskId).TryReplaceDispatchClaudeApiHoldIdentity(dispatchedAt, identity);

    public void RecordTaskDispatch(
        GoalId goalId,
        TaskId taskId,
        TaskDispatchRecord dispatch,
        bool allowPendingRecordedDispatchRefresh = false)
    {
        var goal = GetGoal(goalId);
        EnsureGoalCanResumeWork(goal);
        var task = goal.FindTask(taskId);

        this.EnsurePlannerOperatorEvidenceReady(goalId, taskId);

        if (task.LastVerification?.Succeeded is true)
        {
            throw new InvalidOperationException($"Task '{taskId}' already has passing verification; retry the task before dispatching it again.");
        }

        if (task.Status != WorkTaskStatus.Assigned &&
            !(allowPendingRecordedDispatchRefresh &&
                task.Status == WorkTaskStatus.Running &&
                task.LastDispatch is not null &&
                task.LastProcess is null))
        {
            throw new InvalidOperationException($"Task '{taskId}' status is {task.Status}; retry or assign it before dispatching it again.");
        }

        PlannerRoundRecovery.EnsureDispatchAllowed(goal, task);
        dispatch.BriefVersion = goal.AuthoritativeBrief.Version;
        dispatch.BriefSnapshot = goal.Objective;
        dispatch.AssignedAgentId ??= task.AssignedAgentId?.Value;
        dispatch.ConductorRoutingRevision = task.ConductorRoutingRevision;
        dispatch.GoalId = goalId;
        dispatch = dispatch with
        {
            PlannerEvidenceCriteriaVersionHash = task.RequiredRole == AgentRole.Planner
                ? EffectiveAcceptanceCriteriaVersion.ComputeForGoal(goal) : null,
            CandidateIdentity = dispatch.CandidateIdentity ?? ResolveCandidateIdentity(goal),
            PreDispatchIntegrationReceipt = task.PendingPreDispatchIntegrationReceipt ??
                (allowPendingRecordedDispatchRefresh ? task.LastDispatch?.PreDispatchIntegrationReceipt : null)
        };
        dispatch = dispatch with { InconclusiveRoundInputs = TesterInconclusiveRoundInputsReader.Capture(goal, task, dispatch.CandidateIdentity) };
        task.RecordDispatch(dispatch);
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Running), TaskStatusTransitionRecorder.RecordingRecordTaskDispatch);
        var target = DeriveWorkStatus(goal, IsReopenProtectedGoalStatus(goal.LifecycleStatus), goal.IsExplicitlyParked, workOccurred: true);
        if (target != goal.Status)
            GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(target), GoalStatusTransitionRecorder.RecordingRecordTaskDispatch);
        Append(goal, taskId, ProgressKind.TaskDispatchRecorded, $"Dispatched to {dispatch.WorkerName}{FormatDispatchTimelineModelSelection(dispatch)}: {dispatch.Command}");
    }

    public void RecordPreDispatchIntegrationReceipt(
        GoalId goalId,
        TaskId taskId,
        PreDispatchIntegrationReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (task.RequiredRole != AgentRole.Developer ||
            task.Status != WorkTaskStatus.Assigned ||
            !receipt.IsBoundTo(goalId, task))
        {
            throw new InvalidOperationException(
                $"Pre-dispatch integration receipt is not bound to assigned Developer retry '{taskId}'.");
        }

        task.RecordPreDispatchIntegrationReceipt(receipt);
    }

    public RetryAdmissionResult RecordPreparedRetryAdmission(
        GoalId goalId,
        TaskId taskId,
        RetryContextFingerprint fingerprint,
        PaidRouteClassification paidRoute,
        DateTimeOffset recordedAt,
        IReadOnlyList<ReviewFinding>? openBlockingFindings = null,
        string? reservationOwnerId = null,
        DateTimeOffset? reservationLeaseExpiresAt = null,
        bool reservationRecoveryConfirmed = false)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (task.LastDispatch is null)
            throw new InvalidOperationException("Retry admission requires the exact current prepared dispatch.");

        var result = RetryAdmissionPolicy.Evaluate(
            task,
            fingerprint,
            paidRoute,
            task.PendingRetryCause,
            task.LastDispatch.DispatchedAt,
            recordedAt,
            openBlockingFindings,
            reservationOwnerId,
            reservationLeaseExpiresAt,
            reservationRecoveryConfirmed);
        result = RetryAdmissionReceiptContext.Enrich(goal, task, task.LastDispatch, result);
        ApplyPreparedRetryAdmission(goalId, taskId, result);
        return result;
    }

    public void ApplyPreparedRetryAdmission(
        GoalId goalId,
        TaskId taskId,
        RetryAdmissionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (!task.RecordRetryAdmission(result.Receipt))
            return;

        ApplyPersistedRetryAdmissionOutcome(goalId, taskId, result);
    }

    public void ApplyPersistedRetryAdmissionOutcome(
        GoalId goalId,
        TaskId taskId,
        RetryAdmissionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);

        if (!result.AllowsProcessStart)
        {
            task.SetRetryAdmissionHold(result.Receipt.Route);
            if (result.Receipt.Route == RetryAdmissionRoute.ReservationLease)
            {
                if (result.Receipt.Cause == RetryCause.UnchangedContextRepeat)
                {
                    Append(
                        goal,
                        taskId,
                        ProgressKind.NoProgressRedispatchPrevented,
                    FormatNoProgressRedispatchDisposition(result.Receipt));
                    return;
                }

                Append(
                    goal,
                    null,
                    ProgressKind.GoalPolicyDecision,
                    $"retry-admission-route={result.Receipt.Route} receipt={result.Receipt.ReceiptId}; another owner holds the exact prepared dispatch until {result.Receipt.ReservationLeaseExpiresAt:O}.");
                return;
            }

            Append(
                goal,
                taskId,
                ProgressKind.NoProgressRedispatchPrevented,
                FormatNoProgressRedispatchDisposition(result.Receipt));
            ApplyRetryAdmissionRoute(goal, task, result.Receipt);
        }
    }

    private void ApplyRetryAdmissionRoute(Goal goal, TaskSpec heldTask, RetryAdmissionReceipt receipt)
    {
        var marker = $"retry-admission-route={receipt.Route} receipt={receipt.ReceiptId}";
        switch (receipt.Route)
        {
            case RetryAdmissionRoute.HumanClarification:
                RequestHumanInputDeduplicated(
                    goal.Id,
                    heldTask.Id,
                    $"Retry admission needs authoritative clarification before another paid attempt. {marker}",
                    HumanWaitKind.SpecClarification,
                    isAutoDefaultable: false,
                    isDismissible: false,
                    questionFingerprint: $"retry-admission:{receipt.Fingerprint.Value}:clarification",
                    blockerFingerprint: receipt.Fingerprint.Value,
                    recordDuplicateSuppression: false);
                break;
            case RetryAdmissionRoute.EnvironmentalHold:
                RequestHumanInputDeduplicated(
                    goal.Id,
                    heldTask.Id,
                    $"Retry admission is held for typed environment/provider recovery evidence. {marker}" + SandboxPreparationFailure.Suffix(heldTask),
                    HumanWaitKind.RecoveryChoice,
                    isAutoDefaultable: false,
                    isDismissible: false,
                    isExternallyBlocked: true,
                    questionFingerprint: $"retry-admission:{receipt.Fingerprint.Value}:environment:{receipt.PriorAttemptAt:O}",
                    blockerFingerprint: receipt.Fingerprint.Value,
                    recordDuplicateSuppression: false);
                break;
            case RetryAdmissionRoute.EvidenceLane:
                RoutePreventedRetryToRole(goal, heldTask, AgentRole.Tester, receipt, marker);
                break;
            case RetryAdmissionRoute.UpstreamImplementation:
                RoutePreventedRetryToRole(goal, heldTask, AgentRole.Developer, receipt, marker);
                break;
            case RetryAdmissionRoute.AcceptanceRegate:
                RoutePreventedRetryToAcceptanceRegate(goal, heldTask, receipt, marker);
                break;
            case RetryAdmissionRoute.ReservationLease:
                throw new InvalidOperationException("A reservation-lease observation must be handled before no-progress routing.");
            case RetryAdmissionRoute.SameRole:
                throw new InvalidOperationException("A prevented retry cannot route back to the same unchanged role context.");
            default:
                throw new InvalidOperationException($"Unsupported retry-admission route '{receipt.Route}'.");
        }
    }

    private void RecordRetryAdmissionRecoveryEvidence(
        Goal goal,
        TaskSpec task,
        HumanInputRequest request,
        DateTimeOffset answeredAt)
    {
        if (request.Kind != HumanWaitKind.RecoveryChoice ||
            string.IsNullOrWhiteSpace(request.BlockerFingerprint)) return;

        var prevented = GetRefusedUnstartedDispatch(task);
        if (prevented is null ||
            prevented.Route != RetryAdmissionRoute.EnvironmentalHold ||
            prevented.Fingerprint.Value != request.BlockerFingerprint) return;

        var identity = $"{prevented.ReceiptId}:recovery-evidence:{request.Id.Value}";
        var receiptId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        task.SetRetryAdmissionHold(null);
        task.RecordRetryAdmission(prevented with
        {
            ReceiptId = receiptId,
            Decision = RetryAdmissionDecision.RecoveryEvidence,
            RecordedAt = answeredAt
        });
        Append(goal, task.Id, ProgressKind.GoalPolicyDecision,
            $"retry-admission-recovery-evidence fingerprint={prevented.Fingerprint.Value} request={request.Id.Value}; next admission of this fingerprint is granted once.");
    }

    private static string FormatNoProgressRedispatchDisposition(RetryAdmissionReceipt receipt) =>
        $"NO_PROGRESS_REDISPATCH_PREVENTED fingerprint={receipt.Fingerprint.Value} cause={receipt.Cause} route={receipt.Route} " +
        $"attempt={receipt.LinkedDispatchAt:O} candidate_sha={receipt.CandidateSha ?? "unavailable"} " +
        $"stable_finding_ids={string.Join(",", receipt.StableFindingIds ?? [])} " +
        $"evidence_identities={string.Join(",", receipt.EvidenceIdentities ?? [])} " +
        $"evidence_identities_truncated={receipt.EvidenceIdentitiesTruncated.ToString().ToLowerInvariant()} " +
        $"task_must_change={receipt.RequiredTaskChangeId ?? "unavailable"}";

    private void RoutePreventedRetryToAcceptanceRegate(
        Goal goal,
        TaskSpec heldTask,
        RetryAdmissionReceipt receipt,
        string marker)
    {
        heldTask.SetRetryAdmissionHold(RetryAdmissionRoute.HumanClarification);
        RequestHumanInputDeduplicated(
            goal.Id,
            heldTask.Id,
            $"Retry admission selected acceptance re-gating, but a no-progress prevention cannot restore verification or mark work completed; operator review is required. {marker}",
            HumanWaitKind.RecoveryChoice,
            isAutoDefaultable: false,
            isDismissible: false,
            questionFingerprint: $"retry-admission:{receipt.Fingerprint.Value}:acceptance-regate",
            blockerFingerprint: receipt.Fingerprint.Value,
            recordDuplicateSuppression: false);
    }

    private void RoutePreventedRetryToRole(
        Goal goal,
        TaskSpec heldTask,
        AgentRole targetRole,
        RetryAdmissionReceipt receipt,
        string marker)
    {
        TaskSpec? SelectTarget(AgentRole role) => goal.Tasks
            .Where(candidate => candidate.Id != heldTask.Id && candidate.RequiredRole == role)
            .OrderBy(candidate => candidate.Status is WorkTaskStatus.Failed or WorkTaskStatus.Completed ? 0 : 1)
            .FirstOrDefault();
        var target = SelectTarget(targetRole);
        if (targetRole == AgentRole.Developer && (target is null || target.Status == WorkTaskStatus.Cancelled))
            target = SelectTarget(AgentRole.Tester);
        var usedRole = target is null || target.Status == WorkTaskStatus.Cancelled ? "unavailable" : target.RequiredRole.ToString();
        if (target is not null && target.Status is WorkTaskStatus.Failed or WorkTaskStatus.Completed)
        {
            ResetTaskForRetry(goal.Id, target, _clock.UtcNow, retryCause: receipt.Cause);
            Append(goal, target.Id, ProgressKind.TaskRetried, $"{marker}; routed from held task {heldTask.Id.Value}.");
        }
        else if (target is null || target.Status == WorkTaskStatus.Cancelled)
        {
            heldTask.SetRetryAdmissionHold(RetryAdmissionRoute.HumanClarification);
            RequestHumanInputDeduplicated(
                goal.Id,
                heldTask.Id,
                $"Retry admission requires {targetRole} work, but no actionable role-feasible target task exists. {marker}",
                HumanWaitKind.RecoveryChoice,
                isAutoDefaultable: false,
                isDismissible: false,
                questionFingerprint: $"retry-admission:{receipt.Fingerprint.Value}:missing-{targetRole}",
                blockerFingerprint: receipt.Fingerprint.Value,
                recordDuplicateSuppression: false);
        }

        Append(goal, null, ProgressKind.GoalPolicyDecision,
            $"{marker}; requestedRole={targetRole}; usedRole={usedRole}; targetTask={target?.Id.Value ?? "unavailable"}; heldTask={heldTask.Id.Value}.");
    }

    public void ReplacePreparedTaskDispatch(GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        dispatch.BriefVersion = task.LastDispatch?.BriefVersion ?? goal.AuthoritativeBrief.Version;
        dispatch.BriefSnapshot = task.LastDispatch?.BriefSnapshot ?? goal.Objective;
        task.ReplacePreparedDispatch(dispatch with { PlannerEvidenceCriteriaVersionHash = task.LastDispatch?.PlannerEvidenceCriteriaVersionHash });
    }

    private static string FormatDispatchTimelineModelSelection(TaskDispatchRecord dispatch)
    {
        if (string.IsNullOrWhiteSpace(dispatch.ProviderName) || string.IsNullOrWhiteSpace(dispatch.ModelName))
        {
            return string.Empty;
        }

        var lane = string.IsNullOrWhiteSpace(dispatch.DispatchLane)
            ? string.Empty
            : $" lane={dispatch.DispatchLane}";
        var reason = string.IsNullOrWhiteSpace(dispatch.ModelSelectionReason)
            ? string.Empty
            : $" ({dispatch.ModelSelectionReason})";
        return $" using {dispatch.ProviderName}/{dispatch.ModelName}{lane}{reason}";
    }

    public void RecordTaskProcessStarted(GoalId goalId, TaskId taskId, TaskProcessRecord process)
    {
        // A live process makes restoration to the pre-start boundary unsafe.
        _dispatchStartSnapshots.Remove(goalId);
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        TaskProcessStartRecording.Record(_eventWriter, goal.Id, task, process);
        var target = DeriveWorkStatus(goal, IsReopenProtectedGoalStatus(goal.Status), goal.IsExplicitlyParked, workOccurred: true);
        if (target != goal.Status)
            GoalStatusTransitionRecorder.Record(_eventWriter, goal.SetStatus(target), GoalStatusTransitionRecorder.RecordingRecordTaskProcessStarted);
        Append(goal, taskId, ProgressKind.TaskProcessStarted, $"Started process {process.ProcessId}: {process.Command}");
    }

    public void RecordCompletionBuildEvidence(GoalId goalId, TaskId taskId, CompletionBuildEvidenceOperation operation)
    {
        if (operation.GoalId != goalId.Value)
            throw new InvalidOperationException("Completion build evidence belongs to another goal.");
        GetTask(goalId, taskId).RecordCompletionBuildEvidence(operation);
    }

    public void RecordWorkerBuildProtocol(GoalId goalId, TaskId taskId, int version) =>
        GetTask(goalId, taskId).SetWorkerBuildProtocol(version);

    public void RecordWorkerBuildInvocation(GoalId goalId, TaskId taskId, WorkerBuildInvocation invocation)
    {
        if (invocation.GoalId != goalId.Value)
            throw new InvalidOperationException("Worker build invocation belongs to another goal.");
        GetTask(goalId, taskId).RecordWorkerBuildInvocation(invocation);
    }

    public void ReconcileWorkerBuildInvocations(GoalId goalId, TaskId taskId, IReadOnlyList<WorkerBuildInvocation> canonical)
    {
        if (canonical.Any(i => i.GoalId != goalId.Value))
            throw new InvalidOperationException("Canonical worker build history belongs to another goal.");
        GetTask(goalId, taskId).ReconcileWorkerBuildInvocations(canonical);
    }

    public void RecordTaskProcessRefreshed(
        GoalId goalId,
        TaskId taskId,
        TaskProcessRecord process,
        TaskVerificationRecord? verification,
        ProviderFailureKind providerFailureKind = ProviderFailureKind.Unknown)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        task.RecordProcess(process);

        if (verification is not null)
        {
            RecordDispatchExecutionResult(goalId, taskId, verification, providerFailureKind);
        }
    }

    internal void RecordHumanInputWorkerResultContradiction(
        GoalId goalId,
        TaskId taskId,
        HumanInputRequestId requestId,
        int completedRound,
        string? workerResultLogReference)
    {
        Append(
            GetGoal(goalId),
            taskId,
            ProgressKind.HumanInputWorkerResultContradiction,
            $"kind=human-input-worker-result-contradiction request={requestId.Value[..8]} " +
            $"round={completedRound} worker_result_log={workerResultLogReference ?? "unavailable"} " +
            "human_input=emitted blockers=none");
    }

    public void RecordTaskProcessGracefullyDetached(
        GoalId goalId,
        TaskId taskId,
        TaskProcessRecord process)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);
        if (task.Status != WorkTaskStatus.Running ||
            task.LastProcess is not { IsRunning: true } current ||
            current.ProcessId != process.ProcessId ||
            current.StartedAt != process.StartedAt)
        {
            throw new InvalidOperationException("Only the current running process attempt can be gracefully detached.");
        }

        if (!process.WasGracefullyDetachedByConductor || !process.IsRunning)
        {
            throw new InvalidOperationException("Gracefully detached process record must remain running and carry its detach marker.");
        }

        task.RecordProcess(process);
        Append(
            goal,
            taskId,
            ProgressKind.TaskNote,
            $"Gracefully detached process {process.ProcessId}; the process was detached and needs a conductor to be started to reconcile it.");
    }

    public void RecordTaskProcessCancelled(
        GoalId goalId,
        TaskId taskId,
        TaskProcessRecord process,
        CancellationCandidateEvidence? candidateEvidence = null)
    {
        var goal = GetGoal(goalId);
        var task = goal.FindTask(taskId);

        if (task.LastProcess is null)
        {
            throw new InvalidOperationException($"Task '{taskId}' has no background process to cancel.");
        }

        if (process.WasCancelled is false)
        {
            throw new InvalidOperationException("Cancelled process record must have WasCancelled set.");
        }

        candidateEvidence ??= CancellationCandidateEvidence.Indeterminate();
        var provenCancelledCandidate = ValidateCancelledCandidateEvidence(task, candidateEvidence);
        if (candidateEvidence.Kind == CancellationCandidateEvidenceKind.ConfirmedUnchanged &&
            provenCancelledCandidate is null)
        {
            candidateEvidence = CancellationCandidateEvidence.Indeterminate(
                "confirmed-unchanged evidence failed Core dispatch identity validation");
        }
        if (provenCancelledCandidate is not null)
        {
            task.SetDispatchResultCommit(provenCancelledCandidate);
        }

        task.RecordProcess(process);
        if (process.WasCancelledByConductor)
        {
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetConductorCancelledStatus(), TaskStatusTransitionRecorder.RecordingRecordTaskProcessCancelledConductor);
        }
        else
        {
            TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Cancelled), TaskStatusTransitionRecorder.RecordingRecordTaskProcessCancelled);
        }
        goal.RestoreAcceptanceFailureAfterRetryCancellation();
        Append(goal, taskId, ProgressKind.TaskCancelled, $"Cancelled process {process.ProcessId}: {process.Command}");
        Append(
            goal,
            taskId,
            ProgressKind.TaskNote,
            $"CANCELLATION_CANDIDATE_EVIDENCE kind={candidateEvidence.Kind}; candidate={candidateEvidence.CandidateSha ?? "unknown"}; " +
            $"reason={candidateEvidence.Reason}; git_receipt={candidateEvidence.GitReceipt}");
        ReconcileRetainedDownstreamTasks(goal, task, _clock.UtcNow, provenCancelledCandidate);
    }

    private static string? ValidateCancelledCandidateEvidence(
        TaskSpec task,
        CancellationCandidateEvidence evidence)
    {
        if (evidence.Kind != CancellationCandidateEvidenceKind.ConfirmedUnchanged)
        {
            return null;
        }

        var dispatch = task.LastDispatch;
        var candidate = evidence.CandidateSha?.Trim();
        return task.RequiredRole == AgentRole.Developer &&
               task.LatestRetryAt is not null &&
               dispatch is not null &&
               !string.IsNullOrWhiteSpace(candidate) &&
               !string.IsNullOrWhiteSpace(dispatch.BaseCommit) &&
               !string.IsNullOrWhiteSpace(dispatch.WorktreeHeadSha) &&
               !string.IsNullOrWhiteSpace(dispatch.DirtyStateHash) &&
               SameNonEmptyReviewedCommit(candidate, dispatch.BaseCommit) &&
               SameNonEmptyReviewedCommit(candidate, dispatch.WorktreeHeadSha)
            ? candidate
            : null;
    }

    private bool TryCompleteTaskWithPassingVerification(Goal goal, TaskSpec task, string message, bool allowPlannerArtifactPromotion = false)
    {
        if (!PassingVerificationCompletion.IsEligible(goal, task, _humanInputRequests.Values,
                allowPlannerArtifactPromotion, out var verification))
            return false;

        if (PassingVerificationCompletion.GetPlannerEvidenceBatch(task, verification) is { } acceptedBatch)
        {
            var diagnostic = PlannerEvidenceCompletion.ValidateProvenance(task, verification, out var acceptedBrief);
            diagnostic ??= ProjectAcceptedPlannerOwnership(goal, task, acceptedBatch, acceptedBrief, verification.CompletedAt);
            if (diagnostic is not null)
            {
                ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, diagnostic);
                return false;
            }
        }
        if (verification.PendingPlannerArtifact is { IsPromoted: true } artifact)
            task.RecordPlannerArtifact(verification, artifact);
        TaskStatusTransitionRecorder.Record(_eventWriter, goal.Id, task.SetStatus(WorkTaskStatus.Completed), TaskStatusTransitionRecorder.RecordingTryCompleteTaskWithPassingVerification);
        Append(goal, task.Id, ProgressKind.TaskCompleted, message);
        ReconcileRetainedDownstreamTasks(goal, task, _clock.UtcNow);
        return true;
    }
}

file static class ReviewFindingRoundRecording
{
    internal static IReadOnlyList<ReviewFinding> Apply(
        IReadOnlyList<ReviewFinding> priorState,
        ReviewFindingRound round,
        TaskVerificationRecord verification,
        bool isCurrentRound,
        IReadOnlyList<ReviewFindingParseDiagnostic> advisoryRejections,
        TaskSpec task,
        ReviewRetryCapReceipt? reviewRetryCap,
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> criteriaCorrections,
        IReadOnlyList<FindingEvidenceReceipt> evidenceReceipts,
        out IReadOnlyList<ReviewFindingIdentityCanonicalization> roundCanonicalizations,
        out string? roundResolvedTouchedAnchorId)
    {
        roundResolvedTouchedAnchorId = null;
        roundCanonicalizations = [];
        if (!isCurrentRound && verification.ReviewFindingContractViolation is { } rejected)
        {
            return rejected switch
            {
                _ when ReviewFindingConvergence.IsRejectedCapResolutionRound(rejected) =>
                    ReviewFindingConvergence.ApplyRejectedCapResolutionRound(priorState, round, rejected),
                _ when ReviewFindingConvergence.IsRejectedIdentityTransitionRound(rejected) =>
                    ReviewFindingConvergence.ApplyRejectedIdentityTransitionRound(priorState, round, rejected),
                _ => ReviewFindingConvergence.ApplyRound(priorState, round)
            };
        }

        try
        {
            return ApplyAndValidate(round, out roundCanonicalizations);
        }
        catch (ReviewFindingConvergenceException ex)
        {
            var resolution = ResolveTouchedAnchorClaim(priorState, ex.Violation, task, verification, isCurrentRound);
            if (resolution is null)
                throw;

            var repairedRound = round with
            {
                Findings = round.Findings.Select(finding =>
                    finding.StableId == resolution.StableId ? resolution : finding).ToArray()
            };
            try
            {
                var merged = ApplyAndValidate(repairedRound, out roundCanonicalizations);
                roundResolvedTouchedAnchorId = resolution.StableId;
                return merged;
            }
            catch (ReviewFindingConvergenceException)
            {
                // A second violation makes this round ineligible for salvage.
            }

            throw;
        }

        IReadOnlyList<ReviewFinding> ApplyAndValidate(
            ReviewFindingRound candidateRound,
            out IReadOnlyList<ReviewFindingIdentityCanonicalization> identityCanonicalizations)
        {
            var merged = ReviewFindingConvergence.ApplyRound(priorState, candidateRound, out identityCanonicalizations);
            if (!isCurrentRound || task.RequiredRole != AgentRole.Reviewer)
                return merged;

            if (WorkerResultBlockers.TryFindPassVerdict(verification))
            {
                ReviewFindingConvergence.ValidateExplicitOpenFindingCoverage(
                    priorState, candidateRound, identityCanonicalizations, advisoryRejections);
            }
            if (reviewRetryCap is { IsAtCap: true })
            {
                ReviewFindingConvergence.ValidateResolutionAtCap(priorState, candidateRound,
                    criteriaCorrections, verification.ReviewedCommit, evidenceReceipts);
            }
            else if (reviewRetryCap is null)
            {
                ReviewFindingConvergence.ValidateResolutionWithoutCapReceipt(priorState, candidateRound,
                    criteriaCorrections, verification.ReviewedCommit, evidenceReceipts);
            }

            return merged;
        }
    }

    private static ReviewFinding? ResolveTouchedAnchorClaim(
        IReadOnlyList<ReviewFinding> priorState,
        ReviewFindingContractViolation violation,
        TaskSpec task,
        TaskVerificationRecord verification,
        bool isCurrentRound)
    {
        if (violation.Code != ReviewFindingConvergence.TouchedAnchorClaimedUnchangedViolationCode ||
            violation.IdentityMismatches is { Count: > 0 } ||
            string.IsNullOrWhiteSpace(violation.PriorStableId) ||
            violation.PriorLocation is null ||
            !verification.WorkerResultPresent ||
            !WorkerResultBlockers.TryGetBlockersStatus(verification, out var blockers) ||
            blockers != WorkerResultBlockers.BlockersStatus.None ||
            WorkerResultBlockers.TryFindBlocker(verification, out _))
        {
            return null;
        }

        var prior = priorState.FirstOrDefault(finding =>
            finding.StableId == violation.PriorStableId && finding.Location == violation.PriorLocation);
        if (prior is null)
            return null;

        if (!isCurrentRound)
        {
            // Raw stdout still contains the claim. Replay requires the resolution recorded in the merged ledger.
            return verification.MergedReviewFindings?.FirstOrDefault(finding =>
                finding.StableId == prior.StableId && finding.Location == prior.Location &&
                finding.State == ReviewFindingState.Resolved);
        }

        var reportsPass = WorkerResultBlockers.TryFindPassVerdict(verification) ||
            (task.RequiredRole == AgentRole.Tester &&
             WorkerResultBlockers.TryGetTestsStatus(verification, out var tests) &&
             tests == WorkerResultBlockers.TestsStatus.Pass);
        return reportsPass &&
            DispatchFailureClassifier.Classify(task, verification, verification.ProviderFailureKind).Kind ==
                DispatchOutcomeKind.VerifiedSuccess
            ? prior with { State = ReviewFindingState.Resolved }
            : null;
    }
}
