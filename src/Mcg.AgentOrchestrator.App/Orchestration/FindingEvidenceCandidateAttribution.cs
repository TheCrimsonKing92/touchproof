using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorDriver;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Candidate/baseline comparison is independent of conductor lifecycle state.
internal static class FindingEvidenceCandidateAttribution
{
    internal static FindingEvidenceReceipt? FindCurrentBaselineReceipt(
        TaskSpec task, string findingId, string requestIdentity, string candidateSha, string round, string basis)
    {
        var receiptId = CreateFindingEvidenceReceiptId(candidateSha, round, requestIdentity + ":baseline-arm", basis);
        return task.LastVerification?.FindingEvidenceReceipts?.FirstOrDefault(receipt =>
            receipt is { Accepted: true, Passed: false } && receipt.ReceiptId == receiptId &&
            string.Equals(receipt.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
            receipt.FindingRoundFingerprint == round && receipt.ExecutionBasisIdentity == basis &&
            (receipt.RequestDispositions ?? []).Any(disposition =>
                disposition.FindingStableId == findingId && disposition.RequestIdentity == requestIdentity));
    }

    internal static bool IsCandidateOnlyRed(
        string candidateSha,
        IReadOnlyList<FindingEvidenceArmReceipt> arms,
        out FindingEvidenceArmReceipt candidate)
    {
        candidate = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate)!;
        return candidate is
            {
                Accepted: true,
                Disposition: FindingEvidenceArmDisposition.Red,
                FailingTestIdentities.Count: > 0
            } &&
            string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase) &&
            arms.All(arm => arm.Arm != FindingEvidenceArm.Baseline);
    }

    internal static ActionableCandidateRedAttribution? TryAttribute(
        string candidateSha, IReadOnlyList<FindingEvidenceArmReceipt> arms, FindingEvidenceBatch batch,
        Func<FindingEvidenceArmReceipt, bool> everyFailingTestIsInsideCandidateChanges)
    {
        var candidate = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var baseline = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Baseline);
        if (candidate is not { Accepted: true, Disposition: FindingEvidenceArmDisposition.Red,
                FailingTestIdentities.Count: > 0 } ||
            !string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase) ||
            (baseline is null && !everyFailingTestIsInsideCandidateChanges(candidate)))
            return null;

        var (failures, baselineFailures) = CandidateRedBaselineInheritance.AttributableFailures(candidate, baseline);
        if (failures is null) return null;
        var attributableFindings = new List<ReviewFinding>();
        var attributableFailingTests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in batch.Members)
        {
            var matchingFailures = batch.Members.Count == 1
                ? failures
                : failures.Where(failingIdentity => member.TypedRequest.Selections.Any(selection =>
                    FindingEvidenceFailureSelectionMatch.Matches(failingIdentity, selection.TestClass.Trim()))).ToArray();
            if (matchingFailures is not { Count: > 0 }) continue;

            var developerFindings = member.Findings.Where(finding =>
                finding.Category is not (FindingCategory.OperatorOwned or FindingCategory.SpecDefect or FindingCategory.AcceptanceOwned) &&
                IsDeveloperOwnedFindingAnchor(finding.Location.File));
            foreach (var finding in developerFindings)
            {
                attributableFindings.Add(finding);
                attributableFailingTests.UnionWith(matchingFailures);
            }
        }
        return attributableFindings.Count == 0 ? null : new ActionableCandidateRedAttribution(
            attributableFindings.DistinctBy(finding => finding.StableId).ToArray(),
            attributableFailingTests.ToArray(), candidate.TestResultPaths ?? [], baselineFailures);
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>>? ReadCandidateFailureMessages(
        FindingEvidenceArmReceipt candidate)
    {
        if (candidate.FailingTestIdentities is not { Count: > 0 } identities ||
            (candidate.TestResultPaths is not { Count: > 0 } && candidate.NormalizedTestResultPaths is not { Count: > 0 }))
            return null;

        var failingIdentities = identities.Where(identity => !string.IsNullOrWhiteSpace(identity))
            .Select(identity => identity.Trim()).ToHashSet(StringComparer.Ordinal);
        var check = new AcceptanceCheckResult("finding-evidence candidate arm", false, null, null,
            TestResultPaths: candidate.TestResultPaths);
        // The arm receipt records native normalized results separately from TRX results.
        var normalizedSource = new NormalizedTestResultSource();
        var normalizedFailures = (candidate.NormalizedTestResultPaths ?? [])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(normalizedSource.Read)
            .Where(result => result.Status == TestResultReadStatus.Readable)
            .SelectMany(ReceiptTestFailureReader.ProjectFailures);

        return ReceiptTestFailureReader.Read(check).Concat(normalizedFailures)
            .Where(failure => AcceptanceTrxOutcomeTaxonomy.IsFatal(failure.Outcome) &&
                failure.TestName is { } name && failingIdentities.Contains(name) &&
                !string.IsNullOrWhiteSpace(failure.Message))
            .GroupBy(failure => failure.TestName!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyList<string>)group.Select(failure => failure.Message!).ToArray(),
                StringComparer.Ordinal);
    }

    internal static string FormatActionableCandidateRedMessage(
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

    internal static bool IsDeveloperOwnedFindingAnchor(string path) =>
        string.Equals(path, ReviewFindingConvergence.NoFileAnchor, StringComparison.Ordinal) ||
        RepositoryOwnershipMap.Classify(path).Area is RepositoryOwnershipArea.Source or
            RepositoryOwnershipArea.Test or RepositoryOwnershipArea.SharedInfrastructure;
}

