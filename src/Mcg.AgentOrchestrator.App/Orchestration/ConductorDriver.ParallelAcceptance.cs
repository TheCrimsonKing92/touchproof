using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.SubscriptionPlanning;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal Func<Goal, AdditiveConflictProbeResult> PreLandingMergeConflictProbe { get; set; } =
        _ => new(null, null, AdditiveConflictProbeOutcome.Indeterminate, "not-configured");

    internal ConductorAdvanceResult? TryEscalatePreLandingMergeConflict(
        Goal goal, ConductorAutonomyPolicy policy, GateReadyCandidateProjectionResult.Excluded exclusion,
        Func<string, bool> alreadyEscalatedAt, out string? revisionFingerprint)
    {
        revisionFingerprint = null;
        if (exclusion.Reason != GateReadyCandidateExclusionReason.MergeConflict || exclusion.ConflictPaths.Count == 0)
            return null;
        try
        {
            if (GoalLifecycle.ResolveState(goal, GetFacts(goal)) != GoalLifecycleState.Verified) return null;
            var probe = AdmissionFacts.Probe(goal.Id, () => MergeConflictCache.GetOrProbe(() => PreLandingMergeConflictKeyReader?.Invoke(goal), () => PreLandingMergeConflictProbe(goal)));
            if (probe.Outcome == AdditiveConflictProbeOutcome.Indeterminate)
                Console.WriteLine($"PRE_LANDING_CONFLICT_PROBE goal={goal.Id.Value[..8]} result=indeterminate reason={probe.Reason}");
            if (probe.Outcome != AdditiveConflictProbeOutcome.Unresolvable ||
                !ConductorGitRevisionReader.TryNormalize(probe.BranchRevision, out var branch) ||
                !ConductorGitRevisionReader.TryNormalize(probe.MainRevision, out var main))
                return null;
            var fingerprint = new GateReadyCandidateRevisionPair(branch, main).Fingerprint;
            if (alreadyEscalatedAt(fingerprint)) return null;
            var result = CreateLandingRebaseOutcome(goal, goal.Id.Value[..8], policy, "pre-landing", true,
                new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.Conflict, GoalWorktrees.BranchName(goal.Id),
                    probe.Reason, exclusion.ConflictPaths.ToArray(), "workspace rebase"), out _);
            if (result is not null) revisionFingerprint = fingerprint;
            return result;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"PRE_LANDING_CONFLICT_PROBE goal={goal.Id.Value[..8]} result=indeterminate reason={ex.Message}");
            return null;
        }
    }

    internal const string CandidateDeclineVerifiedTransitionRequiresOperator = "verified-transition-requires-operator";
    internal const string CandidateDeclineLifecycleNotVerified = "lifecycle-not-verified";
    internal const string CandidateDeclineVerificationIncomplete = "verification-incomplete";
    internal const string CandidateDeclineHoldActive = "hold-active";
    private const string CandidateDeclinePreAdmissionIntegration = "pre-admission-integration";

    internal ConductorParallelAcceptanceCandidate? TryBuildParallelAcceptanceCandidate(
        Goal goal,
        ConductorAutonomyPolicy policy,
        int slotIndex,
        out string? reason) =>
        BuildParallelAcceptanceCandidate(goal, policy, slotIndex, integrateMain: true, out reason, out _);

    private ConductorParallelAcceptanceCandidate? BuildParallelAcceptanceCandidate(
        Goal goal, ConductorAutonomyPolicy policy, int slotIndex, bool integrateMain,
        out string? reason, out ConductorAdvanceResult? admissionOutcome)
    {
        admissionOutcome = null;
        // Receipt replay (integrateMain: false) already has a gate result.
        reason = ParallelAcceptanceEligibility.GetDeclineReason(goal, policy.GetTransitionDecision(GoalLifecycleState.Verified),
            GetFacts,
            subject => HasActiveApparatusHold(subject, out _) || HasActiveOwnerReviewHold(subject, out _, out _) ||
                (integrateMain && PendingLandingApprovalHold.ReadResult(_executionDirectory, subject, policy,
                    _parallelAcceptanceAttemptCoordinator.HasLiveAttempt, _resolveAcceptanceHeads, _getLandingFileScopes) is not null));
        if (reason is not null) return null;

        (string? BranchHeadSha, string? MainHeadSha) heads;
        if (integrateMain && !_parallelAcceptanceAttemptCoordinator.HasLiveAttempt(goal.Id.Value))
        {
            using var mutation = _tryAcquireEvidenceMutationLease(goal, "conductor:pre-acceptance-integration")
                ?? throw new EvidenceMutationLeaseUnavailableException(
                    $"Unable to acquire the evidence mutation lease for pre-acceptance integration of goal {goal.Id.Value[..8]}.");
            admissionOutcome = RebaseBeforeAcceptance(goal, goal.Id.Value[..8], policy, applySideEffects: true, out _);
            if (admissionOutcome is not null)
            {
                reason = CandidateDeclinePreAdmissionIntegration;
                return null;
            }
            heads = _resolveAcceptanceHeads(goal);
        }
        else
        {
            heads = _resolveAcceptanceHeads(goal);
        }

        if (_soloBaselineRepair?.TryDeclineAdmission(goal, heads.BranchHeadSha, heads.MainHeadSha, out reason) == true) return null;
        ParallelAcceptanceEligibility.ValidateSlot(goal, slotIndex, _parallelAcceptanceAttemptCoordinator.HasLiveAttempt,
            TryGetActiveEvidenceMutationLease, GetAcceptanceSlotCount);
        var scopePaths = _getLandingFileScopes(goal);
        if (integrateMain && !_parallelAcceptanceAttemptCoordinator.HasLiveAttempt(goal.Id.Value))
            admissionOutcome = PendingLandingApprovalHold.ReadResult(_executionDirectory, goal, policy, heads, scopePaths);
        reason = admissionOutcome is null ? null : CandidateDeclineHoldActive;
        return reason is null ? ConductorParallelAcceptanceCandidate.Create(goal, slotIndex, scopePaths, heads.BranchHeadSha, heads.MainHeadSha) : null;
    }

    internal GateReadyCandidateProjectionResult ProjectGateReadyCandidate(
        Goal goal,
        ConductorAutonomyPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(policy);
        if (MultiRepositoryGoal.Exclusion(goal) is { } repositoryHold) return repositoryHold;

        if (HasActiveOwnerReviewHold(goal, out _, out _))
            return ExcludedGateReadyCandidate(GateReadyCandidateExclusionReason.OwnerReviewHold);

        if (HasActiveApparatusHold(goal, out _))
            return ExcludedGateReadyCandidate(GateReadyCandidateExclusionReason.ApparatusHold);
        return MergeTrainOwnChangeIdentityResolver.Attach(GateReadyCandidateProjector.ApplyBaselineRepairHold(
            ProjectUncachedGateReadyCandidate(goal, policy), goal, _soloBaselineRepair), _cohortWorkspace);
    }

    private GateReadyCandidateProjectionResult ProjectUncachedGateReadyCandidate(Goal goal, ConductorAutonomyPolicy policy) =>
        GateReadyProjectionCache.ProjectUncached(goal, policy, GetFacts, _isVerificationGateSatisfied, _classifyChangeRisk, _gateReadyCandidateProjector);

    private static GateReadyCandidateProjectionResult.Excluded ExcludedGateReadyCandidate(
        GateReadyCandidateExclusionReason reason) => new(reason);

    internal bool TryGetCohortGateHold(GoalId goalId, out string detail, bool sweep = true)
    {
        if (sweep) SweepCompletedCohortGateRuns();
        foreach (var pair in _cohortGateRuns)
        {
            if (!pair.Value.MemberGoalIds.Contains(goalId.Value))
            {
                continue;
            }

            detail = FormatCohortGateInFlightDetail(pair.Value, _utcNow());
            return true;
        }

        detail = string.Empty;
        return false;
    }

    internal ConductorParallelAcceptanceRunResult RunPreReviewFocusedEvidence(
        ConductorParallelAcceptanceCandidate candidate,
        string request,
        DotnetBuildEnvironmentLease? stableSlotLease,
        CancellationToken cancellationToken) =>
        ConductorParallelAcceptanceRunResult.Focused(
            candidate,
            _runFocusedEvidence(candidate.Goal, request, stableSlotLease, cancellationToken));

    internal ConductorParallelAcceptanceRunResult? RunParallelLandingAcceptancePreSlot(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy)
    {
        if (_executionDirectory is null)
        {
            return null;
        }

        var effectiveCandidate = RefreshParallelAcceptanceCandidate(candidate);
        var branchHeadSha = effectiveCandidate.BranchHeadSha;
        if (string.IsNullOrWhiteSpace(branchHeadSha) ||
            !IsCommitReachableFromMain(_executionDirectory, branchHeadSha, _integrationBranch))
        {
            return RunParallelLandingSourceSizePreflight(effectiveCandidate);
        }

        var skippedAt = DateTimeOffset.UtcNow;
        var mergeCommitSha = RecoverMainMergeCommitForBranchTip(_executionDirectory, branchHeadSha, _integrationBranch);
        var detail = $"Acceptance skipped:skip-already-merged goalId={effectiveCandidate.Goal.Id.Value}; branchRef={GoalWorktrees.BranchName(effectiveCandidate.Goal.Id)}; mergeCommitSha={mergeCommitSha}; skippedAtUtc={skippedAt:O}.";
        GoalOperationJournal.AcceptanceSkippedAlreadyMerged(
            _executionDirectory,
            effectiveCandidate.Goal,
            "conductor:acceptance",
            branchHeadSha,
            effectiveCandidate.MainHeadSha,
            detail,
            skippedAt);
        return ConductorParallelAcceptanceRunResult.Early(
            effectiveCandidate,
            new ConductorAdvanceResult(
                effectiveCandidate.Goal.Id.Value,
                effectiveCandidate.GoalPrefix,
                policy.Name,
                new ConductorAdvanceOutcome.Done(GoalLifecycleState.Verified)),
            new ConductorParallelAcceptanceEarlyOutcome(
                "skip-already-merged",
                GoalLifecycleState.Verified,
                detail));
    }

    private ConductorParallelAcceptanceCandidate RefreshParallelAcceptanceCandidate(
        ConductorParallelAcceptanceCandidate candidate) =>
        ConductorParallelAcceptanceCandidate.Create(
            candidate.Goal,
            candidate.SlotIndex,
            candidate.ScopePaths,
            TryResolveAcceptanceBranchHead(candidate.Goal),
            _executionDirectory is null ? null : TryResolveGitHead(_executionDirectory));

    internal static bool IsAcceptanceAttemptCancelled(
        OrchestratorWorkspace workspace,
        GoalId goalId,
        Func<GoalId, GoalStatus?>? loadGoalStatus = null,
        Func<bool>? attemptInvalidationRecorded = null) =>
        GetAcceptanceAttemptCancellationDecision(
            workspace,
            goalId,
            loadGoalStatus,
            attemptInvalidationRecorded).ShouldCancel;

    internal static AcceptanceAttemptCancellationDecision GetAcceptanceAttemptCancellationDecision(
        OrchestratorWorkspace workspace,
        GoalId goalId,
        Func<GoalId, GoalStatus?>? loadGoalStatus = null,
        Func<bool>? attemptInvalidationRecorded = null)
    {
        var invalidated = false;
        if (attemptInvalidationRecorded is not null)
        {
            try
            {
                invalidated = attemptInvalidationRecorded();
            }
            catch
            {
                // Attempt metadata is supplementary stop evidence. Every operator stop also updates the
                // fail-closed goal record, so transient metadata I/O must not recreate spurious cancellation.
            }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var snapshot = loadGoalStatus is null
                    ? SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath)
                        .LoadGoalAsync(goalId).GetAwaiter().GetResult()
                    : null;
                var observedStatus = loadGoalStatus is null ? snapshot?.Status : loadGoalStatus(goalId);
                return AcceptanceAttemptCancellation.Decide(
                    observedStatus,
                    goalRecordReadable: true,
                    attemptInvalidationRecorded: invalidated);
            }
            catch
            {
                // Retry immediately: this callback runs at every gate-check boundary and must stay cheap.
            }
        }

        return AcceptanceAttemptCancellation.Decide(
            observedStatus: null,
            goalRecordReadable: false,
            attemptInvalidationRecorded: invalidated);
    }

    internal ConductorAdvanceResult CompleteParallelLandingAcceptance(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        AcceptanceVerificationSummary acceptance,
        out bool evidenceMutationLeaseHeld)
    {
        evidenceMutationLeaseHeld = false;
        using var evidenceMutationLease = _tryAcquireEvidenceMutationLease(
            candidate.Goal,
            "conductor:parallel-land");
        if (evidenceMutationLease is null)
        {
            var held = ReplacementEvidenceMutationHeld(candidate.Goal, candidate.GoalPrefix, policy);
            evidenceMutationLeaseHeld = true;
            return held;
        }

        acceptance = NormalizeNamedFailedChecksForRetry(acceptance);
        var currentGoal = GetCurrentGoal(candidate.Goal);
        var decision = LandingGoalStateGuardPolicy.Evaluate(new(currentGoal.Status, null, null, acceptance.Passed));
        if (decision.Action == LandingGoalStateGuardAction.Hold)
            return MakeResult(currentGoal.Id.Value, candidate.GoalPrefix, policy,
                new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verified, decision.Reason) { Decision = decision.ToRecord() });
        if (!acceptance.Passed || acceptance.UnmetCriteria.Count > 0)
        {
            return CompleteLandingAfterAcceptance(candidate.Goal, candidate.GoalPrefix, policy, acceptance);
        }
        return CompleteParallelLandingAfterPreMergeRebase(candidate, policy, acceptance);
    }

    internal ConductorAdvanceResult EscalateParallelLandingAcceptance(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        string reason,
        PolicyDecisionRecord decision,
        ConductorEscalationKind? kind = null) =>
        Escalate(candidate.Goal, candidate.GoalPrefix, policy, GoalLifecycleState.Verified, reason, kind, decision);

    internal ConductorAdvanceResult EscalateParallelLandingAcceptance(
        Goal goal,
        ConductorAutonomyPolicy policy,
        string reason,
        PolicyDecisionRecord decision,
        ConductorEscalationKind? kind = null) =>
        Escalate(goal, goal.Id.Value[..8], policy, GoalLifecycleState.Verified, reason, kind, decision);

    internal static AcceptanceVerificationSummary NormalizeNamedFailedChecksForRetry(AcceptanceVerificationSummary acceptance) =>
        ParallelAcceptanceFailureChecks.NormalizeNamedFailedChecksForRetry(acceptance);

    internal static AcceptanceVerificationSummary ClassifyInheritedBaselineApparatus(
        AcceptanceVerificationSummary acceptance)
    {
        if (acceptance.Passed ||
            acceptance.FailedChecks is not { Count: > 0 } failedChecks ||
            acceptance.CheckAttributions is not { Count: > 0 } attributions ||
            !failedChecks.All(name => attributions.Any(attribution =>
                attribution.CheckName.Equals(name, StringComparison.Ordinal) &&
                attribution.Origin == AcceptanceFailureOrigin.Inherited &&
                attribution.Cause == AcceptanceFailureCause.EnvironmentalApparatus)))
        {
            return acceptance;
        }

        var inheritedChecks = failedChecks.ToHashSet(StringComparer.Ordinal);
        var classifiedChecks = acceptance.UnmetCriteria
            .Select(check => !check.Advisory && inheritedChecks.Contains(check.Name)
                ? check with
                {
                    FailureClassification = AcceptanceFailureClassifications.InheritedBaselineApparatus
                }
                : check)
            .ToArray();
        return acceptance with { UnmetCriteria = classifiedChecks };
    }

    internal static bool IsEnvironmentalApparatusAcceptanceRun(AcceptanceVerificationSummary acceptance)
    {
        if (acceptance.RequiredUnmetCriteria is not { Count: > 0 } requiredUnmetCriteria)
        {
            return false;
        }

        return requiredUnmetCriteria.All(check =>
            check.FailureClassification is
                AcceptanceFailureClassifications.GateEnvironmentInterference or
                AcceptanceFailureClassifications.MissingTool or
                AcceptanceFailureClassifications.AssemblyCleanupFailure or
                AcceptanceFailureClassifications.InheritedBaselineApparatus or AcceptanceFailureClassifications.SharedGateApparatusInvalidated ||
            acceptance.CheckAttributions is { Count: > 0 } attributions &&
            attributions.Any(attribution =>
                attribution.CheckName.Equals(check.Name, StringComparison.Ordinal) &&
                attribution.Cause == AcceptanceFailureCause.EnvironmentalApparatus));
    }

    private static bool IsSameApparatusFailurePair(
        AcceptanceFailureSummary? failure,
        (string? BranchHeadSha, string? MainHeadSha) current)
    {
        if (failure is not { IsEnvironmentalApparatus: true })
        {
            return false;
        }

        return ShaIsUnchangedOrUnknown(failure.BranchHeadSha, current.BranchHeadSha) &&
            ShaIsUnchangedOrUnknown(failure.MainHeadSha, current.MainHeadSha);
    }

    private bool HasActiveApparatusHold(
        Goal goal,
        out (string? BranchHeadSha, string? MainHeadSha) current)
    {
        current = (null, null);
        if (goal.LatestAcceptanceFailure is not { IsEnvironmentalApparatus: true })
        {
            return false;
        }

        current = _resolveAcceptanceHeads(goal);
        return IsSameApparatusFailurePair(goal.LatestAcceptanceFailure, current);
    }

    private static bool ShaIsUnchangedOrUnknown(string? recorded, string? current) =>
        string.IsNullOrWhiteSpace(recorded) ||
        string.IsNullOrWhiteSpace(current) ||
        recorded.Equals(current, StringComparison.OrdinalIgnoreCase);

    internal ConductorAdvanceResult ReplayParallelLandingEarlyOutcome(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorAdvanceResult earlyResult,
        ConductorParallelAcceptanceEarlyOutcome? earlyOutcome)
    {
        if (earlyOutcome is null)
        {
            return earlyResult;
        }

        return earlyOutcome.Kind switch
        {
            ConductorParallelAcceptanceEarlyOutcome.MissingBranchRetiredKind =>
                ReplayMissingBranchRetirement(candidate, policy, earlyOutcome),
            ConductorParallelAcceptanceEarlyOutcome.PreLandingEscalatedKind => EscalateOrBeginConflictIntegration(
                candidate.Goal, candidate.GoalPrefix, policy, earlyOutcome.State, LandingDecisionFacts.ReplayDecision(earlyResult, earlyOutcome.Detail)),
            _ => earlyResult
        };
    }

    private ConductorAdvanceResult ReplayMissingBranchRetirement(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceEarlyOutcome earlyOutcome)
    {
        _recordMissingBranchRetirement(candidate.Goal, earlyOutcome.Detail);
        return MakeResult(
            candidate.Goal.Id.Value,
            candidate.GoalPrefix,
            policy,
            new ConductorAdvanceOutcome.Done(earlyOutcome.State));
    }
}
