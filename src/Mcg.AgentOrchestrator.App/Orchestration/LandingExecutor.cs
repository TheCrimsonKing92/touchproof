using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.App.Orchestration;

public sealed record LandingResult(
    string GoalId,
    string GoalPrefix,
    LandingDecision Decision,
    string IntegrationBranch,
    bool MainAdvanced,
    string Message,
    string? MergeCommitSha = null,
    IReadOnlyList<string>? ChangedFiles = null,
    bool StateChanged = false);

internal enum AcceptanceCohortLandingOutcome
{
    Advanced,
    StateInvalidated,
    RetryableHold
}

internal sealed record AcceptanceCohortLandingResult(
    AcceptanceCohortLandingOutcome Outcome,
    string Message,
    string? CommitRevision = null,
    IReadOnlyList<AcceptanceCohortCoverage>? Coverage = null,
    MergeTrainLandingEvidenceGaps? EvidenceGaps = null)
{
    public bool MainAdvanced => Outcome == AcceptanceCohortLandingOutcome.Advanced;
    internal IReadOnlySet<GoalId>? CriterionEvidenceBlockedGoalIds { get; init; }
    internal AcceptanceCohortReceipt? DisposedReceipt { get; init; }
}

internal static partial class LandingExecutor
{
    public const string IntegrationBranchName = "integration";
    private const string TempWorktreeDirName = ".orchestrator-integration-tmp";
    private const string LandingAnchorRefPrefix = "refs/orchestrator/landing/";
    private const string OwnershipHoldReasonPrefix = LandingPolicy.OwnershipHoldReasonPrefix;
    private const string MutationHoldReasonPrefix = "landing mutation blocked:";
    private const string PostLandingConfirmationReasonPrefix =
        "goal landed previously, then post-landing confirmation failed:";
    private static readonly AsyncLocal<LandingGitRunner?> GitRunnerOverride = new();

    internal static Func<string, string[], GitCli.GitResult> GitRunner => GitRunnerOverride.Value?.Run ?? GitCli.Run;

    // Scopes follow normal ExecutionContext inheritance and are disposed in reverse creation order in the owning flow.
    internal static IDisposable UseGitRunner(Func<string, string[], GitCli.GitResult> runner,
        Func<string, string, string[], GitCli.GitResult>? standardInputRunner = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var scope = new GitRunnerScope(GitRunnerOverride.Value);
        GitRunnerOverride.Value = new(runner, standardInputRunner);
        return scope;
    }

    private sealed record LandingGitRunner(Func<string, string[], GitCli.GitResult> Run,
        Func<string, string, string[], GitCli.GitResult>? RunWithInput);