internal static class FindingBaselineRecovery
{
    internal const string RepeatedRedWithoutBaseline = "baseline arm unstarted after 2 identical candidate reds";

    internal static bool ShouldDeferAttemptReconciliation(ConductorFocusedEvidenceRequestContext? requestContext,
        ConductorParallelAcceptanceAttemptDecision attemptDecision)
    {
        var deferRerunReconciliation =
            requestContext?.BatchId.EndsWith("-candidate-rerun", StringComparison.Ordinal) == true &&
            (attemptDecision.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed &&
             attemptDecision.Run?.Exception is not (
                 DotnetBuildSlotsBusyException or BuildLockBlockedException or OperationCanceledException) ||
             attemptDecision.Kind == ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun &&
             IsFocusedEvidenceExecutionFault(attemptDecision.Attempt.Outcome));
        return (requestContext?.RunBaselineArm == true || deferRerunReconciliation) &&
            attemptDecision.Run?.Exception is not (
                DotnetBuildSlotsBusyException or BuildLockBlockedException or OperationCanceledException) &&
            attemptDecision.Attempt.Outcome is not (
                ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot or
                ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock or
                ConductorParallelAcceptanceAttemptOutcome.Cancelled or
                ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred or
                ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable or
                ConductorParallelAcceptanceAttemptOutcome.StaleCandidate);
    }

    internal static string BuildMissingBaselineGuard(string candidate, string round, string request,
        ConductorFocusedEvidenceRequestContext context) =>
        $"candidate_sha={candidate}; finding_round={round}; request_identity={request}; " +
        $"execution_basis={context.ExecutionBasisIdentity ?? "none"}";

    internal static string? ReadBaselineMainHead(OrchestratorWorkspace? workspace, Goal goal,
        ConductorFocusedEvidenceRequestContext context, RecoveryFailureSourceVerdictMemo.RevisionPair? revisions,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveAcceptanceHeads)
    {
        if (workspace is null)
            return resolveAcceptanceHeads(goal).MainHeadSha ?? revisions?.IntegrationTip ?? "fixture-main-revision";

        if (context.RepositoryTarget is { } target)
            return GitRevisionReader.Shared.TryResolve(target.WorktreePath, target.IntegrationBranch + "^{commit}", out var head)
                ? head : null;

        return revisions?.IntegrationTip ??
            ConductorGitRevisionReader.TryReadGoalPair(workspace.ExecutionDirectory, workspace.IntegrationBranch, goal.Id)?.MainRevision;
    }

