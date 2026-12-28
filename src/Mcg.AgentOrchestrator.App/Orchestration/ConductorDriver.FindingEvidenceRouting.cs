using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

using static Mcg.AgentOrchestrator.App.Orchestration.FindingBaselineRecovery;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private readonly HashSet<(TaskId Task, string Guard)> _resolvedMissingBaselineRequests = [];
    private readonly RecoveryFailureSourceVerdictMemo _recoveryFailureSourceVerdicts = new();
    private readonly RecoveryFailureSourceChangedPathReads _recoveryFailureSourceChangedPaths = new();
    internal Action<GoalId, TaskId, FindingEvidenceRequestReceipt, string>? FindingEvidenceRequestReceiptRecorder { get; set; }
    internal SelectedExecutionGateMissDetector? GateMissDetector { get; set; }
    internal (System.Reflection.Assembly App, System.Reflection.Assembly Infrastructure)? ReceiptVerifierHostForTests { get; set; }
    private FindingEvidenceVerifierIdentity CaptureReceiptVerifierIdentity() =>
        FindingEvidenceRequestCompletion.CaptureVerifierIdentity(ReceiptVerifierHostForTests);
    internal bool TryResumeUnconfirmedCandidateRed(
        Goal goal,
        TaskSpec requestingTask,
        ConductorAutonomyPolicy policy,
        FindingEvidenceBatch batch,
        string candidateSha,
        string findingRoundFingerprint,
        ConductorFocusedEvidenceRequestContext requestContext,
        out FailedGoalFindingObservation decision,
        Action<FindingRoundRedCoverage.Delivery>? stageRerunSuppressions = null)
    {
        decision = FailedGoalFindingObservation.None;
        var guard = BuildMissingBaselineGuard(candidateSha, findingRoundFingerprint,
            BuildFindingEvidenceRequestIdentity(batch.Findings), requestContext);
        var recorded = FindingEvidenceRequestTimeline.FindBaselineArmAbsent(
            goal.Timeline, requestingTask.Id, candidateSha, findingRoundFingerprint, guard);
        if (recorded is null)
            return false;

        RouteUnconfirmedCandidateRed(
            goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
            requestContext, FindingEvidenceRequestTimeline.RequireReceiptId(recorded, "baseline-arm-absent", "candidate "), guard,
            stageRerunSuppressions, out decision);
        return true;
    }

    private void RecordFindingEvidenceRequestReceipt(
        GoalId goalId, TaskId taskId, FindingEvidenceRequestReceipt receipt, string message)
    {
        if (FindingEvidenceRequestReceiptRecorder is { } recordReceipt)
            recordReceipt(goalId, taskId, receipt, message);
        else if (_cohortKernel is { } kernel)
            kernel.RecordFindingEvidenceRequest(goalId, taskId, receipt, message);
        else
            _recordFindingEvidenceRequest(goalId, taskId, message);
    }

    private void MarkFocusedEvidenceAttemptIfReady(
        ConductorFocusedEvidenceRequestContext? requestContext,
        ConductorParallelAcceptanceAttemptDecision attemptDecision)
    {
        if (!ShouldDeferAttemptReconciliation(requestContext, attemptDecision))
            _focusedEvidenceAttemptCoordinator.MarkReconciled(attemptDecision.Attempt);
    }

    internal static bool IsFocusedEvidenceExecutionFault(ConductorParallelAcceptanceAttemptOutcome outcome) =>
        outcome is
            ConductorParallelAcceptanceAttemptOutcome.ProcessDied or
            ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts or
            ConductorParallelAcceptanceAttemptOutcome.LaunchFailed or
            ConductorParallelAcceptanceAttemptOutcome.Faulted or
            ConductorParallelAcceptanceAttemptOutcome.GateEngineFault;

    internal bool TryResolveMissingBaseline(
        Goal goal,
        TaskSpec requestingTask,
        ConductorAutonomyPolicy policy,
        FindingEvidenceBatch batch,
        string candidateSha,
        string findingRoundFingerprint,
        ConductorFocusedEvidenceRequestContext requestContext,
        FocusedEvidenceRunResult initialEvidence,
        IReadOnlyList<FindingEvidenceArmReceipt> initialArms,
        out FocusedEvidenceRunResult evidence,
        out IReadOnlyList<FindingEvidenceArmReceipt> arms,
        out string receiptIdentity,
        out FailedGoalFindingObservation decision,
        string? existingCandidateReceiptId = null,
        Action<FindingRoundRedCoverage.Delivery>? stageRerunSuppressions = null,
        bool allowDeveloperSourceRepair = false, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions = null)
    {
        evidence = initialEvidence;
        arms = initialArms;
        receiptIdentity = batch.Identity;
        decision = FailedGoalFindingObservation.None;
        if (!FindingEvidenceCandidateAttribution.IsCandidateOnlyRed(candidateSha, initialArms, out var candidateOnlyRed) ||
            (allowDeveloperSourceRepair && !initialEvidence.IsValidEvidence &&
             DeveloperSourceRepairEligibility.Attribute(goal, requestingTask, candidateSha, initialArms, batch) is not null))
        {
            return true;
        }

        switch (TryEveryFailingTestIsInsideCandidateChanges(goal, batch, candidateOnlyRed.FailingTestIdentities!, revisions,
            FindingEvidenceCandidateAttribution.ReadCandidateFailureMessages(candidateOnlyRed)))
        {
            case true:
                return true;
            case null:
                decision = FindingEvidencePendingObservation.AttributionPendingChangedFileRead(candidateSha);
                return false;
        }

        var candidateReceiptId = existingCandidateReceiptId ?? CreateFindingEvidenceReceiptId(
            candidateSha, findingRoundFingerprint, receiptIdentity, requestContext.ExecutionBasisIdentity);
        var requestIdentity = BuildFindingEvidenceRequestIdentity(batch.Findings);
        var guard = BuildMissingBaselineGuard(candidateSha, findingRoundFingerprint, requestIdentity, requestContext);
        var recorded = FindingEvidenceRequestTimeline.FindBaselineArmAbsent(
            goal.Timeline, requestingTask.Id, candidateSha, findingRoundFingerprint, guard);
        if (recorded is not null || _resolvedMissingBaselineRequests.Contains((requestingTask.Id, guard)))
        {
            return RouteUnconfirmedCandidateRed(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
                requestContext, recorded is null ? candidateReceiptId : FindingEvidenceRequestTimeline.RequireReceiptId(recorded, "baseline-arm-absent", "candidate "),
                guard, stageRerunSuppressions, out decision);
        }

        var baselineContext = requestContext with
        {
            BatchId = requestContext.BatchId + "-baseline-arm",
            RunBaselineArm = true,
            NegativeControl = null,
            RevertPaths = null,
            Mutation = null,
            CandidateEvidenceBeforeBaseline = initialEvidence
        };
        var hasBaselineAttempt = FindingRoundBatchCoordinator.TryRestorePendingBaselineCandidate(
            _focusedEvidenceAttemptCoordinator, goal, batch.Request, candidateSha, requestContext, out _, out var pendingBaseline);
        var mainHead = hasBaselineAttempt ? pendingBaseline!.MainHeadSha :
            ReadBaselineMainHead(_cohortWorkspace, goal, requestContext, revisions, _resolveAcceptanceHeads);
        if (!hasBaselineAttempt && string.IsNullOrWhiteSpace(mainHead))
        {
            var repeated = RecordUnstartedBaselineRed(_focusedEvidenceAttemptCoordinator, goal, requestingTask, batch,
                candidateSha, requestContext, requestIdentity, guard, candidateOnlyRed.FailingTestIdentities!, _recordFindingEvidenceRequest);
            return RecordMissingBaselineAndRoute(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint, requestContext, requestIdentity,
                candidateReceiptId, initialEvidence, initialArms, null, null,
                repeated ? RepeatedRedWithoutBaseline : "integration head unavailable for the requested baseline arm",
                stageRerunSuppressions, out decision);
        }

        if (!TryReconcileFocusedEvidenceAttempt(
                goal, policy, batch.Request, candidateSha, "finding-baseline-arm", baselineContext,
                out var baselineEvidence, out var baselineAttempt, out decision, out var attemptKind,
                existingAttempt: null, deferRoundReconciliation: false, mainHeadSha: mainHead))
        {
            if (baselineAttempt?.FocusedEvidenceBatchId != baselineContext.BatchId)
                baselineAttempt = null;
            if (baselineAttempt is not null &&
                attemptKind is ConductorParallelAcceptanceAttemptDecisionKind.Started or
                    ConductorParallelAcceptanceAttemptDecisionKind.Running)
            {
                return false;
            }

            if (baselineAttempt is null || !IsFocusedEvidenceExecutionFault(baselineAttempt.Outcome))
            {
                // Reused receipts have no newly executed candidate attempt to charge on this tick.
                var retainedRed = initialEvidence.Arms is null;
                if (!retainedRed && !RecordUnstartedBaselineRed(_focusedEvidenceAttemptCoordinator, goal, requestingTask,
                        batch, candidateSha, requestContext, requestIdentity, guard, candidateOnlyRed.FailingTestIdentities!,
                        _recordFindingEvidenceRequest))
                    return false;

                return RecordMissingBaselineAndRoute(
                    goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint, requestContext, requestIdentity,
                    candidateReceiptId, initialEvidence, initialArms, baselineAttempt, baselineAttempt?.ResultPath,
                    retainedRed ? $"baseline arm did not start for retained candidate evidence: {decision.Evidence}" : RepeatedRedWithoutBaseline,
                    stageRerunSuppressions, out decision);
            }

            return RecordMissingBaselineAndRoute(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
                requestContext, requestIdentity,
                candidateReceiptId, initialEvidence, initialArms, baselineAttempt, baselineAttempt.ResultPath,
                $"{baselineAttempt.Outcome}: {baselineAttempt.Detail ?? decision.Evidence}", stageRerunSuppressions, out decision);
        }

        var baselineArms = (baselineEvidence.Arms ?? []).Select(CreateFindingEvidenceArmReceipt).ToArray();
        receiptIdentity += ":baseline-arm";
        var baseline = baselineArms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Baseline);
        if (FindingBaselineArmBinding.GetMissingReason(candidateSha, baseline) is { } reason)
        {
            return RecordMissingBaselineAndRoute(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
                requestContext, requestIdentity,
                candidateReceiptId, initialEvidence, initialArms, baselineAttempt!, baselineAttempt?.ResultPath,
                reason, stageRerunSuppressions, out decision, baseline);
        }

        evidence = RetainNegativeControlEvidence(baselineEvidence, initialEvidence);
        arms = initialEvidence.NegativeControlOutcome is null ? baselineArms :
            [.. baselineArms, .. initialArms.Where(arm => arm.Arm == FindingEvidenceArm.SourceReverted)];
        _focusedEvidenceAttemptCoordinator.MarkReconciled(baselineAttempt!);
        return true;
    }

    private bool RecordMissingBaselineAndRoute(
        Goal goal,
        TaskSpec requestingTask,
        ConductorAutonomyPolicy policy,
        FindingEvidenceBatch batch,
        string candidateSha,
        string findingRoundFingerprint,
        ConductorFocusedEvidenceRequestContext requestContext,
        string requestIdentity,
        string receiptId,
        FocusedEvidenceRunResult candidateEvidence,
        IReadOnlyList<FindingEvidenceArmReceipt> candidateArms,
        ConductorParallelAcceptanceAttempt? baselineAttempt,
        string? resultPath,
        string reason,
        Action<FindingRoundRedCoverage.Delivery>? stageRerunSuppressions,
        out FailedGoalFindingObservation decision,
        FindingEvidenceArmReceipt? baselineArm = null)
    {
        var guard = BuildMissingBaselineGuard(candidateSha, findingRoundFingerprint, requestIdentity, requestContext);
        var receipt = new FindingEvidenceReceipt(
            receiptId, candidateSha, batch.TypedRequest, candidateEvidence.Accepted,
            candidateEvidence.IsValidEvidence, candidateEvidence.Summary, candidateArms,
            FindingRoundFingerprint: findingRoundFingerprint,
            ExecutionBasisIdentity: requestContext.ExecutionBasisIdentity,
            NegativeControlOutcome: candidateEvidence.NegativeControlOutcome,
            RevertPathsRejection: candidateEvidence.RevertPathsRejection,
            VerifierIdentity: CaptureReceiptVerifierIdentity(), CandidateIdentity: baselineAttempt?.CandidateIdentity);
        PublishBaselineAbsence(goal, requestingTask, batch, receipt, requestIdentity, guard, findingRoundFingerprint,
            resultPath, reason, TrimForConductorMessage(reason), _recordFindingEvidenceOutcome, RecordFindingEvidenceRequestReceipt,
            () => ConductorAttentionStoreDirectory.Resolve(_cohortWorkspace, _executionDirectory));
        _resolvedMissingBaselineRequests.Add((requestingTask.Id, guard));
        if (baselineAttempt is not null)
            _focusedEvidenceAttemptCoordinator.MarkReconciled(baselineAttempt);
        return RouteUnconfirmedCandidateRed(
            goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
            requestContext, receiptId, guard, stageRerunSuppressions, out decision,
            repeatedRed: reason == RepeatedRedWithoutBaseline, baselineArm: baselineArm, publishedReceipt: receipt);
    }

    private bool RouteUnconfirmedCandidateRed(
        Goal goal,
        TaskSpec requestingTask,
        ConductorAutonomyPolicy policy,
        FindingEvidenceBatch batch,
        string candidateSha,
        string findingRoundFingerprint,
        ConductorFocusedEvidenceRequestContext requestContext,
        string originalReceiptId,
        string guard,
        Action<FindingRoundRedCoverage.Delivery>? stageRerunSuppressions,
        out FailedGoalFindingObservation decision,
        bool repeatedRed = false,
        FindingEvidenceArmReceipt? baselineArm = null,
        FindingEvidenceReceipt? publishedReceipt = null)
    {
        var rerunGuard = FindingEvidenceRequestReceipt.BuildRerunGuard(guard);
        var (terminal, hasRequest) = FindingEvidenceRequestTimeline.ReadRerun(
            goal.Timeline, requestingTask.Id, candidateSha, findingRoundFingerprint, guard, rerunGuard);
        if (terminal is not null)
        {
            var candidateReceiptId = terminal.OriginalReceiptId ?? originalReceiptId;
            decision = FindingEvidenceRequestTimeline.IsGreen(terminal)
                ? BuildCandidateRerunGreenDecision(
                    goal, requestingTask, candidateSha, batch, requestContext,
                    FindingEvidenceRequestTimeline.RequireReceiptId(terminal, "candidate-rerun-green"))
                : FindingUnavailableBaselineOutcome.ReplayConfirmedRed(
                    this, goal, requestingTask, candidateSha, batch, terminal, candidateReceiptId, repeatedRed, baselineArm)
                    ?? BuildBaselineExecutionFailureEscalation(candidateSha, batch, candidateReceiptId, null);
            return false;
        }

        if (!hasRequest)
        {
            RecordFindingEvidenceRequestReceipt(goal.Id, requestingTask.Id,
                new(guard, rerunGuard, requestingTask.Id.Value, candidateSha, findingRoundFingerprint,
                    FindingEvidenceRequestReceiptDecision.CandidateRerunRequested, null, originalReceiptId, null),
                $"finding-evidence disposition=candidate-rerun-requested; {guard}; original_receipt_id={originalReceiptId}");
        }

        var rerunReceiptId = CreateFindingEvidenceReceiptId(
            candidateSha, findingRoundFingerprint, batch.Identity + ":candidate-rerun", requestContext.ExecutionBasisIdentity);
        void RecordTerminal(FindingEvidenceRequestReceiptDecision receiptDecision, string disposition, bool green = false) =>
            RecordFindingEvidenceRequestReceipt(goal.Id, requestingTask.Id,
                new(guard, rerunGuard, requestingTask.Id.Value, candidateSha, findingRoundFingerprint, receiptDecision,
                    rerunReceiptId, originalReceiptId, green ? null : FindingEvidenceRequestReceiptHold.Escalation),
                $"finding-evidence disposition=candidate-rerun-{disposition}; {guard}; " +
                $"receipt_id={rerunReceiptId}; original_receipt_id={originalReceiptId}");

        // The absent receipt commits the bound even if publication stopped before the rerun receipt.
        if (repeatedRed || HasBoundedBaselineAbsence(goal, requestingTask.Id, guard, originalReceiptId))
        {
            RecordTerminal(FindingEvidenceRequestReceiptDecision.CandidateRerunRed, "red");
            decision = FindingUnavailableBaselineOutcome.RouteBoundedRed(this, goal, requestingTask, candidateSha, batch,
                findingRoundFingerprint, baselineArm, originalReceiptId, rerunReceiptId, publishedReceipt);
            return false;
        }

        var rerunContext = requestContext with
        {
            BatchId = requestContext.BatchId + "-candidate-rerun",
            RunBaselineArm = false,
            NegativeControl = null,
            RevertPaths = null,
            Mutation = null,
            CandidateEvidenceBeforeBaseline = null
        };
        if (!TryReconcileFocusedEvidenceAttempt(
                goal, policy, batch.Request, candidateSha, "finding-candidate-rerun", rerunContext,
                out var rerun, out var rerunAttempt, out decision, out var attemptKind))
        {
            if (attemptKind == ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun &&
                rerunAttempt is not null && IsFocusedEvidenceExecutionFault(rerunAttempt.Outcome) ||
                attemptKind == ConductorParallelAcceptanceAttemptDecisionKind.Completed &&
                decision.Kind == FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired)
            {
                RecordFindingEvidenceRequestReceipt(goal.Id, requestingTask.Id,
                    new(guard, rerunGuard, requestingTask.Id.Value, candidateSha, findingRoundFingerprint,
                        FindingEvidenceRequestReceiptDecision.CandidateRerunUnusable,
                        null, originalReceiptId, FindingEvidenceRequestReceiptHold.Escalation),
                    $"finding-evidence disposition=candidate-rerun-unusable; {guard}; " +
                    $"reason={TrimForConductorMessage(decision.Evidence)}");
                if (rerunAttempt is not null) _focusedEvidenceAttemptCoordinator.MarkReconciled(rerunAttempt);
                decision = BuildBaselineExecutionFailureEscalation(candidateSha, batch, originalReceiptId, null);
            }
            return false;
        }

        var rerunArms = (rerun.Arms ?? []).Select(CreateFindingEvidenceArmReceipt).ToArray();
        var candidate = rerunArms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var green = rerun is { Accepted: true, IsValidEvidence: true } && candidate is
        {
            Accepted: true,
            Passed: true,
            Disposition: FindingEvidenceArmDisposition.Green,
            ExecutedTestCount: > 0
        } && string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
            AcceptanceCohortGateEvidence.HasContentBoundGreenTrxEvidence(
                candidate.TestResultPaths, candidate.ReceiptArtifacts,
                candidate.ExecutedTestCount!.Value,
                ResolveFindingEvidenceRequiredTestClasses(batch.TypedRequest),
                allowShortNamePrefixCoverage: true);
        if (green)
        {
            var receipt = new FindingEvidenceReceipt(
                rerunReceiptId, candidateSha, batch.TypedRequest, rerun.Accepted,
                rerun.IsValidEvidence, rerun.Summary, rerunArms,
                FindingRoundFingerprint: findingRoundFingerprint,
                ExecutionBasisIdentity: requestContext.ExecutionBasisIdentity ??
                    BuildFindingEvidenceExecutionBasisIdentity(_getFindingEvidenceEngineSettings(goal)),
                VerifierIdentity: CaptureReceiptVerifierIdentity(), CandidateIdentity: rerunAttempt?.CandidateIdentity);
            var requestDispositions = FindingEvidenceRequestCompletion.BuildDispositions(
                requestContext.RequestDispositions, batch, receipt, FormatFindingEvidenceSelection);
            if (!FindingEvidenceRequestCompletion.TryPersistDispositions(_focusedEvidenceAttemptCoordinator, rerunAttempt,
                    requestContext.FindingRoundFingerprint, rerunReceiptId, requestDispositions, out decision))
                return false;
            receipt = receipt with { RequestDispositions = requestDispositions };
            FindingEvidenceCompletionPublisher.PublishGreen(this, goal, requestingTask, rerunAttempt!, () =>
            {
                _recordFindingEvidenceRequestDispositions(goal.Id, requestingTask.Id, requestDispositions);
                foreach (var finding in batch.Findings)
                {
                    _recordFindingEvidenceOutcome(goal.Id, requestingTask.Id, finding.StableId,
                        new FindingEvidenceOutcome(
                            Honoured: true, ReceiptId: rerunReceiptId,
                            ResultReason: FindingEvidenceOutcomeReason.ValidEvidence,
                            RequestedSelectionIdentity: batch.Identity,
                            DecisionReason: "candidate-rerun-green",
                            SourceReceiptIds: [originalReceiptId, rerunReceiptId]), receipt);
                }
                FindingRoundBatchCoordinator.RecordRerunOutcome(this, goal, requestingTask, batch, receipt);
                RecordTerminal(FindingEvidenceRequestReceiptDecision.CandidateRerunGreen, "green", green: true);
                stageRerunSuppressions?.Invoke(new(rerunReceiptId, batch.Findings, [rerunReceiptId]));
            });
            decision = BuildCandidateRerunGreenDecision(
                goal, requestingTask, candidateSha, batch, requestContext, rerunReceiptId);
            return false;
        }
        var unavailableBaseline = FindingUnavailableBaselineOutcome.TryChoose(
            candidateSha, baselineArm, rerun.Accepted, candidate, originalReceiptId, rerunReceiptId);
        var (receiptDecision, disposition) = unavailableBaseline is null
            ? (FindingEvidenceRequestReceiptDecision.CandidateRerunUnusable, "unusable")
            : (FindingEvidenceRequestReceiptDecision.CandidateRerunRed, "red");
        RecordTerminal(receiptDecision, disposition);
        if (rerunAttempt is not null) _focusedEvidenceAttemptCoordinator.MarkReconciled(rerunAttempt);
        decision = unavailableBaseline?.Route(this, goal, requestingTask, candidateSha, batch, findingRoundFingerprint) ??
            BuildBaselineExecutionFailureEscalation(candidateSha, batch, originalReceiptId, null);
        return false;
    }

    private FailedGoalFindingObservation BuildCandidateRerunGreenDecision(
        Goal goal, TaskSpec requestingTask, string candidateSha,
        FindingEvidenceBatch batch, ConductorFocusedEvidenceRequestContext requestContext,
        string receiptId) =>
        requestContext.RequestDispositions.Any(disposition =>
            disposition.Disposition.StartsWith("pending-", StringComparison.Ordinal))
            ? FindingEvidencePendingObservation.CandidateRerunRequestPending()
            : BuildCappedFindingEvidenceDeliveryRetry(
                goal, requestingTask, candidateSha, batch.Findings, [receiptId],
                "The candidate re-run was GREEN after baseline execution failed.");

    internal static FailedGoalFindingObservation BuildBaselineExecutionFailureEscalation(
        string candidateSha, FindingEvidenceBatch batch, string candidateReceiptId, string? baselineReceiptId) =>
        FindingUnavailableBaselineOutcome.BuildBaselineExecutionFailureEscalation(candidateSha, batch, candidateReceiptId, baselineReceiptId);

    private static string BuildFindingEvidenceRequestIdentity(IReadOnlyList<ReviewFinding> findings)
    {
        var values = findings.OrderBy(finding => finding.StableId, StringComparer.Ordinal)
            .Select(finding => string.Join("\u001f", finding.StableId,
                string.Join("\u001e", (finding.EvidenceRequest?.Selections ?? [])
                    .Select(selection => $"{selection.TestProject}:{selection.TestClass}")
                    .OrderBy(value => value, StringComparer.Ordinal))));
        return "finding-request-" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(string.Join("\u001d", values)))).ToLowerInvariant()[..16];
    }

    internal static bool UsesQualifiedReviewerContinuation(Goal goal, TaskSpec task) =>
        task.RequiredRole == AgentRole.Reviewer && task.LastVerification?.CandidateIdentity is not null &&
        ReviewFindings.GetOpenBlockingFindings(task.LastVerification.MergedReviewFindings ?? [], goal.EffectiveAcceptanceCriteriaCorrections)
            .All(finding => finding.Category == FindingCategory.TestEvidence);

    private FailedGoalFindingObservation BuildQualifiedFindingEvidenceDeliveryRetry(
        Goal goal,
        TaskSpec task,
        string candidateSha,
        IReadOnlyList<ReviewFinding> findings,
        IReadOnlyList<string> receiptIds,
        string summary)
    {
        if (UsesQualifiedReviewerContinuation(goal, task))
        {
            var currentTask = (_cohortKernel ?? _conductorTickKernel)?.GetTask(goal.Id, task.Id) ?? task;
            if (FindingEvidenceContinuationCoordinator.TrySelectFindingEvidenceContinuation(this, goal, currentTask, out var continuation, out var reason))
                return FindingEvidenceContinuationCoordinator.BuildObservation(task, continuation!);
            var retry = BuildCappedFindingEvidenceDeliveryRetry(goal, task, candidateSha, findings, receiptIds, $"Reviewer continuation unavailable: {reason}. {summary}");
            return retry.Kind == FailedGoalFindingObservationKind.FindingRetryCapReached ? retry with { Evidence = $"{retry.Evidence} Continuation guard: {reason}." } : retry;
        }
        return BuildCappedFindingEvidenceDeliveryRetry(goal, task, candidateSha, findings, receiptIds, summary);
    }

    internal static FailedGoalFindingObservation BuildCappedFindingEvidenceDeliveryRetry(
        Goal goal, TaskSpec task, string candidateSha, IReadOnlyList<ReviewFinding> findings,
        IReadOnlyList<string> receiptIds, string summary)
    {
        var findingIds = findings.Select(finding => finding.StableId).Distinct(StringComparer.Ordinal).ToArray();
        var receipts = receiptIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        var evidenceIdentity =
            $"candidate_sha={candidateSha}; finding_ids={string.Join(',', findingIds)}; receipt_ids={(receipts.Length == 0 ? "none" : string.Join(',', receipts))}";
        if (findingIds.Any(findingId =>
                FindingEvidenceExecutionClassifier.CountEvidenceDeliveryRetries(
                    goal.Timeline, task.Id, candidateSha, findingId) >= 2))
        {
            return FailedGoalFindingObservation.Observed(
                FailedGoalFindingObservationKind.FindingRetryCapReached,
                $"Finding-evidence delivery retry cap reached for task {task.Id}; {evidenceIdentity}. No worker was dispatched.");
        }

        return FailedGoalFindingObservation.Routed(
            FailedGoalFindingObservationKind.FindingEvidenceDeliveryRecorded,
            task.Id,
            BuildFailedGoalAttemptIdentity(task),
            $"{FindingEvidenceRetryMessagePrefix} role={task.RequiredRole}; task={task.Id.Value[..8]}; {evidenceIdentity}; {summary} " +
            "Review the finding-bound outcome in this round's context.",
            null);
    }

    internal sealed record ActionableCandidateRedAttribution(
        IReadOnlyList<ReviewFinding> Findings,
        IReadOnlyList<string> FailingTestIdentities,
        IReadOnlyList<string> CandidateTestResultPaths,
        IReadOnlyList<string>? BaselineFailingTestIdentities = null);

    internal ActionableCandidateRedAttribution? TryAttributeActionableCandidateRed(
        Goal goal,
        string candidateSha,
        IReadOnlyList<FindingEvidenceArmReceipt> arms,
        FindingEvidenceBatch batch, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions = null) =>
        FindingEvidenceCandidateAttribution.TryAttribute(candidateSha, arms, batch,
            candidate => EveryFailingTestIsInsideCandidateChanges(goal, batch, candidate.FailingTestIdentities!, revisions,
                FindingEvidenceCandidateAttribution.ReadCandidateFailureMessages(candidate)));

    private bool TryRouteReusableRedFindingEvidence(
        Goal goal,
        TaskSpec requestingTask,
        ReviewFinding finding,
        FindingEvidenceRequest request,
        string executorRequest,
        string requestIdentity,
        string candidateSha, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions,
        string executionBasisIdentity,
        ConductorAutonomyPolicy policy,
        string findingRoundFingerprint,
        string batchBasisIdentity,
        Action<FindingRoundRedCoverage.Delivery> stageRerunSuppressions,
        out FailedGoalFindingObservation decision)
    {
        decision = FailedGoalFindingObservation.None;
        if (request.NegativeControl is not null) return false;

        var group = new FindingEvidenceRequestGroup(
            requestIdentity, executorRequest, request, [finding]);
        var batch = new FindingEvidenceBatch(
            requestIdentity, executorRequest, request, [finding], [group]);
        ActionableCandidateRedAttribution? Attribute(string receiptId, IReadOnlyList<FindingEvidenceArmReceipt> evidenceArms) =>
            TryAttributeActionableCandidateRed(goal, candidateSha,
                SelectedExecutionGateMissDetector.Observe(GateMissDetector, goal.Id, requestingTask.Id, receiptId, evidenceArms, _recordTaskNote), batch, revisions);
        FailedGoalFindingObservation Route(string receiptId, ActionableCandidateRedAttribution attribution)
        {
            FindingRoundBatchCoordinator.RecordCoverage(this, goal, requestingTask, candidateSha,
                findingRoundFingerprint, batchBasisIdentity, requestIdentity, finding.StableId, receiptId);
            return BuildActionableCandidateRedDecision(goal, requestingTask, candidateSha, receiptId, attribution);
        }

        // Replay a current-round attribution before looking for cross-round reusable evidence.
        var baselineReceipt = FindingEvidenceCandidateAttribution.FindCurrentBaselineReceipt(
            requestingTask, finding.StableId, requestIdentity, candidateSha, findingRoundFingerprint, executionBasisIdentity);
        if (baselineReceipt is { Arms: { } baselineArms } && Attribute(baselineReceipt.ReceiptId, baselineArms) is { } priorAttribution)
        {
            decision = Route(baselineReceipt.ReceiptId, priorAttribution);
            return true;
        }

        if (!TryResolveReusableRedFindingEvidenceReceipt(
                requestingTask, request, candidateSha, executionBasisIdentity, out var receipt))
        {
            return false;
        }

        ReattachReusableRedFindingEvidence(
            goal, requestingTask, finding, requestIdentity, receipt);
        var arms = receipt.Arms ?? [];
        var routedReceiptId = receipt.ReceiptId;
        var requestDispositions = FindingEvidenceRoundPlanner.BuildInitialRequestDispositions(
            [batch], batch, candidateSha, findingRoundFingerprint, executionBasisIdentity)
            .Select(disposition => disposition with
            {
                Decision = FindingEvidenceRequestDecision.CoveredByReceipt,
                Reason = "reused-red-receipt", SourceReceiptIds = [receipt.ReceiptId]
            }).ToArray();
        _recordFindingEvidenceRequestDispositions(goal.Id, requestingTask.Id, requestDispositions);
        var requestContext = new ConductorFocusedEvidenceRequestContext(
            findingRoundFingerprint,
            CreateFindingEvidenceBatchId(candidateSha, findingRoundFingerprint, policy.Name, batch.Identity),
            requestDispositions, ExecutionBasisIdentity: executionBasisIdentity, ProjectResolutionSettings: _getFindingEvidenceEngineSettings(goal));
        var retainedEvidence = new FocusedEvidenceRunResult(
            executorRequest,
            receipt.Accepted,
            receipt.Passed,
            receipt.Summary,
            [],
            OutcomeReason: FindingEvidenceOutcomeReason.CandidateRed);
        if (!TryResolveMissingBaseline(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint, requestContext,
                retainedEvidence, arms,
                out var evidence, out var resolvedArms, out var receiptIdentity, out decision,
                existingCandidateReceiptId: receipt.ReceiptId, stageRerunSuppressions: stageRerunSuppressions, revisions: revisions))
        {
            if (decision.Kind == FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired)
                FindingRoundBatchCoordinator.RecordOutcome(this, goal, requestingTask, candidateSha,
                    findingRoundFingerprint, batchBasisIdentity, batch, "unavailable", receipt.ReceiptId, decision.Evidence);
            return true;
        }

        if (arms.All(arm => arm.Arm != FindingEvidenceArm.Baseline) &&
            resolvedArms.Any(arm => arm.Arm == FindingEvidenceArm.Baseline))
        {
            routedReceiptId = CreateFindingEvidenceReceiptId(
                candidateSha, findingRoundFingerprint, receiptIdentity, executionBasisIdentity);
            var resolvedReceipt = new FindingEvidenceReceipt(
                routedReceiptId, candidateSha, request, evidence.Accepted, evidence.IsValidEvidence,
                evidence.Summary, resolvedArms, requestDispositions, findingRoundFingerprint,
                executionBasisIdentity, VerifierIdentity: CaptureReceiptVerifierIdentity(), CandidateIdentity: receipt.CandidateIdentity);
            _recordFindingEvidenceOutcome(goal.Id, requestingTask.Id, finding.StableId,
                new FindingEvidenceOutcome(
                    Honoured: true,
                    ReceiptId: routedReceiptId,
                    ResultReason: FindingEvidenceOutcomeReason.CandidateRed,
                    RequestedSelectionIdentity: requestIdentity,
                    DecisionReason: "reused-red-baseline-attribution",
                    SourceReceiptIds: [receipt.ReceiptId, routedReceiptId]),
                resolvedReceipt);
            _recordFindingEvidenceRequest(goal.Id, requestingTask.Id,
                $"finding-evidence disposition=reused-red-baseline; role={requestingTask.RequiredRole}; " +
                $"task_id={requestingTask.Id}; finding_id={finding.StableId}; candidate_sha={candidateSha}; " +
                $"source_receipt_id={receipt.ReceiptId}; receipt_id={routedReceiptId}");
            arms = resolvedArms;
        }

        // TryResolveMissingBaseline only retains a candidate-only red here when every failure is inside the changes.
        if (FindingEvidenceCandidateAttribution.IsCandidateOnlyRed(candidateSha, arms, out var candidate))
        {
            decision = Route(routedReceiptId, new(batch.Findings, candidate.FailingTestIdentities!, candidate.TestResultPaths ?? []));
            return true;
        }
        if (Attribute(routedReceiptId, arms) is { } attribution)
        {
            decision = Route(routedReceiptId, attribution);
            return true;
        }
        if (CandidateRedBaselineInheritance.TryBuildUnattributableRedEscalation(
                candidateSha, arms, batch, receipt.ReceiptId, out decision, baselineReceiptId: routedReceiptId))
        {
            FindingRoundBatchCoordinator.RecordOutcome(this, goal, requestingTask, candidateSha,
                findingRoundFingerprint, batchBasisIdentity, batch, "unavailable", routedReceiptId, decision.Evidence);
            return true;
        }

        decision = FailedGoalFindingObservation.Observed(
            FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired,
            $"Reusable candidate RED receipt {routedReceiptId} at candidate {candidateSha} for finding {finding.StableId} " +
            "could not be attributed to a Developer-owned finding. No paid worker was dispatched.");
        FindingRoundBatchCoordinator.RecordOutcome(this, goal, requestingTask, candidateSha,
            findingRoundFingerprint, batchBasisIdentity, batch, "unavailable", routedReceiptId, decision.Evidence);
        return true;
    }

    internal static FailedGoalFindingObservation BuildActionableCandidateRedDecision(
        Goal goal,
        TaskSpec requestingTask,
        string candidateSha,
        string receiptId,
        ActionableCandidateRedAttribution attribution,
        string? additionalDetail = null)
    {
        var developer = FindUpstreamDeveloperTask(goal, requestingTask);
        var findingIds = string.Join(",", attribution.Findings.Select(finding => finding.StableId));
        var failingTests = string.Join(",", attribution.FailingTestIdentities);
        return developer is null
            ? FailedGoalFindingObservation.Observed(
                FailedGoalFindingObservationKind.FindingActionableRedRouteUnavailable,
                $"Actionable candidate RED receipt {receiptId} at candidate {candidateSha} could not be routed because no upstream Developer task exists; " +
                $"finding_ids={findingIds}; failing_tests={failingTests}. No downstream Tester or Reviewer was started.")
            : FailedGoalFindingObservation.Routed(
                FailedGoalFindingObservationKind.FindingActionableRed,
                developer.Id,
                BuildFailedGoalAttemptIdentity(developer),
                AppendActionableCandidateRedFailureDetail(
                    FindingEvidenceCandidateAttribution.FormatActionableCandidateRedMessage(candidateSha, receiptId, findingIds,
                        attribution.FailingTestIdentities, additionalDetail, attribution.BaselineFailingTestIdentities),
                    receiptId, attribution.FailingTestIdentities, attribution.CandidateTestResultPaths),
                null);
    }

    internal static TaskSpec? FindUpstreamDeveloperTask(Goal goal, TaskSpec requestingTask) =>
        goal.Tasks.TakeWhile(task => task.Id != requestingTask.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer);

    internal bool EveryFailingTestIsInsideCandidateChanges(Goal goal, FindingEvidenceBatch batch,
        IReadOnlyList<string> failingTestIdentities, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages = null) =>
        MeasureFailureSource(goal, batch, failingTestIdentities, revisions, () => () => _getLandingFileScopes(goal), null, failureMessages)!.Value;

    internal bool? TryEveryFailingTestIsInsideCandidateChanges(Goal goal, FindingEvidenceBatch batch,
        IReadOnlyList<string> failingTestIdentities, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages = null) =>
        MeasureFailureSource(goal, batch, failingTestIdentities, revisions,
            () => _prepareRecoveryFailureSourceChangedPaths(goal), _recoveryFailureSourceChangedPaths, failureMessages);
    internal Task? FailureSourceChangedPathReadForTests(GoalId goalId) => _recoveryFailureSourceChangedPaths.ReadForTests(goalId);
    internal bool HasFailureSourceVerdictForTests(GoalId goalId) => _recoveryFailureSourceVerdicts.HasVerdictForTests(goalId);

    private bool? MeasureFailureSource(Goal goal, FindingEvidenceBatch batch, IReadOnlyList<string> failingTestIdentities,
        RecoveryFailureSourceVerdictMemo.RevisionPair? revisions, Func<Func<IReadOnlyList<string>>> prepareChangedPaths,
        RecoveryFailureSourceChangedPathReads? changedPathReads,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? failureMessages) =>
        ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-failure-source",
            () => _recoveryFailureSourceVerdicts.GetVerdict(goal.Id, _executionDirectory, batch.TypedRequest,
                failingTestIdentities, prepareChangedPaths, FindingFailureSources, revisions, _cohortWorkspace?.IntegrationBranch,
                RecoveryCandidateRevision is null ? null : () => ReadRecoveryCandidateRevision(goal), PreTesterMainRevision,
                changedPathReads, failureMessages));

    internal static string NormalizeFindingEvidencePath(string? path) =>
        (path ?? string.Empty).Replace('\\', '/').Trim().TrimStart('.', '/');

    internal ConductorParallelAcceptanceRunResult RunPreReviewBaselineArmFocusedEvidence(
        ConductorParallelAcceptanceCandidate candidate,
        string request,
        DotnetBuildEnvironmentLease? stableSlotLease,
        bool runBaselineArm,
        CancellationToken cancellationToken,
        FindingEvidenceNegativeControl? negativeControl = null, IReadOnlyList<string>? revertPaths = null, FindingEvidenceMutation? mutation = null,
        KeyedRepositoryEvidenceTarget? repositoryTarget = null) =>
        ConductorParallelAcceptanceRunResult.Focused(
            candidate,
            SelectFindingEvidenceAttemptRunner(candidate, runBaselineArm, runBaselineArm ? null : negativeControl, revertPaths, mutation, repositoryTarget)(
                candidate.Goal, request, stableSlotLease, cancellationToken));

    private Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult>
        SelectFindingEvidenceAttemptRunner(
            ConductorParallelAcceptanceCandidate candidate, bool runBaselineArm, FindingEvidenceNegativeControl? negativeControl,
            IReadOnlyList<string>? revertPaths, FindingEvidenceMutation? mutation, KeyedRepositoryEvidenceTarget? repositoryTarget)
    {
        return runBaselineArm && candidate.MainHeadSha is { } mainHead &&
            _cohortWorkspace is { } workspace && _cohortAcceptanceVerifier is { } verifier
            ? CreatePinnedBaselineRunner(candidate, mainHead, workspace, verifier, repositoryTarget)
            : SelectFindingEvidenceRunner(negativeControl, runBaselineArm, revertPaths, mutation, repositoryTarget);
    }
}
