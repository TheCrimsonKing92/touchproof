using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    internal enum SoloAcceptanceAdmissionKind
    {
        Admissible, Completed, VerificationGate, EngineCircuit, SlotSettings,
        Capacity, Fairness, CandidateUnavailable, ResourceConflict, WorkspaceProbeBackoff, UnresolvedObligationSelector,
        Seniority, RepairReservation
    }

    internal sealed record SoloAcceptanceAdmission(
        SoloAcceptanceAdmissionKind Kind,
        ConductorParallelAcceptanceCandidate? Candidate = null,
        string? Reason = null,
        string? ProgressLine = null,
        LiveAcceptanceAdmissionDecision? CapacityDecision = null,
        ParallelAcceptanceOldestWaiterObservation? StalledOldestBypass = null,
        bool OldestRepairPending = false);

    // Hypothetical passed-pair and grouped probes cannot arm a solo reservation.
    private SoloAcceptanceAdmission EvaluateSoloAcceptanceAdmissibility(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal,
        ConductorAutonomyPolicy policy, LiveAcceptanceCensus census, int configuredWidth,
        IReadOnlySet<int> activeSlots, IReadOnlyList<ConductorParallelAcceptanceCandidate> activeCandidates,
        IReadOnlySet<string> liveGoalIds, ParallelAcceptanceOldestWaiterObservation oldestObservation,
        bool oldestServedThisTick, int tick, GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass? selectorInventory = null) =>
        BypassSeniority.ApplyReservation(EvaluateSoloAcceptanceCandidate(kernel, driver, goal, policy, census, configuredWidth,
            activeSlots, activeCandidates, liveGoalIds, oldestObservation, oldestServedThisTick, tick, selectorInventory),
            goal, driver, oldestObservation.Waiter, liveGoalIds.Contains(goal.Id.Value), tick,
            oldestServedThisTick ? null : selectorInventory?.Emit);

    private SoloAcceptanceAdmission EvaluateSoloAcceptanceCandidate(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal,
        ConductorAutonomyPolicy policy, LiveAcceptanceCensus census, int configuredWidth,
        IReadOnlySet<int> activeSlots, IReadOnlyList<ConductorParallelAcceptanceCandidate> activeCandidates,
        IReadOnlySet<string> liveGoalIds, ParallelAcceptanceOldestWaiterObservation oldestObservation,
        bool oldestServedThisTick, int tick, GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass? selectorInventory)
    {
        if (goal.Status == GoalStatus.Completed)
        {
            return new(SoloAcceptanceAdmissionKind.Completed,
                Reason: "Completed goal requires operator acceptance; background acceptance cannot reopen a landed goal.",
                ProgressLine: $"ADMISSION tick={tick} result=held reason=completed-goal-operator-acceptance goal={goal.Id.Value[..8]}");
        }

        var verificationGate = kernel.BuildVerificationGate(goal.Id);
        if (!verificationGate.IsSatisfied)
        {
            var blockingReasons = string.Join(',', verificationGate.Tasks
                .Where(task => task.GateStatus != VerificationGateStatus.Passed)
                .Select(task => $"{task.Role}:{task.Reason}"));
            var reason = BoundSingleLine(
                $"inconsistent {goal.Status} state: authoritative task verification gate unsatisfied ({blockingReasons}); " +
                "apply verify-manual or retry before acceptance");
            return new(SoloAcceptanceAdmissionKind.VerificationGate, Reason: reason,
                ProgressLine: $"ADMISSION tick={tick} result=escalated reason=authoritative-verification-gate-unsatisfied goal={goal.Id.Value[..8]} detail={SanitizeReason(reason)}");
        }

        var engineHealth = _acceptanceEngineCircuit?.Read();
        if (IsAcceptanceEngineCircuitHoldRequired(goal.Status, engineHealth))
        {
            return new(SoloAcceptanceAdmissionKind.EngineCircuit,
                Reason: BuildAcceptanceEngineHoldReason(engineHealth!),
                ProgressLine: $"ADMISSION tick={tick} result=held reason=acceptance-engine-circuit goal={goal.Id.Value[..8]} health={engineHealth!.Health}");
        }

        int slotCount;
        try
        {
            slotCount = driver.GetAcceptanceSlotCount(goal);
            if (slotCount is < 1 || slotCount > MaxParallelAcceptanceCapacity)
            {
                throw new InvalidDataException(
                    $"Acceptance slot count {slotCount} must be between 1 and maximum {MaxParallelAcceptanceCapacity}.");
            }
            slotCount = Math.Min(slotCount, configuredWidth);
        }
        catch (Exception ex)
        {
            return new(SoloAcceptanceAdmissionKind.SlotSettings,
                Reason: $"invalid parallel acceptance slot settings: {SanitizeReason(ex.Message)}",
                ProgressLine: $"ADMISSION tick={tick} result=escalated reason=parallel-acceptance-slot-settings goal={goal.Id.Value[..8]} detail={SanitizeReason(ex.Message)}");
        }

        var hasLiveAttempt = liveGoalIds.Contains(goal.Id.Value);
        if (!hasLiveAttempt && BypassSeniority.CompetitorHold(goal) is { } competitorHold)
            return new(SoloAcceptanceAdmissionKind.Seniority,
                Reason: $"solo baseline repair seniority waiting for {competitorHold}",
                ProgressLine: $"ADMISSION tick={tick} result=held reason=solo-baseline-repair-seniority-held goal={goal.Id.Value[..8]} {competitorHold}");

        var capacity = DecideLiveAcceptanceAdmission(census, slotCount);
        if (!capacity.IsAdmitted)
        {
            return new(SoloAcceptanceAdmissionKind.Capacity, CapacityDecision: capacity);
        }

        var oldestWaiter = oldestObservation.Waiter;
        var fairnessApplies = !BypassSeniority.IsSenior(goal) && !hasLiveAttempt && oldestWaiter is not null && goal.Id != oldestWaiter.Id &&
            !oldestServedThisTick && ShouldDeferForParallelAcceptanceFairness(oldestWaiter.Id.Value);
        var candidate = TryBuildParallelAcceptanceCandidate(driver, goal, policy,
            SelectAvailableParallelAcceptanceSlot(activeSlots, slotCount), out var buildException, out var declineReason);
        if (candidate is null)
        {
            var oldestRepairPending = goal.Id == oldestWaiter?.Id && BypassSeniority.IsRepairPendingHold(goal, declineReason);
            return buildException is null
                ? new(SoloAcceptanceAdmissionKind.CandidateUnavailable,
                    ProgressLine: $"ADMISSION tick={tick} result=held reason=parallel-acceptance-candidate-none goal={goal.Id.Value[..8]} detail={declineReason}",
                    OldestRepairPending: oldestRepairPending)
                : new(SoloAcceptanceAdmissionKind.CandidateUnavailable,
                    Reason: SoloAcceptanceCandidatePreparation.FormatUnavailable(buildException),
                    ProgressLine: $"ADMISSION tick={tick} result=held reason=parallel-acceptance-candidate goal={goal.Id.Value[..8]} detail={SanitizeReason(buildException.Message)}",
                    OldestRepairPending: oldestRepairPending);
        }
        if (driver.ParallelAcceptanceAttemptCoordinator.TryReadWorkspaceProbeBackoff(candidate, out var notBefore))
        {
            var deadline = notBefore.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return new(SoloAcceptanceAdmissionKind.WorkspaceProbeBackoff, candidate,
                $"workspace-probe-backoff not_before={deadline}",
                $"ADMISSION tick={tick} result=held reason=workspace-probe-backoff goal={goal.Id.Value[..8]} not_before={deadline}");
        }
        if (fairnessApplies && !oldestObservation.IsStalled)
        {
            return new(SoloAcceptanceAdmissionKind.Fairness, candidate,
                $"parallel acceptance fairness waiting for oldest verified goal {oldestWaiter!.Id.Value[..8]}; retry on next conduct tick",
                $"ADMISSION tick={tick} result=deferred reason=parallel-acceptance-fairness goal={goal.Id.Value[..8]} oldest={oldestWaiter.Id.Value[..8]}");
        }
        if (DetectSoloAcceptanceResourceConflict(candidate, activeCandidates) is { } conflict)
        {
            return conflict;
        }
        return GateObligationSelectorPreAdmissionClassifier.CheckSolo(kernel, driver, goal, policy, _workspace, selectorInventory,
            new(SoloAcceptanceAdmissionKind.Admissible, candidate, StalledOldestBypass: fairnessApplies ? oldestObservation : null));
    }

    internal static SoloAcceptanceAdmission? DetectSoloAcceptanceResourceConflict(
        ConductorParallelAcceptanceCandidate candidate,
        IReadOnlyList<ConductorParallelAcceptanceCandidate> activeCandidates)
    {
        var blocking = activeCandidates.FirstOrDefault(existing => existing.Overlaps(candidate));
        return blocking is null ? null : new(SoloAcceptanceAdmissionKind.ResourceConflict, candidate,
            $"parallel acceptance resource conflict with live acceptance goal:{blocking.GoalPrefix}; retry on next conduct tick");
    }

    internal static ParallelLandingOutcome? ApplySoloAcceptanceHold(
        SoloAcceptanceAdmission admission, ConductorDriver driver, Goal goal,
        ConductorAutonomyPolicy policy, List<string> changedGoalLines)
    {
        var result = admission.Kind switch
        {
            SoloAcceptanceAdmissionKind.VerificationGate =>
                EscalateParallelAcceptanceSafely(driver, goal, policy, admission.Reason!,
                    ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                        new(ParallelLandingAcceptanceEscalationCause.VerificationGateAdmission, null, AdmissionPath: "solo"),
                        admission.Reason!).ToRecord()),
            SoloAcceptanceAdmissionKind.SlotSettings =>
                driver.EscalateParallelLandingAcceptance(goal, policy, admission.Reason!,
                    ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                        new(ParallelLandingAcceptanceEscalationCause.SlotSettingsAdmission, null),
                        admission.Reason!).ToRecord()),
            SoloAcceptanceAdmissionKind.Capacity =>
                AdmissionDeniedHeld(goal, policy, admission.CapacityDecision!),
            SoloAcceptanceAdmissionKind.WorkspaceProbeBackoff or SoloAcceptanceAdmissionKind.UnresolvedObligationSelector =>
                ParallelAcceptanceHeld(admission.Candidate!, policy, admission.Reason!),
            SoloAcceptanceAdmissionKind.Fairness or SoloAcceptanceAdmissionKind.ResourceConflict =>
                ParallelAcceptanceHeld(admission.Candidate!, policy, admission.Reason!, ConductorHoldOwner.AcceptanceQueue),
            SoloAcceptanceAdmissionKind.Seniority or SoloAcceptanceAdmissionKind.RepairReservation =>
                ParallelAcceptanceHeld(goal, policy, admission.Reason!, ConductorHoldOwner.AcceptanceQueue),
            SoloAcceptanceAdmissionKind.Completed or SoloAcceptanceAdmissionKind.EngineCircuit =>
                ParallelAcceptanceHeld(goal, policy, admission.Reason!),
            SoloAcceptanceAdmissionKind.CandidateUnavailable when admission.Reason is not null =>
                ParallelAcceptanceHeld(goal, policy, admission.Reason),
            SoloAcceptanceAdmissionKind.CandidateUnavailable => null,
            _ => throw new InvalidOperationException($"Cannot hold solo admission {admission.Kind}.")
        };
        if (admission.ProgressLine is not null)
        {
            RecordParallelAcceptanceProgress(admission.ProgressLine, changedGoalLines);
        }
        return result is null ? null : new ParallelLandingOutcome(result, null);
    }

    private Goal? SelectInteractionOnlyPriorityGoal(
        ParallelAcceptanceBatchState state, IReadOnlySet<string> interactionOnlyGoalIds,
        AgentOrchestratorKernel kernel, ConductorDriver driver,
        ConductorAutonomyPolicy policy, int tick, List<string> changedGoalLines, Func<bool> suppressNewAcceptanceAdmission)
    {
        if (suppressNewAcceptanceAdmission() || !(driver.MergeTrainsEnabled || driver.AcceptanceCohortsEnabled)) return null;
        foreach (var goal in state.OrderedEligible)
        {
            if (!interactionOnlyGoalIds.Contains(goal.Id.Value) || state.Results.ContainsKey(goal.Id.Value)) continue;
            try
            {
                var admission = EvaluateSoloAcceptanceAdmissibility(kernel, driver, goal, policy,
                    state.AcceptanceCensus, state.ConfiguredAcceptanceWidth, state.ActiveAttemptSlotIndexes,
                    state.ActiveCandidates, state.LiveAttemptGoalIds, state.OldestWaiterObservation,
                    oldestServedThisTick: false, tick);
                if (admission.Kind != SoloAcceptanceAdmissionKind.Admissible) continue;
            }
            catch (Exception)
            {
                continue;
            }
            RecordParallelAcceptanceProgress(
                $"ADMISSION tick={tick} result=deferred reason=interaction-only-priority goal={goal.Id.Value[..8]}", changedGoalLines);
            return goal;
        }
        return null;
    }

    private Goal? SelectTransientRetryPriorityGoal(
        AgentOrchestratorKernel kernel, ConductorDriver driver, IReadOnlyList<Goal> eligible,
        ConductorAutonomyPolicy policy, LiveAcceptanceCensus census, int configuredWidth,
        IReadOnlySet<int> activeSlots, IReadOnlyList<ConductorParallelAcceptanceCandidate> activeCandidates,
        IReadOnlySet<string> liveGoalIds, ParallelAcceptanceOldestWaiterObservation oldestObservation,
        Dictionary<string, ParallelLandingOutcome> results, int tick, List<string> changedGoalLines)
    {
        foreach (var goal in eligible)
        {
            if (goal.Status != GoalStatus.Verifying || results.ContainsKey(goal.Id.Value)) continue;
            // Candidate/head/probe faults retain the existing solo hold or escalation path.
            SoloAcceptanceAdmission admission;
            int count;
            try
            {
                admission = EvaluateSoloAcceptanceAdmissibility(kernel, driver, goal, policy,
                    census, configuredWidth, activeSlots, activeCandidates, liveGoalIds,
                    oldestObservation, oldestServedThisTick: false, tick);
                if (admission.Kind != SoloAcceptanceAdmissionKind.Admissible) continue;
                count = driver.ParallelAcceptanceAttemptCoordinator.CountPendingTransientRetries(admission.Candidate!);
            }
            catch (Exception)
            {
                continue;
            }
            if (count < 1 || count >= ParallelAcceptanceTransientFailureCap) continue;
            RecordParallelAcceptanceProgress(
                $"ADMISSION tick={tick} result=deferred reason=transient-retry-priority goal={goal.Id.Value[..8]}",
                changedGoalLines);
            return goal;
        }
        return null;
    }
}