    internal static bool RecordUnstartedBaselineRed(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, Goal goal, TaskSpec task,
        FindingEvidenceBatch batch, string candidateSha, ConductorFocusedEvidenceRequestContext context,
        string requestIdentity, string guard, IReadOnlyList<string> failingTests, Action<GoalId, TaskId, string> recordRequest)
    {
        var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], candidateSha, mainHeadSha: null);
        var attempt = coordinator.ReadLatestFocusedEvidenceAttempt(candidate, context.BatchId);
        if (attempt is null || attempt.FocusedEvidenceRequest != batch.Request)
            return false;

        var identities = failingTests.Select(identity => identity.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var failingSet = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(identities)));
        var prefix = $"finding-baseline-unstarted request_identity={requestIdentity}; ";
        var episode = $"{prefix}{guard}; failing_set={failingSet}; attempt=";
        var marker = episode + attempt.AttemptId;
        // Only the last observation for the request participates. A return to an older head or set
        // starts a fresh episode, and rereading the same attempt never consumes its second run.
        var previous = goal.Timeline.LastOrDefault(evt => evt.TaskId == task.Id &&
            evt.Kind == ProgressKind.FindingEvidenceRequestRecorded && evt.Message.StartsWith(prefix, StringComparison.Ordinal));
        if (previous?.Message == marker)
            return false;
        if (previous?.Message.StartsWith(episode, StringComparison.Ordinal) == true)
            return true;

        recordRequest(goal.Id, task.Id, marker);
        return false;
    }

    internal static bool HasBoundedBaselineAbsence(Goal goal, TaskId taskId, string guard, string receiptId) =>
        goal.Timeline.Any(evt => evt.TaskId == taskId && evt.Kind == ProgressKind.FindingEvidenceRequestRecorded &&
            evt.Message.StartsWith(AbsenceMessagePrefix(guard, receiptId), StringComparison.Ordinal) &&
            evt.Message.EndsWith($"; reason={RepeatedRedWithoutBaseline}", StringComparison.Ordinal));

    private static string AbsenceMessagePrefix(string guard, string receiptId) =>
        $"finding-evidence disposition=baseline-arm-absent; {guard}; receipt_id={receiptId}; ";

    internal static void PublishBaselineAbsence(Goal goal, TaskSpec task, FindingEvidenceBatch batch,
        FindingEvidenceReceipt receipt, string requestIdentity, string guard, string round, string? resultPath,
        string reason, string trimmedReason, Action<GoalId, TaskId, string, FindingEvidenceOutcome, FindingEvidenceReceipt?> recordOutcome,
        Action<GoalId, TaskId, FindingEvidenceRequestReceipt, string> recordReceipt, Func<string?> resolveNoticeStore)
    {
        foreach (var finding in batch.Findings)
        {
            recordOutcome(goal.Id, task.Id, finding.StableId, new FindingEvidenceOutcome(
                Honoured: true, ReceiptId: receipt.ReceiptId, Detail: $"Baseline arm absent: {reason}",
                ResultReason: FindingEvidenceOutcomeReason.CandidateRed, RequestedSelectionIdentity: requestIdentity,
                DecisionReason: "baseline-arm-absent"), receipt);
        }

        recordReceipt(goal.Id, task.Id,
            new(guard, FindingEvidenceRequestReceipt.BuildRerunGuard(guard), task.Id.Value,
                receipt.CandidateSha, round, FindingEvidenceRequestReceiptDecision.BaselineArmAbsent,
                receipt.ReceiptId, null, FindingEvidenceRequestReceiptHold.UnconfirmedRedRouting),
            AbsenceMessagePrefix(guard, receipt.ReceiptId) + $"result_path={resultPath ?? "none"}; reason={trimmedReason}");
        TryRaiseMissingBaselineNotice(resolveNoticeStore(), goal, guard, receipt.ReceiptId, resultPath, reason);
    }

    private static void TryRaiseMissingBaselineNotice(
        string? storeDirectory, Goal goal, string guard, string receiptId, string? resultPath, string reason)
    {
        if (storeDirectory is null || !Directory.Exists(storeDirectory))
            return;

        try
        {
            CollaborationItemStore.ForDirectory(storeDirectory).RaiseAsync(
                CollaborationItemType.Notice, goal.Id.Value,
                "Baseline arm absent from focused finding evidence",
                $"{guard}; receipt_id={receiptId}; result_path={resultPath ?? "none"}; reason={reason}. " +
                (reason == RepeatedRedWithoutBaseline
                    ? "The second candidate RED is recorded; no Developer was dispatched."
                    : "Candidate RED will be re-run once at this candidate; no Developer was dispatched."),
                "finding-baseline-arm-absent:" + goal.Id.Value + ":" + receiptId,
                CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Baseline-arm notice failed after finding outcome was recorded: {guard}; receipt_id={receiptId}; {ex}");
        }
    }

    internal static Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult>
        CreatePinnedBaselineRunner(ConductorParallelAcceptanceCandidate candidate, string mainHead,
            OrchestratorWorkspace workspace, IGoalAcceptanceVerifier verifier, KeyedRepositoryEvidenceTarget? repositoryTarget)
    {
        // Pin the integration tip used to resolve the verifier's baseline merge base.
        var executor = new FocusedFindingEvidenceExecutor(workspace with { IntegrationBranch = mainHead }, verifier);
        var pinnedTarget = repositoryTarget is null ? null : repositoryTarget with { IntegrationBranch = mainHead };
        return (goal, request, lease, token) =>
        {
            var worktree = pinnedTarget?.WorktreePath ?? GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id);
            if (worktree is null || !GitRevisionReader.Shared.TryResolve(worktree, "HEAD^{commit}", out var head) ||
                !string.Equals(head, candidate.BranchHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                const string reason = "candidate checkout unavailable at the recorded head for baseline execution";
                return new(request, Accepted: false, Passed: false, Summary: reason, Checks: [],
                    Arms: [new(FindingEvidenceArm.Baseline, mainHead, FindingEvidenceArmDisposition.Inconclusive,
                        Accepted: false, Passed: false, reason, [])]);
            }

            return executor.Run(goal, request, lease, runBaselineArm: true, token, repositoryTarget: pinnedTarget);
        };
    }
}
