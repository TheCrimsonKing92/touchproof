using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal const string CohortGateRetiredReason = "cohort-gate-retired";

    internal ConductorAcceptanceCohortRunResult RunAcceptanceCohort(
        ConductorAcceptanceCohortSelection selection,
        IReadOnlyList<Goal> orderedGoals,
        ConductorAutonomyPolicy policy,
        CancellationToken cancellationToken = default,
        Action? onGateAdmitted = null,
        bool runGateInBackground = false)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(orderedGoals);
        if (EnvironmentGate?.CheckMany(orderedGoals.Where(goal => selection.Members.Any(member => member.GoalId == goal.Id)), policy) is { } environmentHolds)
            return new(null, environmentHolds, "Environment hold prevents cohort gate start.");
        if (_runAcceptanceCohortOverride is not null)
        {
            return _runAcceptanceCohortOverride(selection, orderedGoals, policy);
        }
        // Drained ahead of the production-dependency check so a faulted background completion is always
        // reported as data; describing the fault needs the selection only, not the cohort dependencies.
        // A direct caller that did not come through RunAcceptanceCohortForTick still gets the held result
        // rather than the background thread's exception.
        if (TakeCohortGateFault(selection) is { } backgroundFault)
        {
            return CohortGateFaulted(orderedGoals, policy, backgroundFault);
        }

        if (_cohortKernel is null ||
            _cohortWorkspace is null ||
            _cohortAcceptanceVerifier is null ||
            _cohortAcceptanceStore is null)
        {
            throw new InvalidOperationException("Production acceptance cohort dependencies are unavailable.");
        }

        var goalsById = orderedGoals.ToDictionary(goal => goal.Id);
        var goals = selection.Members.Select(member =>
            goalsById.TryGetValue(member.GoalId, out var goal)
                ? goal
                : throw new InvalidOperationException($"Selected cohort goal {member.GoalId.Value} is not in the current Ready batch.")).ToArray();
        var bindings = selection.BindMembers(id => goalsById[id].AuthoritativeBrief.Version);
        AcceptanceCohortWorkspace integration;
        try
        {
            integration = GoalWorktrees.CreateAcceptanceCohortWorkspace(
                _cohortWorkspace.ExecutionDirectory,
                selection.Members[0].MainRevision,
                bindings, _integrationBranch,
                _cohortCleanupHooks);
        }
        catch (AcceptanceCohortMaterializationException ex)
        {
            return MaterializationFallback(ex.Kind, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return MaterializationFallback(
                AcceptanceCohortMaterializationFailureKind.WorkspaceFailure,
                ex.Message);
        }

        using var integrationScope = integration;
        string manifestIdentity;
        try
        {
            manifestIdentity = _cohortAcceptanceVerifier.ComputeEffectivePlanIdentity(
                integration.Path,
                bindings.SelectMany(member => member.LandingPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return MaterializationFallback(
                AcceptanceCohortMaterializationFailureKind.ManifestUnavailable,
                ex.Message);
        }
        var identity = AcceptanceCohortIdentity.Create(
            bindings,
            selection.Members[0].MainRevision,
            integration.TreeRevision,
            manifestIdentity);
        var receipt = _cohortAcceptanceStore.TryReadReceipt(identity.Value);
        if (receipt?.Invalidation is not null ||
            receipt?.Outcome == AcceptanceCohortGateOutcome.Invalidated)
        {
            _cohortAcceptanceStore.SuppressPair(
                GroupedPairFingerprint.Compute(selection.Members[0], selection.Members[1]),
                identity.Value);
            return CohortOrdinaryFallback(
                receipt,
                "persisted cohort invalidation exhausted shared-receipt reuse; exact pair suppressed and routed to ordinary acceptance");
        }

        if (receipt is null || receipt.Outcome == AcceptanceCohortGateOutcome.InfrastructureFailure)
        {
            return new(receipt, new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal),
                $"outcome=refused reason={CohortGateRetiredReason} fallback=ordinary cohort={identity.Value}");
        }

        if (receipt is { Outcome: AcceptanceCohortGateOutcome.Passed } &&
            !receipt.HasAuthoritativeLandingEvidence)
        {
            receipt = _cohortAcceptanceStore.InvalidateLanding(
                identity.Value,
                AcceptanceCohortInvalidationReason.EvidenceUnavailable,
                "Cached passing receipt lacks successful exit or immutable content-bound coherent TRX evidence.");
            return CohortReprojection(
                receipt,
                "cached passing receipt lacks successful exit and extant coherent TRX evidence; both goals held for fresh Ready projection and pair selection");
        }

        try
        {
            integration.AssertGoalBranchesUnchanged();
        }
        catch (InvalidOperationException ex)
        {
            receipt = _cohortAcceptanceStore.InvalidateLanding(
                identity.Value,
                AcceptanceCohortInvalidationReason.GoalBranchChanged,
                $"Post-gate goal branch changed: {GroupedGateDetail.Bound(ex.Message)}");
            return CohortReprojection(receipt, $"post-gate goal branch changed; fresh Ready projection required; detail={GroupedGateDetail.Bound(ex.Message)}");
        }
        if (receipt.Outcome == AcceptanceCohortGateOutcome.Failed &&
            receipt.Attribution != AcceptanceCohortAttributionOutcome.NotApplicable)
        {
            var innocentGoalId = receipt.Attribution switch
            {
                AcceptanceCohortAttributionOutcome.FirstMemberFailed => bindings[1].GoalId,
                AcceptanceCohortAttributionOutcome.SecondMemberFailed => bindings[0].GoalId,
                _ => (GoalId?)null
            };
            _cohortAcceptanceStore.EnsureAttributionSideEffects(
                identity.Value,
                receipt.Attribution,
                GroupedPairFingerprint.Compute(selection.Members[0], selection.Members[1]),
                innocentGoalId);
        }

        if (receipt.Outcome == AcceptanceCohortGateOutcome.Passed)
        {
            for (var index = 0; index < goals.Length; index++)
            {
                if (ProjectGateReadyCandidate(goals[index], policy) is not GateReadyCandidateProjectionResult.Ready live ||
                    !live.Projection.Equals(selection.Members[index]))
                {
                    receipt = _cohortAcceptanceStore.InvalidateLanding(
                        identity.Value,
                        AcceptanceCohortInvalidationReason.BindingChanged,
                        $"Post-gate Ready projection changed for goal {goals[index].Id.Value}.");
                    return CohortReprojection(receipt, "post-gate binding changed; both goals held for fresh Ready projection and pair selection");
                }
            }
            try
            {
                integration.AssertGoalBranchesUnchanged();
            }
            catch (InvalidOperationException ex)
            {
                receipt = _cohortAcceptanceStore.InvalidateLanding(
                    identity.Value,
                    AcceptanceCohortInvalidationReason.GoalBranchChanged,
                    $"Post-gate goal branch changed: {GroupedGateDetail.Bound(ex.Message)}");
                return CohortReprojection(receipt, $"post-gate goal branch changed; fresh Ready projection required; detail={GroupedGateDetail.Bound(ex.Message)}");
            }
            var landing = LandingExecutor.ExecuteCohort(
                _cohortKernel,
                goals,
                _cohortWorkspace,
                receipt,
                integration.CommitRevision,
                _cohortAcceptanceStore,
                policy,
                _cohortEventWriter,
                LandingMutationBlocker);
            if (!landing.MainAdvanced)
            {
                if (landing.Outcome == GroupedLandingOutcome.StateInvalidated)
                {
                    receipt = landing.DisposedReceipt ?? _cohortAcceptanceStore.InvalidateLanding(
                        identity.Value,
                        AcceptanceCohortInvalidationReason.LandingStateChanged,
                        landing.Message);
                    return CohortReprojection(receipt, $"{landing.Message} fresh Ready projection required");
                }
                return CohortHeld(goals, policy, landing.DisposedReceipt ?? receipt, landing.Message) with { CriterionEvidenceBlockedGoalIds = landing.CriterionEvidenceBlockedGoalIds };
            }

            foreach (var goal in goals)
            {
                var landingResult = CohortLandingResults.Create(
                    goal.Id.Value, identity.Value, landing.Message, landing.CommitRevision,
                    selection.Members.SelectMany(member => member.LandingPaths).ToArray());
                SuccessfulLandingSink?.Invoke(CohortLandingResults.Notification(landingResult, receipt));
                _afterSuccessfulLanding(goal, landingResult);
            }
            _cohortAcceptanceStore.CompleteLandingEffects(identity.Value, receipt.ReceiptId);
            return new ConductorAcceptanceCohortRunResult(
                receipt,
                goals.ToDictionary(
                    goal => goal.Id.Value,
                    goal => MakeResult(
                        goal.Id.Value,
                        goal.Id.Value[..8],
                        policy,
                        new ConductorAdvanceOutcome.Executed(
                            GoalLifecycleState.Verified,
                            $"Landed by shared cohort receipt {receipt.ReceiptId}.")),
                    StringComparer.Ordinal),
                $"outcome=passed receipt={receipt.ReceiptId} tree={identity.CombinedTreeRevision} gateMs={receipt.GateElapsedMilliseconds} " +
                $"gateExit={receipt.GateExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} " +
                $"trxCount={receipt.GateTestResultPaths.Count}");
        }

        var shouldUseOrdinaryFallback = receipt.Outcome == AcceptanceCohortGateOutcome.Failed && receipt.Attribution == AcceptanceCohortAttributionOutcome.NotApplicable;
        return shouldUseOrdinaryFallback
            ? CohortOrdinaryFallback(receipt, "deterministic cohort content failure has no member attribution; members remain eligible for ordinary acceptance")
            : ApplyCohortAttributionFailureVerdicts(CohortHeld(goals, policy, receipt, receipt.Outcome == AcceptanceCohortGateOutcome.Failed
                ? $"deterministic RED; attribution={receipt.Attribution}"
                : $"cohort infrastructure outcome={receipt.Outcome}; no attribution or landing"), goals, receipt, policy);

        ConductorAcceptanceCohortRunResult MaterializationFallback(
            AcceptanceCohortMaterializationFailureKind outcome,
            string detail)
        {
            var failure = _cohortAcceptanceStore.SaveMaterializationFailure(
                bindings,
                selection.Members[0].MainRevision,
                outcome,
                GroupedGateDetail.Bound(detail));
            return new ConductorAcceptanceCohortRunResult(
                Receipt: null,
                new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal),
                $"outcome=materialization-failure kind={failure.Outcome} attempt={failure.AttemptId} fallback=ordinary detail={GroupedGateDetail.Bound(failure.Detail)}");
        }

        ConductorAcceptanceCohortRunResult CohortReprojection(
            AcceptanceCohortReceipt diagnosticReceipt,
            string detail) => CohortHeld(goals, policy, diagnosticReceipt, detail);

        ConductorAcceptanceCohortRunResult CohortOrdinaryFallback(
            AcceptanceCohortReceipt diagnosticReceipt,
            string detail) => new(
                diagnosticReceipt,
                new Dictionary<string, ConductorAdvanceResult>(StringComparer.Ordinal),
                $"outcome={diagnosticReceipt.Outcome} receipt={diagnosticReceipt.ReceiptId} " +
                $"invalidation={diagnosticReceipt.Invalidation?.Reason.ToString() ?? "legacy"} fallback=ordinary " +
                $"detail={GroupedGateDetail.Bound(detail)}");
    }

    private static string CohortGateMemberPairKey(ConductorAcceptanceCohortSelection selection) =>
        CohortGateRunIdentity(selection.Members.Select(member => member.GoalId.Value));

    private static ConductorAcceptanceCohortRunResult CohortHeld(
        IReadOnlyList<Goal> goals,
        ConductorAutonomyPolicy policy,
        AcceptanceCohortReceipt receipt,
        string detail) => new(
            receipt,
            goals.ToDictionary(
                goal => goal.Id.Value,
                goal => MakeResult(
                    goal.Id.Value,
                    goal.Id.Value[..8],
                    policy,
                    new ConductorAdvanceOutcome.Held(
                        GoalLifecycleState.Verified,
                        $"Acceptance cohort {receipt.Identity.Value}: {detail}")),
                StringComparer.Ordinal),
            $"outcome={receipt.Outcome} receipt={receipt.ReceiptId} attribution={receipt.Attribution} detail={GroupedGateDetail.Bound(detail)}");
}