    private sealed class GitRunnerScope(LandingGitRunner? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                GitRunnerOverride.Value = previous;
        }
    }

    public static LandingResult Execute(
        AgentOrchestratorKernel kernel,
        Goal goal,
        OrchestratorWorkspace workspace,
        ConductorAutonomyPolicy? policy = null,
        IGoalLifecycleEventWriter? eventWriter = null,
        Func<string?>? mutationBlocker = null,
        IClock? promotionClock = null,
        IPullRequestPublisher? pullRequestPublisher = null)
    {
        var executionDirectory = workspace.ExecutionDirectory;
        var goalPrefix = goal.Id.Value[..8];
        var goalBranch = GoalWorktrees.BranchName(goal.Id);

        if (!BranchExists(executionDirectory, goalBranch))
        {
            throw new InvalidOperationException(
                $"Goal branch '{goalBranch}' does not exist. Create the workspace first with: workspace create {goalPrefix}");
        }

        if (!PullRequestLandingDelivery.Applies(workspace) && TryResolveCompletedLanding(
                goal,
                workspace,
                goalPrefix,
                goalBranch,
                eventWriter) is { } completedLanding)
        {
            return completedLanding;
        }

        if (!PullRequestLandingDelivery.Applies(workspace) && TryRecoverInterruptedLanding(
                kernel,
                goal,
                workspace,
                goalPrefix,
                eventWriter) is { } interruptedLanding)
        {
            return interruptedLanding;
        }

        var changedFilesResult = GoalWorktrees.ResolveChangedFilesAgainstHead(
            executionDirectory,
            goal.Id,
            GitRunner);
        var landingFacts = new LandingFacts
        {
            ChangedFilesResolved = changedFilesResult.Succeeded,
            ChangedFilesFailureReason = changedFilesResult.FailureReason
        };
        LandingPolicyDecision EvaluateLanding(int expectedRung)
        {
            var decision = LandingPolicy.Evaluate(landingFacts);
            var expectedAction = expectedRung == 0 ? LandingPolicyAction.Proceed : LandingPolicyAction.Escalate;
            if (decision.Action != expectedAction || decision.DiscriminatingRung != expectedRung)
                throw new InvalidOperationException("Landing policy decision disagrees with the executor pre-mutation check.");
            return decision;
        }
        if (!changedFilesResult.Succeeded)
        {
            var recordedDecision = EvaluateLanding(1);
            var diffDecision = new LandingDecision.Escalate(recordedDecision.Reason) { Decision = recordedDecision.ToRecord() };
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                diffDecision.Reason,
                IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(
                goal.Id,
                GoalLifecycleState.Verified,
                goal.Status,
                diffDecision.Reason,
                IntegrationBranchName);
            return new LandingResult(
                goal.Id.Value,
                goalPrefix,
                diffDecision,
                IntegrationBranchName,
                false,
                $"Landing blocked before merge: {diffDecision.Reason}");
        }

        var changedFiles = changedFilesResult.Files;
        var prospectiveEvidence = EvaluatePendingHumanInput(
            kernel, goal, workspace, ResolveRef(executionDirectory, goalBranch));
        var acceptance = GoalAcceptanceStatusProjector.Build(kernel, goal, workspace.ExecutionDirectory, workspace.IntegrationBranch);
        var acceptanceAccepted = acceptance.IsAccepted && prospectiveEvidence.Resolution.UnresolvedWaits.Count == 0 &&
            prospectiveEvidence.ObligationLines.Count == 0;
        landingFacts = landingFacts with
        {
            AcceptanceAccepted = acceptanceAccepted,
            AcceptanceHoldDescription = prospectiveEvidence.Resolution.UnresolvedWaits.Count == 0 &&
                prospectiveEvidence.ObligationLines.Count == 0
                ? acceptance.AcceptanceHoldDescription
                : acceptance.AcceptanceHoldDescription + string.Concat(
                    prospectiveEvidence.Resolution.UnresolvedWaits.Select(wait =>
                        $"  {HumanWaitKind.ProspectiveAcceptanceEvidence} {wait.RequestId.Value[..8]} " +
                        (wait.SubmissionFailure is { } failure
                            ? $"submission failed: {failure}"
                            : $"missing: {string.Join(", ", wait.MissingOrFailedTestNames)}"))) +
                string.Concat(prospectiveEvidence.ObligationLines.Select(line => $"  {line}"))
        };
        if (!acceptanceAccepted)
        {
            // A sibling landing path can complete after this attempt's initial journal read.
            // Re-read at the decision point so an irreversible landing is not reported as
            // a failed acceptance check.
            if (!PullRequestLandingDelivery.Applies(workspace) && TryResolveCompletedLanding(
                    goal,
                    workspace,
                    goalPrefix,
                    goalBranch,
                    eventWriter) is { } concurrentlyCompletedLanding)
            {
                return concurrentlyCompletedLanding;
            }

            var decision = EvaluateLanding(2);
            var acceptanceDecision = new LandingDecision.Escalate(decision.Reason)
            {
                Decision = PassedGateHoldEvidence.Attach(decision.ToRecord(), prospectiveEvidence.HoldDescription)
            };
            OperatorInbox.RecordLandingEscalation(workspace, goal, acceptanceDecision.Reason, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, acceptanceDecision.Reason, IntegrationBranchName);
            return new LandingResult(goal.Id.Value, goalPrefix, acceptanceDecision, IntegrationBranchName,
                false, $"Parked on {IntegrationBranchName}: {acceptanceDecision.Reason}");
        }

        var evidenceCandidateSha = ResolveRef(executionDirectory, goalBranch);
        var boundMainRevision = ResolveRef(executionDirectory, workspace.IntegrationBranch);
        var repairStorePath = Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName);
        SoloBaselineRepairStore? repairStore = null;
        var recheckScope = new Lazy<SoloRepairRecheckScope>(() =>
            SoloRepairRecheckScopeReader.Read(workspace, goal, evidenceCandidateSha!, boundMainRevision!));
        const string staleRepairEvidence = "the revision pair changed after baseline repair validation or normal acceptance";
        string? RepairAdmissionBlocker(string staleEvidenceReason)
        {
            if (repairStore is null && File.Exists(repairStorePath)) repairStore = new SoloBaselineRepairStore(repairStorePath);
            if (repairStore is null) return null;
            var findings = SoloBaselineRepairCoordinator.SoloRepairFindings(repairStore, goal, evidenceCandidateSha, boundMainRevision,
                (_, _, _) => recheckScope.Value);
            if (!repairStore.IsEvidenceCurrent(goal.Id.Value, findings, evidenceCandidateSha, boundMainRevision))
                return staleEvidenceReason;
            if (findings.Count == 0) return null;

            var normalGate = SoloBaselineRepairCoordinator.ReadNormalGate(executionDirectory, repairStore, goal,
                new(evidenceCandidateSha, boundMainRevision));
            if (!normalGate.Acknowledged)
                return normalGate.Blocker ?? "normal acceptance is pending for the current revision pair";

            return ResolveRef(executionDirectory, goalBranch) == evidenceCandidateSha &&
                ResolveRef(executionDirectory, workspace.IntegrationBranch) == boundMainRevision
                ? null : staleEvidenceReason;
        }
        if (RepairAdmissionBlocker("the current revision pair needs baseline repair validation and normal acceptance") is { } repairBlocker)
            return BuildMutationBlockedResult(goal, goalPrefix, repairBlocker);

        if (MultiRepositoryGoal.Applies(goal))
        {
            var tupleReceipt = new MultiRepositoryAcceptanceReceiptStore(workspace.OrchestratorDirectory).TryRead(goal.Id);
            if (tupleReceipt is not { Passed: true } || !tupleReceipt.IntegrationBases.TryGetValue("default", out var acceptedBase)
                || acceptedBase != boundMainRevision)
                return BuildMutationBlockedResult(goal, goalPrefix, "multi-repository integration base changed");
        }
        var evidenceDiagnostic = AcceptanceCriterionEvidence.RebindRecordFromPassedCandidateAndDescribeOutstanding(
            goal,
            evidenceCandidateSha,
            boundMainRevision,
            kernel, workspace.IntegrationBranch,
            executionDirectory);
        landingFacts = landingFacts with
        {
            EvidenceRebindOutstanding = evidenceDiagnostic is not null,
            EvidenceDiagnostic = evidenceDiagnostic
        };
        if (evidenceDiagnostic is not null)
        {
            var decision = EvaluateLanding(3);
            evidenceDiagnostic = decision.Reason;
            var evidenceDecision = new LandingDecision.Escalate(evidenceDiagnostic) { Decision = decision.ToRecord() };
            OperatorInbox.RecordLandingEscalation(workspace, goal, evidenceDiagnostic, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(
                goal.Id,
                GoalLifecycleState.Verified,
                goal.Status,
                evidenceDiagnostic,
                IntegrationBranchName);
            return new LandingResult(
                goal.Id.Value,
                goalPrefix,
                evidenceDecision,
                IntegrationBranchName,
                false,
                $"Parked on {IntegrationBranchName}: {evidenceDiagnostic}");
        }

        var ownershipGuard = RepositoryOwnershipMap.GuardWriteSet(changedFiles);
        landingFacts = landingFacts with
        {
            OwnershipRequiresApproval = ownershipGuard.RequiresOperatorApproval,
            AllowsAutonomousHighRiskOwnership = policy?.AllowsAutonomousHighRiskOwnership
        };
        if (LandingPolicy.OwnershipHoldApplies(landingFacts))
        {
            var holdRequests = BuildOwnershipHoldRequests(goal, executionDirectory, ownershipGuard);
            landingFacts = landingFacts with { AttributableHoldRequestCount = holdRequests.Count };
            if (holdRequests.Count > 0)
            {
                OperatorInbox.RecordOwnershipHolds(workspace, goal, holdRequests);
                var decision = EvaluateLanding(4);
                var reason = decision.Reason;
                var holdDecision = new LandingDecision.Escalate(reason) { Decision = decision.ToRecord() };
                eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, reason, "ownership-hold");
                return new LandingResult(goal.Id.Value, goalPrefix, holdDecision, IntegrationBranchName,
                    false, $"Parked on {IntegrationBranchName}: {reason}");
            }

            var unknownPolicyDecision = EvaluateLanding(5);
            var unknownReason = unknownPolicyDecision.Reason;
            var unknownDecision = new LandingDecision.Escalate(unknownReason) { Decision = unknownPolicyDecision.ToRecord() };
            OperatorInbox.RecordLandingEscalation(workspace, goal, unknownReason, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, unknownReason, IntegrationBranchName);
            return new LandingResult(goal.Id.Value, goalPrefix, unknownDecision, IntegrationBranchName,
                false, $"Parked on {IntegrationBranchName}: {unknownReason}");
        }

        if (PullRequestLandingDelivery.Applies(workspace))
            return PullRequestLandingDelivery.Deliver(kernel, goal, workspace, evidenceCandidateSha,
                pullRequestPublisher ?? new GitHubPullRequestPublisher(new ForgeProcessRunner()), eventWriter, mutationBlocker,
                promotionClock ?? new SystemClock(),
                () => RepairAdmissionBlocker(staleRepairEvidence));

        var previousIntegrationRevision = TryResolveBranch(executionDirectory, IntegrationBranchName);
        var integrationDiverged = previousIntegrationRevision is not null &&
            RunGit(executionDirectory, "merge-base", "--is-ancestor", previousIntegrationRevision, boundMainRevision).ExitCode != 0;
        landingFacts = landingFacts with
        {
            IntegrationAncestry = previousIntegrationRevision is null ? "absent" : integrationDiverged ? "diverged" : "on-bound-main"
        };
        if (integrationDiverged)
        {
            var decision = EvaluateLanding(6);
            var reason = decision.Reason;
            OperatorInbox.RecordLandingEscalation(workspace, goal, reason, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, reason, IntegrationBranchName);
            return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Escalate(reason) { Decision = decision.ToRecord() }, IntegrationBranchName,
                false, $"Parked on {IntegrationBranchName}: {reason}");
        }
        var proceedDecision = EvaluateLanding(0);

        var landingDenylist = LoadLandingDenylist(executionDirectory, boundMainRevision);
        var denylistApproval = LandingDenylistOwnerGate.Evaluate(executionDirectory, landingDenylist.Denylist,
            CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory), goal.Id.Value,
            boundMainRevision, evidenceCandidateSha, changedFiles);
        if (!denylistApproval.Approved)
        {
            OperatorInbox.RecordLandingEscalation(workspace, goal, denylistApproval.HoldReason, IntegrationBranchName);
            return BuildMutationBlockedResult(goal, goalPrefix, denylistApproval.HoldReason);
        }

        var tempPath = Path.Combine(executionDirectory, TempWorktreeDirName);
        if (IsRegisteredWorktree(executionDirectory, tempPath))
        {
            RunGit(executionDirectory, "worktree", "remove", "--force", tempPath);
        }

        string? candidateRevision = null;
        RootCheckoutLandingGuard.Inspection checkoutInspection;
        try
        {
            var blockReason = mutationBlocker?.Invoke();
            if (!string.IsNullOrWhiteSpace(blockReason))
            {
                return BuildMutationBlockedResult(goal, goalPrefix, blockReason);
            }

            if (!TryPrepareCandidateFromBoundMain(
                    goal,
                    executionDirectory,
                    tempPath,
                    boundMainRevision,
                    evidenceCandidateSha,
                    goalBranch,
                    out candidateRevision,
                    out var preparationFailure))
            {
                var conflictReason = $"landing candidate preparation failed for {goalBranch} from bound main {boundMainRevision}: {preparationFailure}";
                OperatorInbox.RecordLandingEscalation(workspace, goal, conflictReason, IntegrationBranchName);
                eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, conflictReason, IntegrationBranchName);
                return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Escalate(conflictReason), IntegrationBranchName,
                    false, $"Parked on {IntegrationBranchName}: {conflictReason}");
            }

            checkoutInspection = RootCheckoutLandingGuard.Inspect(
                GitRunner, executionDirectory, workspace.IntegrationBranch, boundMainRevision, candidateRevision!);
            if (checkoutInspection.Outcome == RootCheckoutLandingGuard.Outcome.Hold)
            {
                OperatorInbox.RecordLandingEscalation(workspace, goal, checkoutInspection.Reason!, IntegrationBranchName);
                return BuildMutationBlockedResult(goal, goalPrefix, checkoutInspection.Reason!);
            }

            var anchor = CreateLandingAnchor(executionDirectory, goal, candidateRevision!);
            if (anchor.ExitCode != 0)
            {
                var anchorReason = $"landing candidate anchor update failed: {FormatGitFailure(anchor)}";
                OperatorInbox.RecordLandingEscalation(workspace, goal, anchorReason, IntegrationBranchName);
                eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, anchorReason, IntegrationBranchName);
                return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Escalate(anchorReason), IntegrationBranchName,
                    false, $"Parked on {IntegrationBranchName}: {anchorReason}");
            }
        }
        finally
        {
            if (IsRegisteredWorktree(executionDirectory, tempPath))
            {
                RunGit(executionDirectory, "worktree", "remove", "--force", tempPath);
            }
        }

        try
        {
            GoalOperationJournal.RecordLandingIntent(
                executionDirectory,
                goal,
                goalBranch,
                IntegrationBranchName,
                candidateRevision!,
                "LandingExecutor",
                boundMainRevision: boundMainRevision,
                previousIntegrationRevision: previousIntegrationRevision);
        }
        catch
        {
            DeleteLandingAnchor(executionDirectory, goal, candidateRevision!);
            throw;
        }

        var publicationBlockReason = mutationBlocker?.Invoke();
        if (string.IsNullOrWhiteSpace(publicationBlockReason))
            publicationBlockReason = RepairAdmissionBlocker(staleRepairEvidence);
        if (string.IsNullOrWhiteSpace(publicationBlockReason))
            publicationBlockReason = EvaluatePendingHumanInput(
                kernel, goal, workspace, evidenceCandidateSha).HoldDescription;
        if (!string.IsNullOrWhiteSpace(publicationBlockReason))
        {
            GoalOperationJournal.TombstoneLandingIntent(
                executionDirectory,
                goal,
                $"landing publication blocked after intent write: {publicationBlockReason}");
            DeleteLandingAnchor(executionDirectory, goal, candidateRevision!);
            return BuildMutationBlockedResult(goal, goalPrefix, publicationBlockReason);
        }

        var integrationWrite = UpdateRef(executionDirectory, IntegrationBranchName, candidateRevision!, previousIntegrationRevision);
        if (integrationWrite.ExitCode != 0)
        {
            GoalOperationJournal.TombstoneLandingIntent(
                executionDirectory,
                goal,
                $"integration ref update failed after landing intent write: {FormatGitFailure(integrationWrite)}");
            DeleteLandingAnchor(executionDirectory, goal, candidateRevision!);
            var reason = $"integration ref update failed: {FormatGitFailure(integrationWrite)}";
            OperatorInbox.RecordLandingEscalation(workspace, goal, reason, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, reason, IntegrationBranchName);
            return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Escalate(reason), IntegrationBranchName,
                false, $"Parked on {IntegrationBranchName}: {reason}");
        }

        var publishRefs = $"verify refs/heads/{goalBranch} {evidenceCandidateSha}\n" +
            $"update refs/heads/{workspace.IntegrationBranch} {candidateRevision} {boundMainRevision}\n";
        var mainWrite = RunGitWithStandardInput(executionDirectory, publishRefs, "update-ref", "--stdin");
        if (mainWrite.ExitCode != 0)
        {
            var rollback = UpdateRef(executionDirectory, IntegrationBranchName, previousIntegrationRevision, candidateRevision!);
            var rollbackDetail = rollback.ExitCode == 0
                ? "integration ref restored"
                : $"integration ref rollback failed: {FormatGitFailure(rollback)}";
            GoalOperationJournal.TombstoneLandingIntent(
                executionDirectory,
                goal,
                $"main ref update failed after landing intent write: {FormatGitFailure(mainWrite)}; {rollbackDetail}");
            if (rollback.ExitCode == 0)
            {
                DeleteLandingAnchor(executionDirectory, goal, candidateRevision!);
                if (ResolveRef(executionDirectory, goalBranch) != evidenceCandidateSha ||
                    ResolveRef(executionDirectory, workspace.IntegrationBranch) != boundMainRevision)
                    return BuildMutationBlockedResult(goal, goalPrefix,
                        "the revision pair changed after baseline repair validation or normal acceptance");
            }
            var reason = $"main ref update failed: {FormatGitFailure(mainWrite)}; {rollbackDetail}";
            OperatorInbox.RecordLandingEscalation(workspace, goal, reason, IntegrationBranchName);
            eventWriter?.AppendGoalEscalated(goal.Id, GoalLifecycleState.Verified, goal.Status, reason, IntegrationBranchName);
            return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Escalate(reason), IntegrationBranchName,
                false, $"Parked on {IntegrationBranchName}: {reason}");
        }

        string? checkoutFailure = null;
        if (checkoutInspection.Outcome == RootCheckoutLandingGuard.Outcome.FastForward &&
            RootCheckoutLandingGuard.IsOnBranch(GitRunner, executionDirectory, workspace.IntegrationBranch))
        {
            var synchronizeWorktree = RunGit(
                executionDirectory,
                "read-tree",
                "-m",
                "-u",
                boundMainRevision,
                candidateRevision!);
            if (synchronizeWorktree.ExitCode != 0)
            {
                checkoutFailure = $"main advanced to {candidateRevision}, but the execution worktree could not synchronize: {FormatGitFailure(synchronizeWorktree)}";
            }
        }

        RecordSuccessfulPromotion(workspace, kernel, [(goal.Id, evidenceCandidateSha!)], boundMainRevision!,
            candidateRevision!, GoalPromotionFact.SoloProvenance, promotionClock);
        DeleteLandingAnchor(executionDirectory, goal, candidateRevision!);
        // Preserve promotion evidence even when the synchronization attempt itself failed.
        if (checkoutFailure is not null) throw new InvalidOperationException(checkoutFailure);

        eventWriter?.AppendGoalLanded(goal.Id, IntegrationBranchName, goalBranch,
            BuildLandingAdmission(landingDenylist, candidateRevision!, denylistApproval));
        OperatorInbox.ClearOwnershipHoldsAfterLanding(workspace, goal, $"land {goalPrefix}");
        StateEffectProposalApplier.ApplyLandedProposals(kernel, goal, workspace, changedFiles, Console.WriteLine);
        var openChecks = PostLandingOperatorCheck.DescribeOpen(
            kernel.GetPendingHumanInput(goal.Id), kernel.GetGoal(goal.Id).UnpublishedPostLandingDuties);
        var postLandingMessage = openChecks is null ? string.Empty : "Landed with " + openChecks;
        if (openChecks is not null)
            kernel.RecordGoalPolicyDecision(goal.Id, postLandingMessage);
        return new LandingResult(goal.Id.Value, goalPrefix, new LandingDecision.Promote { Decision = proceedDecision.ToRecord() }, IntegrationBranchName,
            true, $"Promoted: {goalBranch} prepared from bound main via {IntegrationBranchName} into main." +
                (openChecks is null ? string.Empty : " " + postLandingMessage),
            candidateRevision,
            changedFiles);
    }

    private static LandingResult? TryResolveCompletedLanding(
        Goal goal,
        OrchestratorWorkspace workspace,
        string goalPrefix,
        string goalBranch,
        IGoalLifecycleEventWriter? eventWriter)
    {
        var journal = GoalOperationJournal.Read(workspace.ExecutionDirectory, goal.Id);
        if (!GoalOperationJournal.HasCompletedLandingEvidence(journal))
        {
            return null;
        }

        var landingIntent = GoalOperationJournal.TryGetLatestLandingIntent(journal);
        var landingRevision = landingIntent?.MergeCommitSha ?? goalBranch;
        GitCli.GitResult reachability;
        try
        {
            reachability = RunGit(
                workspace.ExecutionDirectory,
                "merge-base",
                "--is-ancestor",
                landingRevision,
                workspace.IntegrationBranch);
        }
        catch (Exception exception)
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                $"could not check whether revision {landingRevision} is reachable from main: {exception.Message}");
        }

        if (!reachability.Succeeded)
        {
            var detail = reachability.DrainTimedOut
                ? $"reachability check for revision {landingRevision} against main timed out while draining git output"
                : reachability.ExitCode == 1
                    ? $"revision {landingRevision} is not reachable from main"
                    : $"git merge-base --is-ancestor {landingRevision} main failed: {FormatGitFailure(reachability)}";
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                detail);
        }

        GoalOperationJournal.Completed(
            workspace.ExecutionDirectory,
            goal,
            "conductor:post-landing-skip",
            $"Completed landing evidence for {landingRevision} was confirmed reachable from main; " +
            "skipped redundant acceptance evaluation and merge.");
        return new LandingResult(
            goal.Id.Value,
            goalPrefix,
            new LandingDecision.Promote(),
            landingIntent?.IntegrationBranch ?? IntegrationBranchName,
            MainAdvanced: false,
            Message: $"Goal {goalPrefix} already landed; skipped redundant acceptance evaluation and merge.",
            MergeCommitSha: landingIntent?.MergeCommitSha,
            ChangedFiles: []);
    }

    private static LandingResult BuildPostLandingConfirmationFailure(
        Goal goal,
        OrchestratorWorkspace workspace,
        string goalPrefix,
        IGoalLifecycleEventWriter? eventWriter,
        string detail)
    {
        var reason = $"{PostLandingConfirmationReasonPrefix} {detail}";
        OperatorInbox.RecordLandingEscalation(
            workspace,
            goal,
            reason,
            IntegrationBranchName);
        eventWriter?.AppendGoalEscalated(
            goal.Id,
            GoalLifecycleState.Merged,
            goal.Status,
            reason,
            IntegrationBranchName);
        return new LandingResult(
            goal.Id.Value,
            goalPrefix,
            new LandingDecision.Escalate(reason),
            IntegrationBranchName,
            MainAdvanced: false,
            Message: reason);
    }

    internal static bool HasAdmittedGoalLandedEvent(OrchestratorWorkspace workspace, GoalId goalId, string candidateSha)
    {
        var path = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goalId.Value}.jsonl");
        if (!File.Exists(path)) return false;

        foreach (var line in File.ReadLines(path))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("goalId", out var recordedGoal) && recordedGoal.ValueKind == JsonValueKind.String &&
                    recordedGoal.GetString() == goalId.Value &&
                    root.TryGetProperty("eventType", out var eventType) &&
                    eventType.ValueKind == JsonValueKind.String &&
                    string.Equals(eventType.GetString(), "GoalLanded", StringComparison.OrdinalIgnoreCase) &&
                    root.TryGetProperty("admissionCandidateSha", out var recordedSha) &&
                    recordedSha.ValueKind == JsonValueKind.String &&
                    string.Equals(recordedSha.GetString(), candidateSha, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (JsonException)
            {
                // A malformed historical event cannot prove that these effects already ran.
            }
        }

        return false;
    }

    private static LandingResult? TryRecoverInterruptedLanding(
        AgentOrchestratorKernel kernel,
        Goal goal,
        OrchestratorWorkspace workspace,
        string goalPrefix,
        IGoalLifecycleEventWriter? eventWriter)
    {
        var intent = GoalOperationJournal.TryGetLatestLandingIntent(
            GoalOperationJournal.Read(workspace.ExecutionDirectory, goal.Id));
        if (intent is null)
        {
            return null;
        }

        var currentMain = ResolveRef(workspace.ExecutionDirectory, workspace.IntegrationBranch);
        var reachability = RunGit(
            workspace.ExecutionDirectory,
            "merge-base",
            "--is-ancestor",
            intent.MergeCommitSha,
            currentMain);
        if (reachability.DrainTimedOut)
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                $"reachability check for recovered publication {intent.MergeCommitSha} timed out while draining git output");
        }

        if (reachability.Succeeded)
        {
            if (currentMain.Equals(intent.MergeCommitSha, StringComparison.OrdinalIgnoreCase) &&
                RootCheckoutLandingGuard.IsOnBranch(GitRunner, workspace.ExecutionDirectory, workspace.IntegrationBranch))
            {
                var recoveryBaseline = string.IsNullOrWhiteSpace(intent.BoundMainRevision)
                    ? $"{intent.MergeCommitSha}^1"
                    : intent.BoundMainRevision;
                var synchronizeWorktree = RunGit(
                    workspace.ExecutionDirectory,
                    "read-tree",
                    "-m",
                    "-u",
                    recoveryBaseline,
                    intent.MergeCommitSha);
                if (synchronizeWorktree.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"main already contains recovered publication {intent.MergeCommitSha}, but the execution worktree could not synchronize: {FormatGitFailure(synchronizeWorktree)}");
                }
            }
            var changedFiles = ResolveRecoveredChangedFiles(
                workspace.ExecutionDirectory,
                intent.BoundMainRevision,
                intent.MergeCommitSha);
            // A landing is this goal plus the intent's candidate commit, recorded by the first
            // attempt as admissionCandidateSha. Only a GoalLanded matching that commit proves
            // these effects already ran; another landing of the same goal must not suppress them.
            if (!HasAdmittedGoalLandedEvent(workspace, goal.Id, intent.MergeCommitSha))
            {
                eventWriter?.AppendGoalLanded(goal.Id, intent.IntegrationBranch, intent.GoalBranch,
                    LandingAdmissionReceipt.Recovered(intent.MergeCommitSha));
                OperatorInbox.ClearOwnershipHoldsAfterLanding(workspace, goal, $"land {goalPrefix}");
            }
            GoalOperationJournal.Completed(
                workspace.ExecutionDirectory,
                goal,
                "conductor:landing-recovery",
                $"Recovered completed publication of {intent.MergeCommitSha} from durable landing intent.");
            StateEffectProposalApplier.ApplyLandedProposals(kernel, goal, workspace, changedFiles, Console.WriteLine);
            GoalOperationJournal.Completed(
                workspace.ExecutionDirectory,
                goal,
                "conductor:land",
                $"Recovered completed publication of {intent.MergeCommitSha} and reconciled its post-landing effects.");
            GoalOperationJournal.TombstoneLandingIntent(
                workspace.ExecutionDirectory,
                goal,
                "recovered completed publication was reconciled and its post-landing effects were applied");
            DeleteLandingAnchor(workspace.ExecutionDirectory, goal, intent.MergeCommitSha);
            return new LandingResult(
                goal.Id.Value,
                goalPrefix,
                new LandingDecision.Promote(),
                intent.IntegrationBranch,
                MainAdvanced: true,
                Message: $"Goal {goalPrefix} publication was recovered as already landed.",
                MergeCommitSha: intent.MergeCommitSha,
                ChangedFiles: changedFiles);
        }

        if (string.IsNullOrWhiteSpace(intent.BoundMainRevision))
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                "incomplete landing intent lacks a bound main predecessor and was left unchanged for operator recovery");
        }

        if (!currentMain.Equals(intent.BoundMainRevision, StringComparison.OrdinalIgnoreCase))
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                $"incomplete landing intent bound main {intent.BoundMainRevision}, but main is now {currentMain}; refs were left unchanged");
        }

        var currentIntegration = TryResolveBranch(workspace.ExecutionDirectory, intent.IntegrationBranch);
        var predecessorRestored = string.Equals(
            currentIntegration,
            intent.PreviousIntegrationRevision,
            StringComparison.OrdinalIgnoreCase);
        if (predecessorRestored)
        {
            GoalOperationJournal.TombstoneLandingIntent(
                workspace.ExecutionDirectory,
                goal,
                "interrupted landing intent found before integration publication; no ref recovery was required");
            DeleteLandingAnchor(workspace.ExecutionDirectory, goal, intent.MergeCommitSha);
            return null;
        }

        if (!string.Equals(currentIntegration, intent.MergeCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                $"incomplete landing intent expected integration {intent.MergeCommitSha}, but found {currentIntegration ?? "<absent>"}; refs were left unchanged");
        }

        var rollback = UpdateRef(
            workspace.ExecutionDirectory,
            intent.IntegrationBranch,
            intent.PreviousIntegrationRevision,
            intent.MergeCommitSha);
        if (rollback.ExitCode != 0)
        {
            return BuildPostLandingConfirmationFailure(
                goal,
                workspace,
                goalPrefix,
                eventWriter,
                $"incomplete landing integration rollback failed: {FormatGitFailure(rollback)}");
        }

        GoalOperationJournal.TombstoneLandingIntent(
            workspace.ExecutionDirectory,
            goal,
            "interrupted landing recovery restored the recorded integration predecessor");
        DeleteLandingAnchor(workspace.ExecutionDirectory, goal, intent.MergeCommitSha);
        return null;
    }

    private static string FormatGitFailure(GitCli.GitResult result) =>
        string.IsNullOrWhiteSpace(result.Error)
            ? $"git exited {result.ExitCode}"
            : result.Error.Trim();

    internal static AcceptanceCohortLandingResult ExecuteCohort(
        AgentOrchestratorKernel kernel,
        IReadOnlyList<Goal> goals,
        OrchestratorWorkspace workspace,
        AcceptanceCohortReceipt receipt,
        string combinedCommitRevision,
        CohortAcceptanceStore store,
        ConductorAutonomyPolicy policy,
        IGoalLifecycleEventWriter? eventWriter = null,
        Func<string?>? mutationBlocker = null,
        IClock? promotionClock = null)
    {
        ArgumentNullException.ThrowIfNull(goals);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(store);
        if (goals.Count != 2 || goals[0].Id == goals[1].Id || receipt.Identity.Members.Count != 2)
        {
            throw new ArgumentException("Cohort landing requires exactly two distinct bound goals.", nameof(goals));
        }
        if (!receipt.HasAuthoritativeLandingEvidence)
        {
            throw new InvalidOperationException(
                "Only an exact passing cohort receipt with successful exit and extant coherent TRX evidence can authorize landing.");
        }

        var executionDirectory = workspace.ExecutionDirectory;
        var deadline = store.CheckLandingDeadline(receipt, executionDirectory, workspace.IntegrationBranch,
            out var preparedBinding);
        if (CohortLandingDisposition(deadline) is { } disposition)
            return disposition;

        var blockReason = mutationBlocker?.Invoke();
        if (!string.IsNullOrWhiteSpace(blockReason))
        {
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.RetryableHold,
                $"Landing held at mutation boundary: {blockReason}");
        }

        var liveMain = GoalWorktrees.ResolveRequiredRef(executionDirectory, $"refs/heads/{workspace.IntegrationBranch}");
        if (!liveMain.Equals(receipt.Identity.ObservedMainRevision, StringComparison.Ordinal))
        {
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.StateInvalidated,
                "Cohort receipt invalidated because main changed after the gate.");
        }
        var commit = AcceptanceCohortMemberBinding.NormalizeRevision(
            preparedBinding?.Commit ?? combinedCommitRevision,
            nameof(combinedCommitRevision));
        var tree = GoalWorktrees.ResolveRequiredRef(executionDirectory, $"{commit}^{{tree}}");
        if (!tree.Equals(receipt.Identity.CombinedTreeRevision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Cohort landing commit does not contain the exact tested tree.");
        }
        for (var index = 0; index < goals.Count; index++)
        {
            var member = receipt.Identity.Members[index];
            if (goals[index].Id != member.GoalId)
            {
                throw new InvalidOperationException("Cohort goal order differs from the tested receipt.");
            }
            var liveBranch = GoalWorktrees.ResolveRequiredRef(
                executionDirectory,
                $"refs/heads/{GoalWorktrees.BranchName(member.GoalId)}");
            if (!liveBranch.Equals(member.BranchRevision, StringComparison.Ordinal) ||
                !liveBranch.Equals(member.CandidateRevision, StringComparison.Ordinal))
            {
                return new AcceptanceCohortLandingResult(
                    AcceptanceCohortLandingOutcome.StateInvalidated,
                    $"Cohort receipt invalidated because goal {member.GoalId.Value[..8]} changed after the gate.");
            }
        }

        var pendingInput = DescribeGroupedPendingHumanInput(kernel, goals, workspace,
            goalId => receipt.Identity.Members.Single(member => member.GoalId == goalId).CandidateRevision);
        if (pendingInput is not null)
        {
            return new AcceptanceCohortLandingResult(AcceptanceCohortLandingOutcome.RetryableHold,
                $"Cohort landing held before mutation because {pendingInput}");
        }

        var evidenceBlockedGoalIds = new HashSet<GoalId>();
        foreach (var goal in goals)
        {
            AcceptanceCriterionEvidence.BindPassedCohortFullGateObligations(goal, receipt, kernel);
        }
        var evidenceDiagnostic = AcceptanceCriterionEvidence.RebindRecordAndDescribeOutstanding(
            goals,
            goalId => receipt.Identity.Members.Single(member => member.GoalId == goalId).CandidateRevision,
            kernel,
            $"cohort-receipt:{receipt.ReceiptId}", workspace.IntegrationBranch,
            executionDirectory, goalId => evidenceBlockedGoalIds.Add(goalId));
        if (evidenceDiagnostic is not null)
        {
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.RetryableHold,
                $"Cohort landing held before mutation because {evidenceDiagnostic}")
            { CriterionEvidenceBlockedGoalIds = evidenceBlockedGoalIds };
        }

        var changedFiles = receipt.Identity.Members
            .SelectMany(member => member.LandingPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var ownership = RepositoryOwnershipMap.GuardWriteSet(changedFiles);
        if (ownership.RequiresOperatorApproval && !policy.AllowsAutonomousHighRiskOwnership)
        {
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.RetryableHold,
                "Cohort landing requires operator approval for ownership-protected paths.");
        }

        var landingDenylist = LoadLandingDenylist(executionDirectory, liveMain);
        var decisions = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var denylistApprovals = receipt.Identity.Members.ToDictionary(member => member.GoalId,
            member => LandingDenylistOwnerGate.Evaluate(executionDirectory, landingDenylist.Denylist,
                decisions, member.GoalId.Value, liveMain, member.CandidateRevision, member.LandingPaths));
        var denylistHolds = goals.Where(goal => !denylistApprovals[goal.Id].Approved).ToArray();
        foreach (var goal in denylistHolds)
            OperatorInbox.RecordLandingEscalation(workspace, goal, denylistApprovals[goal.Id].HoldReason, IntegrationBranchName);
        if (denylistHolds.Length > 0)
            return new AcceptanceCohortLandingResult(AcceptanceCohortLandingOutcome.RetryableHold,
                string.Join("; ", denylistHolds.Select(goal => denylistApprovals[goal.Id].HoldReason)));

        var currentIntegration = RunGit(
            executionDirectory,
            "rev-parse", "--verify", "--quiet", $"refs/heads/{IntegrationBranchName}");
        string? priorIntegrationRevision = null;
        if (currentIntegration.ExitCode == 0 && !string.IsNullOrWhiteSpace(currentIntegration.Output))
        {
            priorIntegrationRevision = currentIntegration.Output.Trim();
            if (RunGit(executionDirectory, "merge-base", "--is-ancestor", priorIntegrationRevision, liveMain).ExitCode != 0)
            {
                return new AcceptanceCohortLandingResult(
                    AcceptanceCohortLandingOutcome.RetryableHold,
                    "Cohort landing held because the integration branch contains state not present on bound main.");
            }
        }

        var checkoutInspection = RootCheckoutLandingGuard.Inspect(
            GitRunner, executionDirectory, workspace.IntegrationBranch, liveMain, commit);
        if (checkoutInspection.Outcome == RootCheckoutLandingGuard.Outcome.Hold)
        {
            foreach (var goal in goals)
                OperatorInbox.RecordLandingEscalation(workspace, goal, checkoutInspection.Reason!, IntegrationBranchName);
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.RetryableHold, $"Cohort landing held: {checkoutInspection.Reason}");
        }

        // The prepared intent captures the exact integration ref predecessor before either ref moves.
        // Recovery can therefore restore integration when the process exits before the main CAS, or
        // replay post-main lifecycle effects when the tested commit is already reachable from main.
        var preparation = store.TryPrepareLanding(receipt, commit, priorIntegrationRevision);
        if (preparation is { State: CohortReceiptState.Prepared, Rejection: CohortReceiptRejection.Expired })
        {
            // The deadline can become due between the initial check and the preparation transaction.
            deadline = store.CheckLandingDeadline(receipt, executionDirectory, workspace.IntegrationBranch, out _);
            if (CohortLandingDisposition(deadline) is { } expired)
                return expired;
        }
        if (CohortLandingDisposition(preparation) is { } disposed)
            return disposed;
        CohortAcceptanceStore.RequireLandingPreparation(preparation);
        foreach (var goal in goals)
        {
            GoalOperationJournal.RecordLandingIntent(
                executionDirectory,
                goal,
                GoalWorktrees.BranchName(goal.Id),
                $"cohort/{receipt.Identity.Value}",
                commit,
                "LandingExecutor.ExecuteCohort",
                boundMainRevision: liveMain,
                previousIntegrationRevision: priorIntegrationRevision);
        }

        blockReason = mutationBlocker?.Invoke();
        if (string.IsNullOrWhiteSpace(blockReason))
            blockReason = DescribeGroupedPendingHumanInput(kernel, goals, workspace,
                goalId => receipt.Identity.Members.Single(member => member.GoalId == goalId).CandidateRevision);
        if (!string.IsNullOrWhiteSpace(blockReason))
        {
            foreach (var goal in goals)
            {
                GoalOperationJournal.TombstoneLandingIntent(
                    executionDirectory,
                    goal,
                    $"cohort landing mutation blocked after intent write: {blockReason}");
            }
            return new AcceptanceCohortLandingResult(
                AcceptanceCohortLandingOutcome.RetryableHold,
                $"Landing held at mutation boundary: {blockReason}");
        }

        if (priorIntegrationRevision is not null)
        {
            var advanceIntegration = RunGit(
                executionDirectory,
                "update-ref",
                $"refs/heads/{IntegrationBranchName}",
                commit,
                priorIntegrationRevision);
            if (advanceIntegration.ExitCode != 0)
            {
                foreach (var goal in goals)
                {
                    GoalOperationJournal.TombstoneLandingIntent(
                        executionDirectory,
                        goal,
                        $"cohort integration ref update failed: {advanceIntegration.Error}");
                }
                return new AcceptanceCohortLandingResult(
                    AcceptanceCohortLandingOutcome.RetryableHold,
                    $"Cohort integration ref update failed: {advanceIntegration.Error}");
            }
        }
        else
        {
            var createIntegration = RunGit(
                executionDirectory,
                "update-ref",
                $"refs/heads/{IntegrationBranchName}",
                commit);
            if (createIntegration.ExitCode != 0)
            {
                foreach (var goal in goals)
                {
                    GoalOperationJournal.TombstoneLandingIntent(
                        executionDirectory,
                        goal,
                        $"cohort integration ref creation failed: {createIntegration.Error}");
                }
                return new AcceptanceCohortLandingResult(
                    AcceptanceCohortLandingOutcome.RetryableHold,
                    $"Cohort integration ref creation failed: {createIntegration.Error}");
            }
        }

        var advanceMain = RunGit(
            executionDirectory,
            "update-ref",
            $"refs/heads/{workspace.IntegrationBranch}",
            commit,
            receipt.Identity.ObservedMainRevision);
        if (advanceMain.ExitCode != 0)
        {
            var rollbackIntegration = priorIntegrationRevision is null
                ? RunGit(
                    executionDirectory,
                    "update-ref", "-d", $"refs/heads/{IntegrationBranchName}", commit)
                : RunGit(
                    executionDirectory,
                    "update-ref",
                    $"refs/heads/{IntegrationBranchName}",
                    priorIntegrationRevision,
                    commit);
            var rollbackDetail = rollbackIntegration.ExitCode == 0
                ? "integration ref restored"
                : $"integration ref rollback failed: {rollbackIntegration.Error}";
            foreach (var goal in goals)
            {
                GoalOperationJournal.TombstoneLandingIntent(
                    executionDirectory,
                    goal,
                    $"cohort main compare-and-swap failed: {advanceMain.Error}; {rollbackDetail}");
            }
            return new AcceptanceCohortLandingResult(
                rollbackIntegration.ExitCode == 0
                    ? AcceptanceCohortLandingOutcome.StateInvalidated
                    : AcceptanceCohortLandingOutcome.RetryableHold,
                $"Cohort receipt invalidated because main changed at the compare-and-swap boundary: {advanceMain.Error}; {rollbackDetail}.");
        }
        string? checkoutFailure = null;
        if (checkoutInspection.Outcome == RootCheckoutLandingGuard.Outcome.FastForward &&
            RootCheckoutLandingGuard.IsOnBranch(GitRunner, executionDirectory, workspace.IntegrationBranch))
        {
            var refreshCheckout = RunGit(
                executionDirectory,
                "read-tree", "-m", "-u", receipt.Identity.ObservedMainRevision, commit);
            if (refreshCheckout.ExitCode != 0)
            {
                checkoutFailure = $"Main advanced to the exact cohort commit, but its checked-out files could not be refreshed: {refreshCheckout.Error}";
            }
        }

        RecordSuccessfulPromotion(workspace, kernel,
            receipt.Identity.Members.Select(member => (member.GoalId, member.CandidateRevision)).ToArray(),
            receipt.Identity.ObservedMainRevision, commit, GoalPromotionFact.CohortProvenance, promotionClock);
        if (checkoutFailure is not null) throw new InvalidOperationException(checkoutFailure);

        var coverage = store.FinalizeLanding(receipt.Identity.Value, receipt.ReceiptId);
        foreach (var goal in goals)
        {
            GoalOperationJournal.Completed(
                executionDirectory,
                goal,
                "conductor:land",
                $"Shared cohort receipt {receipt.ReceiptId} landed exact tree {receipt.Identity.CombinedTreeRevision}.");
            eventWriter?.AppendGoalLanded(
                goal.Id,
                $"cohort/{receipt.Identity.Value}",
                GoalWorktrees.BranchName(goal.Id), BuildLandingAdmission(landingDenylist,
                    receipt.Identity.Members.Single(member => member.GoalId == goal.Id).CandidateRevision,
                    denylistApprovals[goal.Id]));
            StateEffectProposalApplier.ApplyLandedProposals(kernel, goal, workspace, changedFiles, Console.WriteLine);
        }
        return new AcceptanceCohortLandingResult(
            AcceptanceCohortLandingOutcome.Advanced,
            $"Landed exact tested cohort tree for {goals[0].Id.Value[..8]},{goals[1].Id.Value[..8]}.",
            commit,
            coverage);
    }

    private static AcceptanceCohortLandingResult? CohortLandingDisposition(CohortReceiptTransition? transition)
    {
        if (transition is { State: CohortReceiptState.Invalidated or CohortReceiptState.RecoveryEscalated,
                Receipt: { Invalidation: { } invalidation } disposedReceipt })
        {
            var outcome = transition.Value.State == CohortReceiptState.Invalidated
                ? AcceptanceCohortLandingOutcome.StateInvalidated
                : AcceptanceCohortLandingOutcome.RetryableHold;
            return new(outcome, invalidation.Detail) { DisposedReceipt = disposedReceipt };
        }
        return transition is { Rejection: CohortReceiptRejection.EffectsLanded }
            ? new(AcceptanceCohortLandingOutcome.RetryableHold,
                "Cohort commit is already reachable. Landing effects are pending recovery.")
            : null;
    }

    internal static bool TryPrepareCandidateFromBoundMain(
        Goal goal,
        string executionDirectory,
        string tempPath,
        string boundMainRevision,
        string acceptedCandidateRevision,
        string integrationSubject,
        out string? candidateRevision,
        out string? failure)
    {
        candidateRevision = null;
        failure = null;
        var add = RunGit(executionDirectory, "worktree", "add", "--detach", tempPath, boundMainRevision);
        if (add.ExitCode != 0)
        {
            failure = $"could not create landing preparation worktree at '{tempPath}': {FormatGitFailure(add)}";
            return false;
        }

        var mergeArgs = new List<string> { "merge", "--no-ff", acceptedCandidateRevision, "-m", $"Integrate {integrationSubject}" };
        var goalTitleBody = OrchestratorCommitMessage.GoalTitleBody(goal);
        if (goalTitleBody is not null)
        {
            mergeArgs.AddRange(["-m", goalTitleBody]);
        }

        var merge = RunGit(tempPath, mergeArgs.ToArray());
        if (merge.ExitCode != 0)
        {
            failure = FormatGitFailure(merge);
            return false;
        }

        candidateRevision = ResolveRef(tempPath, "HEAD");
        return true;
    }

    private static LandingResult BuildMutationBlockedResult(
        Goal goal,
        string goalPrefix,
        string blockReason)
    {
        var reason = $"{MutationHoldReasonPrefix} {blockReason}";
        return new LandingResult(
            goal.Id.Value,
            goalPrefix,
            new LandingDecision.Escalate(reason),
            IntegrationBranchName,
            MainAdvanced: false,
            $"Landing held before merge: {blockReason}");
    }

    internal static string? TryResolveBranch(string executionDirectory, string branch)
    {
        if (GitRefFileResolver.TryResolve(executionDirectory, $"refs/heads/{branch}", out var revision))
        {
            return revision;
        }

        if (GitRevisionReader.TryConfirmBranchAbsent(executionDirectory, branch))
        {
            return null;
        }

        var result = RunGit(executionDirectory, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}");
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output)
            ? result.Output.Trim()
            : null;
    }

    internal static GitCli.GitResult UpdateRef(
        string executionDirectory,
        string branch,
        string? newRevision,
        string? expectedRevision)
    {
        var reference = $"refs/heads/{branch}";
        if (newRevision is null)
        {
            return RunGit(executionDirectory, "update-ref", "-d", reference, expectedRevision!);
        }

        return RunGit(
            executionDirectory,
            "update-ref",
            reference,
            newRevision,
            expectedRevision ?? string.Empty);
    }

    private static GitCli.GitResult CreateLandingAnchor(
        string executionDirectory,
        Goal goal,
        string candidateRevision) =>
        RunGit(
            executionDirectory,
            "update-ref",
            LandingAnchorReference(goal),
            candidateRevision,
            string.Empty);

    private static void DeleteLandingAnchor(
        string executionDirectory,
        Goal goal,
        string candidateRevision)
    {
        _ = RunGit(
            executionDirectory,
            "update-ref",
            "-d",
            LandingAnchorReference(goal),
            candidateRevision);
    }

    private static string LandingAnchorReference(Goal goal) =>
        $"{LandingAnchorRefPrefix}{goal.Id.Value}";

    private static IReadOnlyList<string> ResolveRecoveredChangedFiles(
        string executionDirectory,
        string? boundMainRevision,
        string candidateRevision) =>
        TryResolveRecoveredChangedFiles(executionDirectory, boundMainRevision, candidateRevision) ?? [];

    internal static IReadOnlyList<string>? TryResolveRecoveredChangedFiles(
        string executionDirectory,
        string? boundMainRevision,
        string candidateRevision)
    {
        var baseline = string.IsNullOrWhiteSpace(boundMainRevision)
            ? $"{candidateRevision}^1"
            : boundMainRevision;
        var diff = RunGit(executionDirectory, "diff", "--name-only", baseline, candidateRevision);
        if (!diff.Succeeded)
        {
            return null;
        }

        return diff.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static string ResolveRef(string executionDirectory, string reference)
    {
        if (!reference.StartsWith('-') && GitRefFileResolver.TryResolve(executionDirectory, reference, out var revision))
        {
            return revision;
        }

        var result = RunGit(executionDirectory, "rev-parse", reference);
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            throw new InvalidOperationException($"Failed to resolve '{reference}' before landing: {result.Error}");
        }

        return result.Output.Trim();
    }

    internal static bool BranchExists(string executionDirectory, string branch)
    {
        if (GitRefFileResolver.TryResolve(executionDirectory, $"refs/heads/{branch}", out _))
        {
            return true;
        }

        if (GitRevisionReader.TryConfirmBranchAbsent(executionDirectory, branch))
        {
            return false;
        }

        return RunGit(executionDirectory, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ExitCode == 0;
    }

    private static bool IsRegisteredWorktree(string executionDirectory, string path)
    {
        var result = RunGit(executionDirectory, "worktree", "list", "--porcelain");
        if (result.ExitCode != 0)
        {
            return false;
        }

        var normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        return result.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => Path.GetFullPath(line["worktree ".Length..].Trim()).TrimEnd(Path.DirectorySeparatorChar))
            .Any(wt => string.Equals(wt, normalized, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsOwnershipHoldEscalation(string reason) =>
        reason.StartsWith(OwnershipHoldReasonPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsMutationHoldEscalation(string reason) =>
        reason.StartsWith(MutationHoldReasonPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsPostLandingConfirmationEscalation(string reason) =>
        reason.StartsWith(PostLandingConfirmationReasonPrefix, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<OwnershipHoldRequest> BuildOwnershipHoldRequests(
        Goal goal,
        string executionDirectory,
        RepositoryWriteSetGuardReport ownershipGuard)
    {
        var approvalPaths = ownershipGuard.Paths
            .Where(path => path.IsHighRisk || path.IsGeneratedOrNoisy)
            .Select(path => path.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (approvalPaths.Count == 0)
        {
            return [];
        }

        var changes = GoalChangesReader.Build(
            goal,
            executionDirectory,
            showCommitted: true,
            showWorking: false,
            roleFilter: null,
            taskFilter: null);
        var requests = new List<OwnershipHoldRequest>();
        foreach (var entry in changes.Entries.Where(entry => IsWriteRole(entry.Role)))
        {
            var touchedApprovalPaths = entry.Files
                .Select(NormalizePath)
                .Where(path => approvalPaths.Contains(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (touchedApprovalPaths.Length == 0)
            {
                continue;
            }

            requests.Add(new OwnershipHoldRequest(
                new TaskId(entry.TaskId),
                ResolveTaskNumber(goal, entry.TaskId),
                entry.Role,
                touchedApprovalPaths,
                entry.Attribution.ToString()));
        }

        return requests;
    }

    private static bool IsWriteRole(AgentRole role) =>
        role is AgentRole.Developer or AgentRole.Tester;

    private static int ResolveTaskNumber(Goal goal, string taskId)
    {
        for (var index = 0; index < goal.Tasks.Count; index++)
        {
            if (goal.Tasks[index].Id.Value.Equals(taskId, StringComparison.OrdinalIgnoreCase))
            {
                return index + 1;
            }
        }

        return 0;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');

    private static GitCli.GitResult RunGit(string workingDirectory, params string[] args) =>
        GitRunner(workingDirectory, args);

    private static GitCli.GitResult RunGitWithStandardInput(string workingDirectory, string input, params string[] args) =>
        GitRunnerOverride.Value?.RunWithInput is { } runner
            ? runner(workingDirectory, input, args)
            : GitCli.RunWithStandardInput(workingDirectory, GitCli.DefaultTimeoutMilliseconds, input, args);

    // Counts DISTINCT tasks with genuine verification failures. A task whose only failures were
    // transient empty-output dispatch flakes and whose latest verification passed was auto-recovered
    // by the conductor, so it is not evidence that the goal struggled.
    internal static int CountFailedVerifications(Goal goal)
    {
        return goal.Tasks.Count(HasCountableFailedVerification);
    }

    private static bool HasCountableFailedVerification(TaskSpec task)
    {
        var failedVerifications = task.VerificationHistory
            .Where(verification => !verification.Succeeded)
            .ToArray();

        if (failedVerifications.Length == 0)
        {
            return false;
        }

        return task.LastVerification?.Succeeded is not true ||
            failedVerifications.Any(verification => !EmptyOutputDispatchEvidence.IsTransientEmptyOutputDispatchFlake(verification));
    }
}
