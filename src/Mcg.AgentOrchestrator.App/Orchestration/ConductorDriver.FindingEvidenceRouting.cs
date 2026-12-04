using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    private readonly HashSet<(TaskId Task, string Guard)> _resolvedMissingBaselineRequests = [];
    internal Action<GoalId, TaskId, FindingEvidenceRequestReceipt, string>? FindingEvidenceRequestReceiptRecorder { get; set; }
    internal SelectedExecutionGateMissDetector? GateMissDetector { get; set; }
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
        var deferRerunReconciliation =
            requestContext?.BatchId.EndsWith("-candidate-rerun", StringComparison.Ordinal) == true &&
            (attemptDecision.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed &&
             attemptDecision.Run?.Exception is not (
                 DotnetBuildSlotsBusyException or BuildLockBlockedException or OperationCanceledException) ||
             attemptDecision.Kind == ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun &&
             IsFocusedEvidenceExecutionFault(attemptDecision.Attempt.Outcome));
        if ((requestContext?.RunBaselineArm == true || deferRerunReconciliation) &&
            attemptDecision.Run?.Exception is not (
                DotnetBuildSlotsBusyException or BuildLockBlockedException or OperationCanceledException) &&
            attemptDecision.Attempt.Outcome is not (
                ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot or
                ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock or
                ConductorParallelAcceptanceAttemptOutcome.Cancelled or
                ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred or
                ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable or
                ConductorParallelAcceptanceAttemptOutcome.StaleCandidate))
        {
            return;
        }

        _focusedEvidenceAttemptCoordinator.MarkReconciled(attemptDecision.Attempt);
    }

    internal static bool IsFocusedEvidenceExecutionFault(ConductorParallelAcceptanceAttemptOutcome outcome) =>
        outcome is
            ConductorParallelAcceptanceAttemptOutcome.ProcessDied or
            ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts or
            ConductorParallelAcceptanceAttemptOutcome.LaunchFailed or
            ConductorParallelAcceptanceAttemptOutcome.Faulted or
            ConductorParallelAcceptanceAttemptOutcome.GateEngineFault;

    private bool TryRestorePendingBaselineCandidate(
        Goal goal,
        string request,
        string candidateSha,
        ConductorFocusedEvidenceRequestContext requestContext,
        out FocusedEvidenceRunResult evidence,
        out ConductorParallelAcceptanceAttempt? evidenceAttempt)
    {
        evidence = null!;
        evidenceAttempt = _focusedEvidenceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value])
            .LastOrDefault(attempt =>
                attempt.FocusedEvidenceRunsBaselineArm &&
                string.Equals(attempt.FocusedExecutionBasisIdentity, requestContext.ExecutionBasisIdentity, StringComparison.Ordinal) &&
                string.Equals(attempt.BranchHeadSha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(attempt.FindingRoundFingerprint, requestContext.FindingRoundFingerprint, StringComparison.Ordinal) &&
                string.Equals(attempt.FocusedEvidenceBatchId, requestContext.BatchId + "-baseline-arm", StringComparison.Ordinal) &&
                string.Equals(attempt.FocusedEvidenceRequest, request, StringComparison.Ordinal));
        if (evidenceAttempt is null)
        {
            return false;
        }

        evidence = evidenceAttempt.CandidateEvidenceBeforeBaseline ??
            throw new InvalidDataException(
                $"Baseline attempt {evidenceAttempt.AttemptId} has no saved candidate evidence.");
        return true;
    }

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
        bool allowDeveloperSourceRepair = false)
    {
        evidence = initialEvidence;
        arms = initialArms;
        receiptIdentity = batch.Identity;
        decision = FailedGoalFindingObservation.None;
        if (!FindingEvidenceCandidateAttribution.IsCandidateOnlyRed(candidateSha, initialArms, out var candidateOnlyRed) ||
            (allowDeveloperSourceRepair && !initialEvidence.IsValidEvidence &&
             DeveloperSourceRepairEligibility.Attribute(goal, requestingTask, candidateSha, initialArms, batch) is not null) ||
            EveryFailingTestIsInsideCandidateChanges(
                goal, batch, candidateOnlyRed.FailingTestIdentities ?? []))
        {
            return true;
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
        if (!TryReconcileFocusedEvidenceAttempt(
                goal, policy, batch.Request, candidateSha, "finding-baseline-arm", baselineContext,
                out var baselineEvidence, out var baselineAttempt, out decision, out var attemptKind))
        {
            if (attemptKind is null or ConductorParallelAcceptanceAttemptDecisionKind.Started or
                    ConductorParallelAcceptanceAttemptDecisionKind.Running || baselineAttempt is null ||
                !IsFocusedEvidenceExecutionFault(baselineAttempt.Outcome))
            {
                return false;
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
        if (baseline is null || baseline.Disposition is
                FindingEvidenceArmDisposition.ApparatusFailure or FindingEvidenceArmDisposition.Inconclusive)
        {
            var reason = baseline is null
                ? "baseline arm absent from focused evidence result"
                : $"baseline arm {baseline.Disposition}: {baseline.Summary}";
            return RecordMissingBaselineAndRoute(
                goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
                requestContext, requestIdentity,
                candidateReceiptId, initialEvidence, initialArms, baselineAttempt!, baselineAttempt?.ResultPath,
                reason, stageRerunSuppressions, out decision);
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
        ConductorParallelAcceptanceAttempt baselineAttempt,
        string? resultPath,
        string reason,
        Action<FindingRoundRedCoverage.Delivery>? stageRerunSuppressions,
        out FailedGoalFindingObservation decision)
    {
        var guard = BuildMissingBaselineGuard(candidateSha, findingRoundFingerprint, requestIdentity, requestContext);
        var receipt = new FindingEvidenceReceipt(
            receiptId, candidateSha, batch.TypedRequest, candidateEvidence.Accepted,
            candidateEvidence.IsValidEvidence, candidateEvidence.Summary, candidateArms,
            FindingRoundFingerprint: findingRoundFingerprint,
            ExecutionBasisIdentity: requestContext.ExecutionBasisIdentity,
            NegativeControlOutcome: candidateEvidence.NegativeControlOutcome,
            RevertPathsRejection: candidateEvidence.RevertPathsRejection);
        foreach (var finding in batch.Findings)
        {
            _recordFindingEvidenceOutcome(
                goal.Id, requestingTask.Id, finding.StableId,
                new FindingEvidenceOutcome(
                    Honoured: true, ReceiptId: receiptId,
                    Detail: $"Baseline arm absent: {reason}",
                    ResultReason: FindingEvidenceOutcomeReason.CandidateRed,
                    RequestedSelectionIdentity: requestIdentity,
                    DecisionReason: "baseline-arm-absent"),
                receipt);
        }

        RecordFindingEvidenceRequestReceipt(
            goal.Id, requestingTask.Id,
            new(guard, FindingEvidenceRequestReceipt.BuildRerunGuard(guard), requestingTask.Id.Value,
                candidateSha, findingRoundFingerprint, FindingEvidenceRequestReceiptDecision.BaselineArmAbsent,
                receiptId, null, FindingEvidenceRequestReceiptHold.UnconfirmedRedRouting),
            $"finding-evidence disposition=baseline-arm-absent; {guard}; receipt_id={receiptId}; " +
            $"result_path={resultPath ?? "none"}; reason={TrimForConductorMessage(reason)}");
        TryRaiseMissingBaselineNotice(goal, guard, receiptId, resultPath, reason);
        _resolvedMissingBaselineRequests.Add((requestingTask.Id, guard));
        _focusedEvidenceAttemptCoordinator.MarkReconciled(baselineAttempt);
        return RouteUnconfirmedCandidateRed(
            goal, requestingTask, policy, batch, candidateSha, findingRoundFingerprint,
            requestContext, receiptId, guard, stageRerunSuppressions, out decision);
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
        out FailedGoalFindingObservation decision)
    {
        var rerunGuard = FindingEvidenceRequestReceipt.BuildRerunGuard(guard);
        var (terminal, hasRequest) = FindingEvidenceRequestTimeline.ReadRerun(
            goal.Timeline, requestingTask.Id, candidateSha, findingRoundFingerprint, guard, rerunGuard);
        if (terminal is not null)
        {
            decision = FindingEvidenceRequestTimeline.IsGreen(terminal)
                ? BuildCandidateRerunGreenDecision(
                    goal, requestingTask, candidateSha, batch, requestContext,
                    FindingEvidenceRequestTimeline.RequireReceiptId(terminal, "candidate-rerun-green"))
                : BuildBaselineExecutionFailureEscalation(candidateSha, batch, terminal.OriginalReceiptId ?? originalReceiptId);
            return false;
        }

        if (!hasRequest)
        {
            RecordFindingEvidenceRequestReceipt(goal.Id, requestingTask.Id,
                new(guard, rerunGuard, requestingTask.Id.Value, candidateSha, findingRoundFingerprint,
                    FindingEvidenceRequestReceiptDecision.CandidateRerunRequested, null, originalReceiptId, null),
                $"finding-evidence disposition=candidate-rerun-requested; {guard}; original_receipt_id={originalReceiptId}");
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
                decision = BuildBaselineExecutionFailureEscalation(candidateSha, batch, originalReceiptId);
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
        var confirmedRed = rerun.Accepted && candidate is
        {
            Accepted: true,
            Disposition: FindingEvidenceArmDisposition.Red,
            Passed: false,
            FailingTestIdentities.Count: > 0
        } && string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase);
        var (receiptDecision, disposition) = green
            ? (FindingEvidenceRequestReceiptDecision.CandidateRerunGreen, "green")
            : confirmedRed
                ? (FindingEvidenceRequestReceiptDecision.CandidateRerunRed, "red")
                : (FindingEvidenceRequestReceiptDecision.CandidateRerunUnusable, "unusable");
        var rerunReceiptId = CreateFindingEvidenceReceiptId(
            candidateSha, findingRoundFingerprint, batch.Identity + ":candidate-rerun", requestContext.ExecutionBasisIdentity);
        void RecordTerminal() => RecordFindingEvidenceRequestReceipt(goal.Id, requestingTask.Id,
            new(guard, rerunGuard, requestingTask.Id.Value, candidateSha, findingRoundFingerprint, receiptDecision,
                rerunReceiptId, originalReceiptId, green ? null : FindingEvidenceRequestReceiptHold.Escalation),
            $"finding-evidence disposition=candidate-rerun-{disposition}; {guard}; " +
            $"receipt_id={rerunReceiptId}; original_receipt_id={originalReceiptId}");
        if (green)
        {
            var receipt = new FindingEvidenceReceipt(
                rerunReceiptId, candidateSha, batch.TypedRequest, rerun.Accepted,
                rerun.IsValidEvidence, rerun.Summary, rerunArms,
                FindingRoundFingerprint: findingRoundFingerprint,
                ExecutionBasisIdentity: requestContext.ExecutionBasisIdentity ??
                    BuildFindingEvidenceExecutionBasisIdentity(_getFindingEvidenceEngineSettings(goal)));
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
                RecordTerminal();
                stageRerunSuppressions?.Invoke(new(rerunReceiptId, batch.Findings, [rerunReceiptId]));
            });
            decision = BuildCandidateRerunGreenDecision(
                goal, requestingTask, candidateSha, batch, requestContext, rerunReceiptId);
            return false;
        }
        RecordTerminal();
        if (rerunAttempt is not null) _focusedEvidenceAttemptCoordinator.MarkReconciled(rerunAttempt);
        decision = BuildBaselineExecutionFailureEscalation(candidateSha, batch, originalReceiptId);
        return false;
    }

    private FailedGoalFindingObservation BuildCandidateRerunGreenDecision(
        Goal goal, TaskSpec requestingTask, string candidateSha,
        FindingEvidenceBatch batch, ConductorFocusedEvidenceRequestContext requestContext,
        string receiptId) =>
        requestContext.RequestDispositions.Any(disposition =>
            disposition.Disposition.StartsWith("pending-", StringComparison.Ordinal))
            ? FailedGoalFindingObservation.Observed(
                FailedGoalFindingObservationKind.FindingEvidencePending,
                "The candidate re-run was GREEN; another distinct request from the same finding round remains pending.")
            : BuildCappedFindingEvidenceDeliveryRetry(
                goal, requestingTask, candidateSha, batch.Findings, [receiptId],
                "The candidate re-run was GREEN after baseline execution failed.");

    internal static FailedGoalFindingObservation BuildBaselineExecutionFailureEscalation(
        string candidateSha, FindingEvidenceBatch batch, string receiptId) =>
        FailedGoalFindingObservation.Observed(
            FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired,
            $"Baseline execution failure for candidate RED finding(s) " +
            $"{string.Join(',', batch.Findings.Select(finding => finding.StableId))} at candidate {candidateSha}; " +
            $"candidate_receipt_id={receiptId}; baseline_receipt_id={receiptId}. No worker was dispatched.");

    private void TryRaiseMissingBaselineNotice(
        Goal goal, string guard, string receiptId, string? resultPath, string reason)
    {
        var storeDirectory = ConductorAttentionStoreDirectory.Resolve(_cohortWorkspace, _executionDirectory);
        if (storeDirectory is null || !Directory.Exists(storeDirectory))
        {
            return;
        }

        try
        {
            CollaborationItemStore.ForDirectory(storeDirectory).RaiseAsync(
                CollaborationItemType.Notice, goal.Id.Value,
                "Baseline arm absent from focused finding evidence",
                $"{guard}; receipt_id={receiptId}; result_path={resultPath ?? "none"}; reason={reason}. " +
                "Candidate RED will be re-run once at this candidate; no Developer was dispatched.",
                "finding-baseline-arm-absent:" + goal.Id.Value + ":" + receiptId,
                CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Baseline-arm notice failed after finding outcome was recorded: {guard}; receipt_id={receiptId}; {ex}");
        }
    }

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

    private static string BuildMissingBaselineGuard(string candidate, string round, string request,
        ConductorFocusedEvidenceRequestContext context) =>
        $"candidate_sha={candidate}; finding_round={round}; request_identity={request}; " +
        $"execution_basis={context.ExecutionBasisIdentity ?? "none"}";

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
            return FailedGoalFindingObservation.Observed(FailedGoalFindingObservationKind.FindingEvidencePending,
                $"Reviewer evidence continuation held: {reason}; candidate_sha={candidateSha}.");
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
        FindingEvidenceBatch batch) =>
        FindingEvidenceCandidateAttribution.TryAttribute(candidateSha, arms, batch,
            failures => EveryFailingTestIsInsideCandidateChanges(goal, batch, failures));

    private bool TryRouteReusableRedFindingEvidence(
        Goal goal,
        TaskSpec requestingTask,
        ReviewFinding finding,
        FindingEvidenceRequest request,
        string executorRequest,
        string requestIdentity,
        string candidateSha,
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
                SelectedExecutionGateMissDetector.Observe(GateMissDetector, goal.Id, requestingTask.Id, receiptId, evidenceArms, _recordTaskNote), batch);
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
            requestDispositions, ExecutionBasisIdentity: executionBasisIdentity);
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
                existingCandidateReceiptId: receipt.ReceiptId, stageRerunSuppressions: stageRerunSuppressions))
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
                routedReceiptId,
                candidateSha,
                request,
                evidence.Accepted,
                evidence.IsValidEvidence,
                evidence.Summary,
                resolvedArms,
                requestDispositions,
                findingRoundFingerprint,
                executionBasisIdentity);
            _recordFindingEvidenceOutcome(
                goal.Id,
                requestingTask.Id,
                finding.StableId,
                new FindingEvidenceOutcome(
                    Honoured: true,
                    ReceiptId: routedReceiptId,
                    ResultReason: FindingEvidenceOutcomeReason.CandidateRed,
                    RequestedSelectionIdentity: requestIdentity,
                    DecisionReason: "reused-red-baseline-attribution",
                    SourceReceiptIds: [receipt.ReceiptId, routedReceiptId]),
                resolvedReceipt);
            _recordFindingEvidenceRequest(
                goal.Id,
                requestingTask.Id,
                $"finding-evidence disposition=reused-red-baseline; role={requestingTask.RequiredRole}; " +
                $"task_id={requestingTask.Id}; finding_id={finding.StableId}; candidate_sha={candidateSha}; " +
                $"source_receipt_id={receipt.ReceiptId}; receipt_id={routedReceiptId}");
            arms = resolvedArms;
        }

        var attribution = Attribute(routedReceiptId, arms);
        if (attribution is not null)
        {
            decision = Route(routedReceiptId, attribution);
            return true;
        }
        if (CandidateRedBaselineInheritance.TryBuildUnattributableRedEscalation(
                candidateSha, arms, batch, routedReceiptId, out decision))
        {
            FindingRoundBatchCoordinator.RecordOutcome(this, goal, requestingTask, candidateSha,
                findingRoundFingerprint, batchBasisIdentity, batch, "unavailable", routedReceiptId, decision.Evidence);
            return true;
        }

        decision = FailedGoalFindingObservation.Observed(
            FailedGoalFindingObservationKind.FindingOperatorEvidenceRequired,
            $"Reusable candidate RED receipt {routedReceiptId} at candidate {candidateSha} for finding {finding.StableId} " +
            "could not be attributed without Baseline evidence. No paid worker was dispatched.");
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
                    FormatActionableCandidateRedMessage(candidateSha, receiptId, findingIds,
                        attribution.FailingTestIdentities, additionalDetail, attribution.BaselineFailingTestIdentities),
                    receiptId, attribution.FailingTestIdentities, attribution.CandidateTestResultPaths),
                null);
    }

    internal static TaskSpec? FindUpstreamDeveloperTask(Goal goal, TaskSpec requestingTask) =>
        goal.Tasks.TakeWhile(task => task.Id != requestingTask.Id)
            .LastOrDefault(task => task.RequiredRole == AgentRole.Developer);

    private static string FormatActionableCandidateRedMessage(
        string candidateSha,
        string receiptId,
        string findingIds,
        IReadOnlyList<string> failingTestIdentities,
        string? additionalDetail = null,
        IReadOnlyList<string>? baselineFailingTestIdentities = null) =>
        $"ACTIONABLE_CANDIDATE_RED candidate_sha={candidateSha}; receipt_id={receiptId}; finding_ids={findingIds}; " +
        $"failing_tests={string.Join(',', failingTestIdentities)}" +
        (baselineFailingTestIdentities is null ? "" : $"; baseline_failures={CandidateRedBaselineInheritance.FormatIdentities(baselineFailingTestIdentities)}") +
        $". {additionalDetail} Repair the Developer-owned source/test anchor before any remaining focused evidence or downstream verification runs.";

    private bool EveryFailingTestIsInsideCandidateChanges(
        Goal goal,
        FindingEvidenceBatch batch,
        IReadOnlyList<string> failingTestIdentities) => ConductorTickStepLedger.MeasureWithinWalk("walk-recovery-failure-source",
            () => EveryFailingTestIsInsideCandidateChangesCore(goal, batch, failingTestIdentities));

    private bool EveryFailingTestIsInsideCandidateChangesCore(Goal goal, FindingEvidenceBatch batch, IReadOnlyList<string> failingTestIdentities)
    {
        // The home change/source inventory cannot attribute a failure in another repository.
        // Keyed requests need their selected repository's baseline arm instead.
        if (!FindingEvidenceRequestNormalization.IsHomeRepository(batch.TypedRequest.Repository)) return false;
        var changedPaths = _getLandingFileScopes(goal)
            .Select(NormalizeFindingEvidencePath)
            .Where(path => path.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changedPaths.Count == 0 || failingTestIdentities.Count == 0)
        {
            return false;
        }

        var sourceRoot = string.IsNullOrWhiteSpace(_executionDirectory)
            ? Directory.GetCurrentDirectory()
            : _executionDirectory;
        var goalWorktree = GoalWorktrees.TryResolve(sourceRoot, goal.Id);
        // One request per root: each fresh Request re-parses the whole test project on the tick thread.
        var goalSources = goalWorktree is null ? null : FindingFailureSources(goalWorktree);
        var rootSources = FindingFailureSources(sourceRoot);
        return failingTestIdentities.All(identity =>
            batch.TypedRequest.Selections.Any(selection =>
                (goalSources?.ResolveSourcePaths(selection.TestProject, identity) ?? [])
                    .Concat(rootSources.ResolveSourcePaths(selection.TestProject, identity))
                    .Select(NormalizeFindingEvidencePath)
                    .Any(changedPaths.Contains)));
    }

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
            SelectFindingEvidenceRunner(runBaselineArm ? null : negativeControl, runBaselineArm, revertPaths, mutation, repositoryTarget)(
                candidate.Goal, request, stableSlotLease, cancellationToken));
}
