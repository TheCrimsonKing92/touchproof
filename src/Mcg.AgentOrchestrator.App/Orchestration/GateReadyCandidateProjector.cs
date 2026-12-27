using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class GateReadyCandidateProjector
{
    private readonly Func<GoalId, GateReadyCandidateRevisionPair> _readRevisions;
    private readonly Func<GoalId, GateReadyLandingScopeObservation> _resolveLandingScope;
    private readonly Func<GoalId, string, string, GateReadyMergeTreeObservation> _readMergeTree;

    // The repository factory binds the single-pair delegate to its repository reader.
    internal GateReadyPartnerMergeBatch? PartnerMergeBatch => _readMergeTree.Target as GateReadyPartnerMergeBatch;

    internal GateReadyCandidateProjector(
        Func<GoalId, GateReadyCandidateRevisionPair> readRevisions,
        Func<GoalId, GateReadyLandingScopeObservation> resolveLandingScope,
        Func<GoalId, string, string, GateReadyMergeTreeObservation> readMergeTree)
    {
        _readRevisions = readRevisions ?? throw new ArgumentNullException(nameof(readRevisions));
        _resolveLandingScope = resolveLandingScope ?? throw new ArgumentNullException(nameof(resolveLandingScope));
        _readMergeTree = readMergeTree ?? throw new ArgumentNullException(nameof(readMergeTree));
    }

    internal static GateReadyCandidateProjector CreateForRepository(string executionDirectory, string integrationBranch,
        Func<string, int, string[], GitCli.GitResult>? reviewerMergeTreeGitRunner = null,
        Func<string, string[], GitCli.GitResult>? changedFilesGitRunner = null,
        Func<string, string, string?>? changedFilesCommitResolver = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionDirectory);
        var gitContext = new WorkerGitContext(reviewerMergeTreeGitRunner,
            (directory, revision) => GitRevisionReader.Shared.TryResolve(directory, revision, out var id) ? id : null);
        var changedFilesMemo = new GateReadyChangedFilesMemo(
            changedFilesCommitResolver ?? ((directory, revision) =>
                GitRevisionReader.Shared.TryResolve(directory, revision, out var id) ? id : null),
            goalId => changedFilesGitRunner is null
                ? GoalWorktrees.ResolveChangedFilesAgainstHead(executionDirectory, goalId)
                : GoalWorktrees.ResolveChangedFilesAgainstHead(executionDirectory, goalId, changedFilesGitRunner));

        string ResolveWorktree(GoalId goalId) =>
            GoalWorktrees.TryResolve(executionDirectory, goalId) ??
            throw new InvalidOperationException(
                $"Goal {goalId.Value[..8]} has no registered worktree.");

        return CreateForRepository(
            executionDirectory,
            ResolveWorktree,
            goalId => ConductorGitRevisionReader.ReadRequiredPair(ResolveWorktree(goalId), integrationBranch),
            goalId =>
            {
                var result = changedFilesMemo.Resolve(executionDirectory, goalId);
                return new GateReadyLandingScopeObservation(
                    result.Succeeded,
                    result.Files,
                    result.FailureReason);
            },
            gitContext);
    }

    internal static GateReadyCandidateProjector CreateForRepository(
        string executionDirectory,
        Func<GoalId, string> resolveWorktree,
        Func<GoalId, GateReadyCandidateRevisionPair> readRevisions,
        Func<GoalId, GateReadyLandingScopeObservation> resolveLandingScope,
        WorkerGitContext gitContext)
    {
        var reader = new GateReadyPartnerMergeBatch(executionDirectory, resolveWorktree, readRevisions, gitContext);
        return new GateReadyCandidateProjector(readRevisions, resolveLandingScope, reader.ReadMergeTree);
    }

    internal GateReadyCandidateProjectionResult Project(
        GateReadyCandidateInput input, GateReadyPartnerMergeRead? precomputed = null)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!TryReadRevisions(_readRevisions, input.GoalId, out var initialRevisions))
        {
            return Excluded(GateReadyCandidateExclusionReason.RevisionUnknown);
        }
        if (input.LifecycleState != GoalLifecycleState.Verified)
        {
            return Excluded(GateReadyCandidateExclusionReason.LifecycleNotReady);
        }
        if (!input.VerificationGateSatisfied)
        {
            return Excluded(GateReadyCandidateExclusionReason.GateNotReady);
        }
        if (!input.ChangeRiskTier.HasValue ||
            !Enum.IsDefined(typeof(ChangeRiskTier), input.ChangeRiskTier.Value) ||
            !input.AutoPromotionDisposition.HasValue ||
            !Enum.IsDefined(typeof(ConductorTransitionDecision), input.AutoPromotionDisposition.Value))
        {
            return Excluded(GateReadyCandidateExclusionReason.RiskUnknown);
        }
        if (input.AutoPromotionDisposition != ConductorTransitionDecision.Auto)
        {
            return Excluded(GateReadyCandidateExclusionReason.RiskNotAutoPromotable);
        }

        GateReadyLandingScopeObservation scopeObservation;
        RepositoryLandingScope normalizedScope;
        try
        {
            scopeObservation = _resolveLandingScope(input.GoalId);
            if (scopeObservation is null || !scopeObservation.Succeeded || scopeObservation.Files is null)
            {
                return Excluded(GateReadyCandidateExclusionReason.ScopeResolutionFailed);
            }

            normalizedScope = RepositoryLandingScopeNormalization.Normalize(scopeObservation.Files);
        }
        catch
        {
            return Excluded(GateReadyCandidateExclusionReason.ScopeResolutionFailed);
        }

        if (normalizedScope.Paths.Count == 0)
        {
            return Excluded(GateReadyCandidateExclusionReason.ScopeEmpty);
        }
        if (normalizedScope.ResourceKeys.Count == 0)
        {
            return Excluded(GateReadyCandidateExclusionReason.ResourcesEmpty);
        }

        GateReadyMergeTreeObservation? mergeTree;
        try
        {
            if (precomputed is not null && precomputed.GoalId == input.GoalId &&
                precomputed.Repository == PartnerMergeBatch?.Repository &&
                precomputed.MainRevision == initialRevisions.MainRevision &&
                precomputed.BranchRevision == initialRevisions.BranchRevision)
            {
                mergeTree = precomputed.Error is null ? precomputed.Observation : null;
            }
            else
            {
                mergeTree = _readMergeTree(
                    input.GoalId,
                    initialRevisions.BranchRevision!,
                    initialRevisions.MainRevision!);
            }
        }
        catch
        {
            return Excluded(GateReadyCandidateExclusionReason.MergeIndeterminate);
        }

        if (mergeTree is null)
        {
            return Excluded(GateReadyCandidateExclusionReason.MergeIndeterminate);
        }
        if (!mergeTree.IsClean)
        {
            return new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.MergeConflict)
            {
                ConflictPaths = Array.AsReadOnly((mergeTree.ConflictPaths ?? []).ToArray())
            };
        }

        if (!TryReadRevisions(_readRevisions, input.GoalId, out var finalRevisions))
        {
            return Excluded(GateReadyCandidateExclusionReason.RevisionUnknown);
        }
        if (!initialRevisions.BranchRevision!.Equals(finalRevisions.BranchRevision, StringComparison.Ordinal) ||
            !initialRevisions.MainRevision!.Equals(finalRevisions.MainRevision, StringComparison.Ordinal))
        {
            return Excluded(GateReadyCandidateExclusionReason.RevisionStale);
        }

        var mergeEvidence = new GateReadyMergeEvidence(
            initialRevisions.BranchRevision,
            initialRevisions.MainRevision,
            GateReadyMergeStatus.Clean,
            GateReadyMergeReason.NoConflictsDetected);
        return new GateReadyCandidateProjectionResult.Ready(
            new GateReadyCandidateProjection(
                input.GoalId,
                input.LifecycleState,
                GateReadyVerificationState.Satisfied,
                input.ChangeRiskTier.Value,
                input.AutoPromotionDisposition.Value,
                normalizedScope.Paths,
                normalizedScope.ResourceKeys,
                mergeEvidence));
    }

    internal static GateReadyCandidateProjectionResult ApplyBaselineRepairHold(
        GateReadyCandidateProjectionResult result, Goal goal, SoloBaselineRepairCoordinator? repair)
    {
        // Repair evidence can change independently of the cached Git and lifecycle facts.
        if (result is GateReadyCandidateProjectionResult.Ready ready &&
            repair?.TryDeclineAdmission(goal, ready.Projection.BranchRevision, ready.Projection.MainRevision, out var reason) == true)
        {
            return new GateReadyCandidateProjectionResult.Excluded(GateReadyCandidateExclusionReason.LandingHeld)
            {
                SoloHoldReason = reason
            };
        }

        return result;
    }

    internal static bool TryReadRevisions(
        Func<GoalId, GateReadyCandidateRevisionPair> readRevisions,
        GoalId goalId,
        out GateReadyCandidateRevisionPair normalizedRevisions)
    {
        normalizedRevisions = new GateReadyCandidateRevisionPair(null, null);
        try
        {
            var observed = readRevisions(goalId);
            if (observed is null ||
                !ConductorGitRevisionReader.TryNormalize(observed.BranchRevision, out var branchRevision) ||
                !ConductorGitRevisionReader.TryNormalize(observed.MainRevision, out var mainRevision))
            {
                return false;
            }

            normalizedRevisions = new GateReadyCandidateRevisionPair(branchRevision, mainRevision);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static GateReadyCandidateProjectionResult.Excluded Excluded(
        GateReadyCandidateExclusionReason reason) => new(reason);
}

internal sealed class ProjectedSoloAcceptanceHolds
{
    private readonly Dictionary<GoalId, string> _reasons = new();

    internal ProjectedSoloAcceptanceHolds(IEnumerable<ConductorSpeculativeAcceptanceCandidate> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.ProjectionResult is GateReadyCandidateProjectionResult.Excluded
                { Reason: GateReadyCandidateExclusionReason.LandingHeld, SoloHoldReason: { } reason })
                _reasons[candidate.GoalId] = reason;
        }
    }

    internal ConductorBatchLoop.SoloAcceptanceAdmission PreferSoloHold(
        GoalId goal, ConductorBatchLoop.SoloAcceptanceAdmission admission)
    {
        if (admission is { Kind: ConductorBatchLoop.SoloAcceptanceAdmissionKind.Capacity,
                CapacityDecision: { Owner: ConductorHoldOwner.AcceptanceQueue } capacity } &&
            _reasons.TryGetValue(goal, out var reason))
        {
            var owner = reason == SoloHoldReasons.RepairPending ? capacity.Owner : ConductorHoldOwner.None;
            return admission with { CapacityDecision = capacity with { Reason = reason, Owner = owner } };
        }

        return admission;
    }

    internal ParallelLandingOutcome? HoldOrReconcile(
        Goal goal, ConductorBatchLoop.SoloAcceptanceAdmission admission, ConductorDriver driver,
        ConductorAutonomyPolicy policy, List<string> changedGoalLines)
    {
        var preferred = PreferSoloHold(goal.Id, admission);
        if (!ReferenceEquals(preferred, admission) &&
            preferred.CapacityDecision?.Reason is SoloHoldReasons.RepairPending or SoloHoldReasons.RepairEvidenceRequired &&
            driver.ReconcileSoloRepairOnPass(goal, goal.Id.Value[..8], policy) is
                { Outcome: ConductorAdvanceOutcome.Held or ConductorAdvanceOutcome.Escalated } repair)
        {
            if (repair.Outcome is ConductorAdvanceOutcome.Held
                { Owner: ConductorHoldOwner.None or ConductorHoldOwner.BackgroundAttempt,
                  Decision.DiscriminatingEvidence: SoloHoldReasons.RepairPending } pending &&
                !SoloBaselineRepairCoordinator.IsFocusedAttributionWait(pending))
                repair = repair with { Outcome = pending with { Owner = ConductorHoldOwner.AcceptanceQueue } };

            return new(repair, null);
        }

        return ConductorBatchLoop.ApplySoloAcceptanceHold(preferred, driver, goal, policy, changedGoalLines);
    }
}
