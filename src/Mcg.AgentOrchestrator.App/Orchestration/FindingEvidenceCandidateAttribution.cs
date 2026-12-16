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
        Func<IReadOnlyList<string>, bool> everyFailingTestIsInsideCandidateChanges)
    {
        var candidate = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Candidate);
        var baseline = arms.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Baseline);
        if (candidate is not { Accepted: true, Disposition: FindingEvidenceArmDisposition.Red,
                FailingTestIdentities.Count: > 0 } ||
            !string.Equals(candidate.Sha, candidateSha, StringComparison.OrdinalIgnoreCase) ||
            (baseline is null && !everyFailingTestIsInsideCandidateChanges(candidate.FailingTestIdentities)))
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
        // The verifier runs the merge base of HEAD and its integration ref. Give it an
        // immutable ref and only run it when that merge base is the recorded main.
        var executor = new FocusedFindingEvidenceExecutor(workspace with { IntegrationBranch = mainHead }, verifier);
        var pinnedTarget = repositoryTarget is null ? null : repositoryTarget with { IntegrationBranch = mainHead };
        return (goal, request, lease, token) =>
        {
            FocusedEvidenceRunResult Unavailable(string reason) =>
                new(request, Accepted: false, Passed: false, Summary: reason, Checks: [],
                    Arms: [new(FindingEvidenceArm.Baseline, mainHead, FindingEvidenceArmDisposition.Inconclusive,
                        Accepted: false, Passed: false, reason, [])]);

            var worktree = pinnedTarget?.WorktreePath ?? GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id);
            if (worktree is null || !GitRevisionReader.Shared.TryResolve(worktree, "HEAD^{commit}", out var head) ||
                !string.Equals(head, candidate.BranchHeadSha, StringComparison.OrdinalIgnoreCase))
            {
                return Unavailable("candidate checkout unavailable at the recorded head for baseline execution");
            }

            var mergeBase = GitCli.Run(worktree, "merge-base", head, mainHead);
            if (!mergeBase.Succeeded || mergeBase.DrainTimedOut ||
                !string.Equals(mergeBase.Output.Trim(), mainHead, StringComparison.OrdinalIgnoreCase))
            {
                return Unavailable("the recorded integration head cannot be used as the focused evidence merge base");
            }

            var result = executor.Run(goal, request, lease, runBaselineArm: true, token, repositoryTarget: pinnedTarget);
            var baseline = result.Arms?.SingleOrDefault(arm => arm.Arm == FindingEvidenceArm.Baseline);
            return baseline is { Disposition: FindingEvidenceArmDisposition.Green or FindingEvidenceArmDisposition.Red } &&
                !string.Equals(baseline.Sha, mainHead, StringComparison.OrdinalIgnoreCase)
                ? Unavailable("the focused evidence baseline result was produced for a different head")
                : result;
        };
    }
}
