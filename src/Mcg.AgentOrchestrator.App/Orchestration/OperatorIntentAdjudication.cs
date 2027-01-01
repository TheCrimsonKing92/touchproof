using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class OperatorIntentAdjudicationRejectedException(string reason)
    : InvalidOperationException(reason)
{
    public string Reason { get; } = reason;
}

internal sealed class OperatorIntentAdjudication(
    ICollaborationItemStore decisions,
    Func<GoalId, long?> goalStateVersionResolver,
    AdjudicationEvidenceResolver evidenceResolver,
    Func<GoalId, string?>? goalHeadResolver = null,
    AcceptanceFailingTestIndex? regateIndex = null,
    int regateCap = ApparatusRedGate.DefaultPerGoalRegateCap,
    Func<GoalId, bool>? hasLiveAcceptanceAttempt = null,
    Func<Goal, PassedGateHold?>? passedGateHold = null,
    Func<Goal, PassedGateHold, string, bool>? requestPassedGateRegate = null,
    string? executionDirectory = null,
    Func<Goal, ConductorParallelAcceptanceAttempt?>? failedPreReviewHold = null,
    Func<Goal, ConductorParallelAcceptanceAttempt, bool>? requestFailedPreReviewRegate = null,
    string? orchestratorDirectory = null,
    Func<AgentOrchestratorKernel, FailedRoundCheckpointPreDispatch>? closeCheckpoint = null)
{
    private const string TemplateVersion = "operator-adjudication-v1";
    internal const string StewardAssurance = "steward";

    public AgentRole? Apply(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        OperatorIntentRecord intent,
        AdjudicateOperatorIntentPayload payload,
        DateTimeOffset now,
        bool recordTimeline = true,
        Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord>? cancelLatestProcess = null,
        Action? markGoalMutated = null)
    {
        var shape = NormalizeShape(payload.Shape);
        var verifiedRegate = shape == "reopen-regate" && goal.Status == GoalStatus.Verified;
        var failedAttempt = shape == "reopen-regate" && task.RequiredRole == AgentRole.Reviewer &&
            goal.Status is GoalStatus.Active or GoalStatus.WaitingForHuman &&
            requestFailedPreReviewRegate is not null ? failedPreReviewHold?.Invoke(goal) : null;
        var manifest = BuildEvidenceManifest(goal, payload, out var unresolvedReason);
        var heldReceipt = verifiedRegate
            ? passedGateHold?.Invoke(goal) : null;
        var canRegatePassedHold = heldReceipt is not null && requestPassedGateRegate is not null;
        manifest = PassedGateHoldEvidence.Include(manifest, heldReceipt);
        var reason = PreflightRejection(goal, task, intent, payload, shape, unresolvedReason, now,
            out var retryCause, out var reversibility, out var stewardClose, out var stewardRegate,
            canRegatePassedHold, failedAttempt);
        var caseE = (payload.EvidenceReferences ?? []).Contains("steward-case=E", StringComparer.Ordinal);
        var currentVersion = goalStateVersionResolver(goal.Id);

        // These narrow recoveries complete a task; they cannot attest or land the candidate.
        var actionKind = stewardClose || stewardRegate ? DecisionActionKind.Recover :
            shape == "route" ? DecisionActionKind.Retry : DecisionActionKind.VerifyManual;
        var requiredTier = DecisionAuthorization.RequiredTierFor(actionKind);
        var assurance = ResolveAuthorizationTier(intent.AuthenticationAssurance);
        var actionToken = shape is "close" or "reopen-regate" or "route" ? shape : "invalid";
        var actionRef = new DecisionActionRef($"adjudicate.{actionToken}.{intent.Id}");
        var requestId = $"adjudicate-{intent.Id}";
        var expiresAt = now.AddHours(24);
        var request = new DecisionRequest(
            requestId,
            DecisionRequestKind.General,
            goal.Id.Value,
            $"Adjudicate task {task.Id.Value}",
            string.IsNullOrWhiteSpace(payload.Text)
                ? $"Adjudication rejected: {reason ?? "missing-explanation"}."
                : payload.Text.Trim() + (heldReceipt is null ? "" : "\n" + heldReceipt.Describe()),
            TemplateVersion,
            manifest,
            expiresAt,
            DecisionDefaultDisposition.NoAction,
            new DecisionBlockingImpact("The task remains unchanged when adjudication is rejected.", []),
            [DecisionReuseScope.ThisOccurrence],
            [new DecisionAllowedAction(actionRef, shape, actionKind, requiredTier, expiresAt, currentVersion)],
            now);
        decisions.RaiseDecisionRequestAsync(request).GetAwaiter().GetResult();
        var receipt = decisions.RecordDecisionAsync(
            requestId,
            OperatorActorIdentity.Format(intent.Actor, intent.ActorKind),
            intent.Channel,
            assurance,
            currentVersion,
            new DecisionResponse(actionRef, shape, DecisionReuseScope.ThisOccurrence, false),
            now,
            reversibility,
            string.IsNullOrWhiteSpace(payload.Precedent) ? null : payload.Precedent.Trim()).GetAwaiter().GetResult();

        if (reason is not null)
        {
            Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion, reason, now, recordTimeline);
        }
        if (!DecisionAuthorization.Meets(assurance, requiredTier))
        {
            var denied = decisions.TryApplyDecisionEffectAsync(
                requestId, receipt.Id, actionRef, currentVersion, "adjudication applied", now).GetAwaiter().GetResult();
            RejectWithRecordedEffect(kernel, goal, task, intent, receipt, denied.Receipt.Result, recordTimeline);
        }

        // Task updates preserve Verifying; the admitted operator intent must release
        // that acceptance hold before the unchanged retry/complete action can re-gate.
        if (shape == "reopen-regate" && goal.Status == GoalStatus.Verifying)
            kernel.ReconcileGoalAcceptanceVerified(goal.Id,
                "Operator reopen-regate released stranded acceptance for re-gating.");

        AgentRole? routeNextRole = null;
        switch (shape)
        {
            case "close":
                if (stewardClose && caseE)
                {
                    if (!ConductorStewardCaseEAdmission.Admits(goal, task, payload, ResolveHead(goal.Id)))
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "steward-capability-boundary", now, recordTimeline);
                }
                else if (stewardClose)
                {
                    // Recheck after recording the decision, immediately before the consequential action.
                    var head = ResolveHead(goal.Id);
                    if (regateIndex is null || !ConductorStewardCaseDAdmission.Admits(
                            goal, task, payload, head, regateIndex.Read(), regateCap))
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "steward-capability-boundary", now, recordTimeline);
                    if (!ConductorStewardCaseDAdmission.RecordRegate(regateIndex!, goal, task, payload, head!, now))
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "apparatus-regate-unrecorded", now, recordTimeline);
                    if (!string.Equals(ResolveHead(goal.Id), head, StringComparison.OrdinalIgnoreCase))
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "steward-capability-boundary", now, recordTimeline);
                }
                else if (task.RequiredRole == AgentRole.Developer &&
                         task.DispatchHistory.LastOrDefault()?.FailedRoundCheckpointReceipt is not null)
                {
                    var checkpoint = closeCheckpoint?.Invoke(kernel).CheckpointDeveloperClose(goal, task);
                    var decline = checkpoint switch
                    {
                        FailedRoundCheckpointPreDispatch.CheckpointResult.Committed or
                            FailedRoundCheckpointPreDispatch.CheckpointResult.Clean => null,
                        FailedRoundCheckpointPreDispatch.CheckpointResult.Declined refused => refused.Cause.Format(),
                        null => "execution-directory-unavailable",
                        _ => throw new InvalidOperationException("Unexpected checkpoint result during Developer close.")
                    };
                    if (decline is not null)
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            $"failed-round-checkpoint-declined: {decline}", now, recordTimeline);
                }
                CompleteAndVerify(kernel, goal, task, payload, now, CorrectionSource(intent));
                break;
            case "reopen-regate":
                if (verifiedRegate)
                {
                    if (HasLiveAcceptanceAttempt(goal.Id))
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "acceptance-attempt-live", now, recordTimeline);
                    if (!canRegatePassedHold && SoloAcceptanceCorrectionHold.IsHeld(goal))
                    {
                        try
                        {
                            kernel.RetryAcceptanceGate(goal.Id, payload.Text);
                        }
                        catch (InvalidOperationException ex)
                        {
                            Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                                "acceptance-retry-refused: " + ex.Message, now, recordTimeline);
                        }
                        break;
                    }
                    if (heldReceipt is null ||
                        requestPassedGateRegate?.Invoke(goal, heldReceipt,
                            $"OPERATOR_ADJUDICATION decision={receipt.Id} gate-request=queued; {heldReceipt.Describe()}") != true)
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "acceptance-attempt-live", now, recordTimeline);
                    break;
                }
                if (failedAttempt is not null)
                {
                    if (requestFailedPreReviewRegate!(goal, failedAttempt) == false)
                        Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                            "failed-pre-review-regate-ineligible", now, recordTimeline);
                    break;
                }
                kernel.RetryTaskWithAuthoritativeFeedback(
                    goal.Id,
                    task.Id,
                    payload.Text,
                    RetryCause.UnchangedContextRepeat,
                    invalidateDownstream: true,
                    retryRoundKind: RetryRoundKind.Mechanical,
                    correctionSource: CorrectionSource(intent));
                CompleteAndVerify(kernel, goal, task, payload, now, CorrectionSource(intent));
                break;
            case "route":
                routeNextRole = task.RequiredRole;
                // A decision can survive an uncheckpointed goal. Reuse the retry only
                // when this snapshot also contains it, and still finish its decision effect.
                // The kernel appends the event after recording the task's retry timestamp.
                if (intent.Verb == OperatorIntentVerbs.Answer && task.LatestRetryAt >= receipt.RecordedAt &&
                    task.PendingRetryCause == retryCause && task.AcceptedRetryFeedback?.Message == payload.Text.Trim() &&
                    goal.Timeline.Any(entry => entry.TaskId == task.Id && entry.Kind == ProgressKind.TaskRetried &&
                        entry.OccurredAt >= task.LatestRetryAt && entry.Message == payload.Text.Trim()))
                    break;
                if (OperatorRouteNoteAdmission.TryApply(kernel, goal, task, intent, payload, retryCause!.Value, now))
                    break;
                if (intent.AuthenticationAssurance == StewardAssurance && caseE &&
                    !ConductorStewardCaseEAdmission.AdmitsReviewerRetry(goal, task, payload, ResolveHead(goal.Id)))
                    Reject(kernel, goal, task, intent, receipt, actionRef, currentVersion,
                        "steward-capability-boundary", now, recordTimeline);
                var retryTarget = task is { Status: WorkTaskStatus.Failed, RequiredRole: AgentRole.Tester,
                    LastVerification.MergedReviewFindings: { } findings }
                    ? TesterFindingOwnerRoute.BuildTrigger(goal, task, findings, executionDirectory)?.TargetTask ?? task
                    : task;
                routeNextRole = retryTarget.RequiredRole;
                if (cancelLatestProcess is not null)
                    UpstreamRouteCancellation.Cancel(kernel, goal, retryTarget, cancelLatestProcess, markGoalMutated);
                kernel.RetryTaskWithAuthoritativeFeedback(
                    goal.Id,
                    retryTarget.Id,
                    payload.Text,
                    retryCause!.Value,
                    invalidateDownstream: true,
                    correctionSource: CorrectionSource(intent));
                OperatorRouteNoteAdmission.RetainFollowingRoute(kernel, goal, retryTarget, intent, payload, retryCause.Value, now);
                break;
            default:
                throw new InvalidOperationException($"Unsupported adjudication shape '{shape}'.");
        }

        if (shape == "route" && payload.RulingText is not null)
            RecordRouteRuling(kernel, goal, intent, payload.RulingText);

        var applied = decisions.TryApplyDecisionEffectAsync(
            requestId, receipt.Id, actionRef, currentVersion,
            $"applied task={task.Status} goal={goal.Status}", now).GetAwaiter().GetResult();
        if (!applied.Applied)
            throw new InvalidOperationException($"Decision effect was unexpectedly rejected: {applied.Receipt.Result}");
        if (recordTimeline)
            RecordTimeline(kernel, goal, task, intent, receipt.Id, "applied");
        return routeNextRole;
    }

    private static void RecordRouteRuling(AgentOrchestratorKernel kernel, Goal goal,
        OperatorIntentRecord intent, string rulingText)
    {
        var question = $"Operator route ruling intent {intent.Id}";
        if (kernel.HumanInputRequests.Any(request => request.GoalId == goal.Id && request.Question == question))
            return;
        kernel.RecordAnsweredOperatorHumanInput(goal.Id, question, rulingText, HumanWaitKind.SpecClarification);
    }

    internal string? RouteRejection(Goal goal, TaskSpec task, OperatorIntentRecord intent,
        AdjudicateOperatorIntentPayload payload, DateTimeOffset now)
    {
        BuildEvidenceManifest(goal, payload, out var unresolvedReason);
        var reason = PreflightRejection(goal, task, intent, payload, "route", unresolvedReason, now,
            out _, out _, out _, out _);
        if (reason is not null) return reason;
        var assurance = ResolveAuthorizationTier(intent.AuthenticationAssurance);
        var requiredTier = DecisionAuthorization.RequiredTierFor(DecisionActionKind.Retry);
        return DecisionAuthorization.Meets(assurance, requiredTier) ? null :
            $"Authentication assurance '{assurance}' does not satisfy required tier '{requiredTier}'.";
    }

    private string? PreflightRejection(Goal goal, TaskSpec task, OperatorIntentRecord intent,
        AdjudicateOperatorIntentPayload payload, string shape, string? unresolvedReason, DateTimeOffset now,
        out RetryCause? retryCause, out DecisionReversibility? reversibility,
        out bool stewardClose, out bool stewardRegate, bool canRegatePassedHold = false,
        ConductorParallelAcceptanceAttempt? failedAttempt = null)
    {
        var reason = Validate(goal, task, payload, shape, unresolvedReason, out retryCause,
            OperatorRouteNoteAdmission.Admits(task, intent), canRegatePassedHold, failedAttempt);
        var caseE = (payload.EvidenceReferences ?? []).Contains("steward-case=E", StringComparer.Ordinal);
        var driftRoute = retryCause == RetryCause.MainDriftConflict &&
            task.RequiredRole == AgentRole.Developer &&
            payload.Precedent?.StartsWith(
                $"{ConductorStewardMainDriftDetector.CaseReference} trigger={goal.Id.Value}:{task.Id.Value}:",
                StringComparison.Ordinal) == true &&
            payload.Precedent.EndsWith($":{ConductorStewardTriggerKind.DeveloperMainDriftConflict}", StringComparison.Ordinal) &&
            payload.EvidenceReferences?.Where(reference => reference?.StartsWith("steward-case=", StringComparison.Ordinal) == true)
                .SequenceEqual([ConductorStewardMainDriftDetector.CaseReference]) == true;
        stewardClose = intent.AuthenticationAssurance == StewardAssurance && shape == "close" &&
            AdmitsStewardClose(goal, task, payload);
        stewardRegate = intent.AuthenticationAssurance == StewardAssurance && shape == "reopen-regate" &&
            (ConductorStewardCaseG.Admits(goal, task, payload, now) ||
             ConductorStewardApparatusGateDetector.Admits(goal, payload));
        var conductorRegate = stewardRegate && ConductorStewardCaseG.IsConductorRegate(intent) &&
            ResolveHead(goal.Id) is { Length: > 0 } head &&
            string.Equals(payload.Precedent, $"{ConductorStewardCaseG.ConductorPrecedentPrefix}{head}",
                StringComparison.OrdinalIgnoreCase) &&
            payload.EvidenceReferences.Contains($"branch-head={head}", StringComparer.OrdinalIgnoreCase);
        var legacyRegate = stewardRegate &&
            payload.Precedent?.StartsWith(ConductorStewardCaseG.StewardPrecedentPrefix, StringComparison.Ordinal) == true;
        if (intent.AuthenticationAssurance == StewardAssurance &&
            !conductorRegate &&
            (intent.ActorKind != OperatorActorKind.Agent || intent.Actor != "steward" ||
             intent.Channel != "conductor-steward" ||
             !(stewardClose || legacyRegate ||
               stewardRegate && ConductorStewardApparatusGateDetector.Admits(goal, payload) ||
               shape == "route" &&
               (driftRoute || retryCause is (RetryCause.NewTestFinding or RetryCause.ContractClarification)) &&
               (!caseE || ConductorStewardCaseEAdmission.AdmitsReviewerRetry(goal, task, payload, ResolveHead(goal.Id))))))
            reason = "steward-capability-boundary";
        reversibility = ParseReversibility(payload.Reversibility, shape, out var invalidReversibility);
        if (reason is null && invalidReversibility)
            reason = "unknown-reversibility";
        if (reason is null && AdjudicationPrecondition.IsStale(payload, goal, task))
            reason = "stale-goal-state-version";
        return reason;
    }

    private bool AdmitsStewardClose(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload) =>
        (payload.EvidenceReferences ?? []).Contains("steward-case=E", StringComparer.Ordinal)
            ? ConductorStewardCaseEAdmission.Admits(goal, task, payload, ResolveHead(goal.Id))
            : regateIndex is not null && ConductorStewardCaseDAdmission.Admits(
                goal, task, payload, ResolveHead(goal.Id), regateIndex.Read(), regateCap);

    private string? ResolveHead(GoalId goalId)
    {
        try { return goalHeadResolver?.Invoke(goalId); }
        catch { return null; }
    }

    private void Reject(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        OperatorIntentRecord intent,
        DecisionReceipt receipt,
        DecisionActionRef actionRef,
        long? currentVersion,
        string reason,
        DateTimeOffset now,
        bool recordTimeline)
    {
        var effect = decisions.TryApplyDecisionEffectAsync(
            receipt.RequestId,
            receipt.Id,
            actionRef,
            currentVersion,
            "adjudication rejected",
            now,
            reason).GetAwaiter().GetResult();
        RejectWithRecordedEffect(kernel, goal, task, intent, receipt, effect.Receipt.Result, recordTimeline);
    }

    private static void RejectWithRecordedEffect(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        OperatorIntentRecord intent,
        DecisionReceipt receipt,
        string reason,
        bool recordTimeline)
    {
        if (recordTimeline)
            RecordTimeline(kernel, goal, task, intent, receipt.Id, reason);
        throw new OperatorIntentAdjudicationRejectedException(reason);
    }

    private static void CompleteAndVerify(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        AdjudicateOperatorIntentPayload payload,
        DateTimeOffset now,
        CriteriaCorrectionSource correctionSource)
    {
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, payload.Text,
            correctionSource: correctionSource);
        kernel.RecordTaskVerification(
            goal.Id,
            task.Id,
            ManualVerificationRecorder.Create(true, payload.Text, payload.WorkingDirectory, now));
    }

    private static CriteriaCorrectionSource CorrectionSource(OperatorIntentRecord intent) =>
        intent.ActorKind == OperatorActorKind.Human
            ? CriteriaCorrectionSource.Operator : CriteriaCorrectionSource.AgentIntent;

    private static void RecordTimeline(
        AgentOrchestratorKernel kernel,
        Goal goal,
        TaskSpec task,
        OperatorIntentRecord intent,
        string decisionId,
        string outcome) =>
        kernel.RecordOperatorIntentApplied(
            goal.Id,
            intent.Id,
            intent.Verb,
            task.Id.Value,
            intent.Actor,
            intent.Channel,
            intent.AuthenticationAssurance,
            $"OPERATOR_ADJUDICATION decision={decisionId} shape={DeserializeShape(intent)} outcome={outcome}",
            intent.ActorKind,
            decisionId,
            outcome,
            retryRoundKind: outcome == "applied" ? DeserializeShape(intent) switch
            {
                "route" => RetryRoundKind.Standard,
                "reopen-regate" => RetryRoundKind.Mechanical,
                _ => null
            } : null);

    private string? Validate(
        Goal goal,
        TaskSpec task,
        AdjudicateOperatorIntentPayload payload,
        string shape,
        string? unresolvedReason,
        out RetryCause? retryCause,
        bool admitsOperatorNote,
        bool canRegatePassedHold,
        ConductorParallelAcceptanceAttempt? failedAttempt)
    {
        retryCause = null;
        if (string.IsNullOrWhiteSpace(payload.Text)) return "missing-explanation";
        if (payload.EvidenceReferences is null || payload.EvidenceReferences.All(string.IsNullOrWhiteSpace)) return "missing-evidence";
        if (shape is not ("close" or "reopen-regate" or "route")) return "unknown-shape";
        if (payload.RulingText is not null && shape != "route") return "ruling-requires-route";
        if (payload.RulingText is not null && FrozenFactRuling.TryParse(payload.RulingText) is null)
            return "frozen-fact-ruling-malformed";
        if (shape == "reopen-regate" && goal.Status == GoalStatus.Verified)
        {
            if (HasLiveAcceptanceAttempt(goal.Id)) return "acceptance-attempt-live";
            if (!canRegatePassedHold && !SoloAcceptanceCorrectionHold.IsHeld(goal))
                return WithCancelledRouteHint(task, "goal-not-acceptance-failed");
        }
        else if (shape == "reopen-regate" && goal.Status == GoalStatus.Verifying)
        {
            if (goal.Tasks.Any(candidate => candidate.Status is not
                (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled)))
                return WithCancelledRouteHint(task, "goal-not-acceptance-failed");
            if (HasLiveAcceptanceAttempt(goal.Id)) return "acceptance-attempt-live";
        }
        else if (shape == "reopen-regate" && goal.Status != GoalStatus.AcceptanceFailed)
        {
            if (ConductorParallelAcceptanceAttemptCoordinator.IsEligibleFailedPreReviewAttempt(failedAttempt, goal.Id.Value))
                return ValidateFailedPreReviewRegate(goal, task, payload, failedAttempt!);
            return WithReopenRefusalHint(goal, task, "goal-not-acceptance-failed");
        }
        if (shape is "close" or "reopen-regate" && task.Status is not
            (WorkTaskStatus.Assigned or WorkTaskStatus.Failed or WorkTaskStatus.Completed))
            return WithCancelledRouteHint(task, "task-not-closable");
        if (shape == "route" && (task.Status == WorkTaskStatus.WaitingForHuman ||
            task.Status == WorkTaskStatus.Running && !admitsOperatorNote))
            return "task-not-retryable";
        if (shape == "route" &&
            (!Enum.TryParse(payload.Cause, ignoreCase: true, out RetryCause parsedCause) ||
             !Enum.IsDefined(parsedCause) || parsedCause == RetryCause.Unknown))
            return "unknown-retry-cause";
        if (shape == "route") retryCause = Enum.Parse<RetryCause>(payload.Cause!, ignoreCase: true);
        return unresolvedReason;
    }

    private string? ValidateFailedPreReviewRegate(Goal goal, TaskSpec task, AdjudicateOperatorIntentPayload payload,
        ConductorParallelAcceptanceAttempt attempt)
    {
        if (task.Status is not (WorkTaskStatus.Pending or WorkTaskStatus.Assigned))
            return "failed-pre-review-regate-task-not-open";
        if (task.PreReviewEvidenceReceipt is not { Disposition: PreReviewEvidenceDisposition.Red,
                FailingTestIdentities.Count: > 0 } red || red.GoalId != goal.Id.Value ||
            red.SourceAttemptId is not null && red.SourceAttemptId != attempt.AttemptId)
            return "failed-pre-review-regate-no-retained-red";
        if (!string.Equals(red.CandidateSha, attempt.BranchHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(red.CandidateSha, ResolveHead(goal.Id), StringComparison.OrdinalIgnoreCase))
            return "failed-pre-review-regate-candidate-changed";

        string? refusal = null;
        foreach (var reference in payload.EvidenceReferences.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
        {
            if (reference.StartsWith("judge-panel", StringComparison.OrdinalIgnoreCase))
                refusal = "judge-panel-environment-verdict-unsupported";
            if (!reference.StartsWith("trx:", StringComparison.OrdinalIgnoreCase)) continue;
            var error = CheckRegateTrx(reference[4..].Trim(), payload.WorkingDirectory, red.FailingTestIdentities);
            if (error is null) return null;
            refusal ??= error;
        }
        return refusal ?? "regate-evidence-missing";
    }

    private string? CheckRegateTrx(string value, string workingDirectory, IReadOnlyList<string> failingTests)
    {
        if (string.IsNullOrWhiteSpace(orchestratorDirectory)) return "regate-evidence-outside-operator-evidence";
        try
        {
            var path = Path.IsPathFullyQualified(value) ? Path.GetFullPath(value) : Path.GetFullPath(value, workingDirectory);
            var directory = Path.GetFullPath(Path.Combine(orchestratorDirectory, "operator-evidence")) +
                Path.DirectorySeparatorChar;
            if (!path.StartsWith(directory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return "regate-evidence-outside-operator-evidence";
            if (!path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return "regate-evidence-missing";

            var run = AcceptanceTrxFailureReader.Read(path);
            if (!run.HasCompleteResultSet || run.Failures.Count != 0) return "regate-evidence-not-passing";
            var results = AcceptanceTrxFailureReader.ReadClassOutcomes(path);
            if (results.Status != AcceptanceTrxReadStatus.Readable ||
                results.Rows.Any(row => !string.Equals(row.Outcome, "Passed", StringComparison.OrdinalIgnoreCase)))
                return "regate-evidence-not-passing";
            var passed = results.Rows.Select(row => row.TestName).ToHashSet(StringComparer.Ordinal);
            return failingTests.All(passed.Contains) ? null : "regate-evidence-failing-test-uncovered";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "regate-evidence-missing";
        }
    }

    private static string WithReopenRefusalHint(Goal goal, TaskSpec task, string reason) =>
        task.Status is WorkTaskStatus.Assigned or WorkTaskStatus.Failed or WorkTaskStatus.Completed
            ? reason + $"; task is closable: use adjudicate --goal {goal.Id.Value[..8]} {TaskDisplayNumber.Resolve(goal, task.Id)} close"
            : WithCancelledRouteHint(task, reason);

    private static string WithCancelledRouteHint(TaskSpec task, string reason) =>
        task.Status == WorkTaskStatus.Cancelled
            ? reason + "; task is Cancelled (cancel-dispatch): use route --cause <cause>"
            : reason;

    private bool HasLiveAcceptanceAttempt(GoalId goalId)
    {
        // Reopening requires evidence that acceptance no longer reserves capacity.
        try { return hasLiveAcceptanceAttempt?.Invoke(goalId) ?? true; }
        catch { return true; }
    }

    private EvidenceManifest BuildEvidenceManifest(
        Goal goal,
        AdjudicateOperatorIntentPayload payload,
        out string? unresolvedReason)
    {
        unresolvedReason = null;
        string? focusedDetail = null;
        var entries = new List<EvidenceManifestEntry>();
        foreach (var reference in (payload.EvidenceReferences ?? [])
            .Where(reference => !string.IsNullOrWhiteSpace(reference))
            .Select(reference => reference.Trim())
            .Distinct(StringComparer.Ordinal))
        {
            if (!evidenceResolver.TryResolve(reference, goal, payload, out var entry, out var rejectionDetail))
            {
                unresolvedReason ??= "evidence-reference-unresolved";
                focusedDetail ??= rejectionDetail;
            }
            entries.Add(entry);
        }
        if (focusedDetail is not null)
            unresolvedReason += $": {focusedDetail}";
        return EvidenceManifest.Create(entries);
    }

    private static DecisionReversibility? ParseReversibility(string? value, string shape, out bool invalid)
    {
        invalid = false;
        if (string.IsNullOrWhiteSpace(value))
            return shape == "route" ? DecisionReversibility.Reversible : DecisionReversibility.ReversibleWithCost;
        var parsed = value.Trim().ToLowerInvariant() switch
        {
            "reversible" => DecisionReversibility.Reversible,
            "reversible-with-cost" => DecisionReversibility.ReversibleWithCost,
            "irreversible" => DecisionReversibility.Irreversible,
            _ => (DecisionReversibility?)null
        };
        invalid = parsed is null;
        return parsed;
    }

    internal static AuthorizationTier ResolveAuthorizationTier(string assurance) => assurance switch
    {
        "local-process" => AuthorizationTier.AttestLand,
        StewardAssurance => AuthorizationTier.Mutate,
        _ => AuthorizationTier.Answer
    };

    private static string NormalizeShape(string? shape) => shape?.Trim().ToLowerInvariant() ?? string.Empty;

    internal static bool ReleasesCaseGHold(OperatorIntentRecord intent) =>
        intent is { Verb: OperatorIntentVerbs.Adjudicate, ActorKind: OperatorActorKind.Human } &&
        NormalizeShape(DeserializeShape(intent)) is "reopen-regate" or "route" or "close";

    private static string DeserializeShape(OperatorIntentRecord intent)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(
                intent.PayloadJson,
                OperatorIntentJson.Options)?.Shape ?? "unknown";
        }
        catch (System.Text.Json.JsonException)
        {
            return "unknown";
        }
    }
}
