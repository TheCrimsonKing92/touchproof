using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    private readonly PreLandingMergeConflictEscalationLedger _preLandingMergeConflictLedger = new();
    private readonly DeclaredTestInventoryRevisionStore _declaredInventoryStore = new();
    private ProjectedSoloAcceptanceHolds _projectedSoloHolds = new([]);
    internal SoloRepairPassedPairReservation PassedPairReservation { get; init; } = new();
    internal SoloRepairAdmissionPriority RepairPriority { get; init; } = new();
    private ParallelAcceptanceBatchState BeginParallelAcceptanceBatch(
        IReadOnlyList<Goal> eligible,
        AgentOrchestratorKernel kernel,
        ConductorDriver driver,
        ConductorAutonomyPolicy policy,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        int configuredAcceptanceWidth,
        int tick,
        List<string> changedGoalLines)
    {
        var state = new ParallelAcceptanceBatchState
        {
            ConfiguredAcceptanceWidth = configuredAcceptanceWidth,
            Results = new(StringComparer.Ordinal)
        };
        state.OrderedEligible = OrderParallelAcceptanceEligibleGoals(eligible
            .Where(goal => ParallelAcceptanceLifecycleEligibility.IsParallelAcceptanceInputEligible(
                goal, driver, kernel, completedGoals, escalatedGoals)).ToArray());
        BypassSeniority.BeginTick(state.OrderedEligible, tick, changedGoalLines);
        var activeReservations = BuildActiveParallelAcceptanceReservations(
            driver.ParallelAcceptanceAttemptCoordinator,
            kernel.Goals.ToArray());
        if (activeReservations.Failure is { } capacityFailure)
        {
            BypassSeniority.ExpireIfDue(BypassSeniority.GoalId, tick, changedGoalLines);
            PassedPairReservation.ObserveBlockedTick(driver, state.OrderedEligible, tick, changedGoalLines);
            var reason =
                $"acceptance capacity state unavailable; retry on next conduct tick: {SanitizeReason(capacityFailure.Message)}";
            foreach (var goal in state.OrderedEligible)
            {
                state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                    TrainEjectionReport.DescribeWaitingResult(driver, goal.Id, ParallelAcceptanceHeld(goal, policy, reason)),
                    null);
            }

            RecordParallelAcceptanceProgress(
                $"ADMISSION tick={tick} result=held reason=acceptance-capacity-state-unavailable detail={SanitizeReason(capacityFailure.Message)}",
                changedGoalLines);
            state.CapacityStateUnavailable = true;
            return state;
        }

        state.LiveAttempts = activeReservations.Attempts.ToList();
        state.ActiveCandidates = activeReservations.Candidates;
        state.ActiveAttemptIds = activeReservations.AttemptIds;
        state.ActiveAttemptSlotIndexes = activeReservations.StableSlotIndexes;
        return state;
    }

    private void ReconcileParallelAcceptanceAttempts(
        ParallelAcceptanceBatchState state,
        IReadOnlyList<Goal> scopedGoals,
        AgentOrchestratorKernel kernel,
        ConductorDriver driver,
        ConductorAutonomyPolicy policy,
        int tick,
        List<string> changedGoalLines,
        HashSet<GoalId> changedGoalIds,
        bool reconcileOnly = false)
    {
        // Reconcile parked attempts without adding them to OrderedEligible or starting new work.
        var goalsToReconcile = reconcileOnly ? scopedGoals : state.OrderedEligible.Concat(scopedGoals.Where(goal =>
                     goal.IsExplicitlyParked &&
                     driver.ParallelAcceptanceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value]).Count > 0))
                     .DistinctBy(goal => goal.Id);
        foreach (var goal in goalsToReconcile)
        {
            try
            {
            var sameGoalAttempts = driver.ParallelAcceptanceAttemptCoordinator.GetUnreconciledAttempts([goal.Id.Value]);
            if (sameGoalAttempts.Count == 0)
            {
                if (!reconcileOnly) BypassSeniority.ReplayPassedSoloReceipt(goal, driver, policy, () => _acceptanceEngineCircuit?.Read(),
                    state.Results, changedGoalIds, tick, changedGoalLines, RecordParallelAcceptanceProgress);
                continue;
            }

            var (running, retainedTerminal) = ParallelAcceptanceAttemptReconciliation.ObserveAndReconcileSiblings(
                driver.ParallelAcceptanceAttemptCoordinator, goal, sameGoalAttempts);

            if (running.Length > 0)
            {
                state.Results[goal.Id.Value] = ReserveRunningParallelAcceptanceAttempts(
                    kernel,
                    driver,
                    goal,
                    policy,
                    tick,
                    running,
                    changedGoalLines,
                    changedGoalIds);
                continue;
            }

            var verificationGate = kernel.BuildVerificationGate(goal.Id);
            if (!verificationGate.IsSatisfied)
            {
                var blockingReasons = string.Join(
                    ',',
                    verificationGate.Tasks
                        .Where(task => task.GateStatus != VerificationGateStatus.Passed)
                        .Select(task => $"{task.Role}:{task.Reason}"));
                var reason = BoundSingleLine(
                    $"inconsistent {goal.Status} state: authoritative task verification gate unsatisfied ({blockingReasons}); " +
                    "apply verify-manual or retry before acceptance");
                var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                    new(ParallelLandingAcceptanceEscalationCause.VerificationGateAdmission, null, AdmissionPath: "reconciliation"),
                    reason).ToRecord();
                state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                    EscalateParallelAcceptanceSafely(driver, goal, policy, reason, decision),
                    null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=escalated reason=authoritative-verification-gate-unsatisfied goal={goal.Id.Value[..8]} detail={SanitizeReason(reason)}",
                    changedGoalLines);
                continue;
            }

            var engineHealth = _acceptanceEngineCircuit?.Read();
            if (IsAcceptanceEngineCircuitHoldRequired(goal.Status, engineHealth))
            {
                state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                    ParallelAcceptanceHeld(
                        goal,
                        policy,
                        BuildAcceptanceEngineHoldReason(engineHealth!)),
                    null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=held reason=acceptance-engine-circuit goal={goal.Id.Value[..8]} health={engineHealth.Health}",
                    changedGoalLines);
                continue;
            }

            if (retainedTerminal is null)
            {
                continue;
            }

            ConductorAcceptanceLeaseReceipts.Replay(driver, retainedTerminal.Attempt, changedGoalLines);
            if (retainedTerminal.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed)
            {
                var run = retainedTerminal.Run ?? ConductorParallelAcceptanceRunResult.Fault(
                    ConductorParallelAcceptanceCandidate.Create(
                        goal,
                        retainedTerminal.Attempt.SlotIndex,
                        retainedTerminal.Attempt.ScopePaths ?? [],
                        retainedTerminal.Attempt.BranchHeadSha,
                        retainedTerminal.Attempt.MainHeadSha),
                    new InvalidOperationException("Completed acceptance attempt had no run result."));
                ReconcileParallelAcceptanceTerminalState(kernel, goal, run, retainedTerminal.Attempt);
                if (reconcileOnly)
                {
                    // The finished gate owns its result. Landing or re-gating would require
                    // a new acceptance lease, so retain the settled receipt for normal replay.
                    driver.ParallelAcceptanceAttemptCoordinator.MarkReconciled(retainedTerminal.Attempt);
                }
                else
                {
                    var result = CompleteParallelAcceptanceRun(
                        driver,
                        policy,
                        run,
                        retainedTerminal.Attempt,
                        out var evidenceMutationLeaseHeld);
                    MarkParallelAcceptanceReconciledUnlessLeaseHeld(
                        driver,
                        run,
                        evidenceMutationLeaseHeld,
                        retainedTerminal.Attempt);
                    state.Results[goal.Id.Value] = new ParallelLandingOutcome(result, retainedTerminal.Attempt.SlotIndex);
                }
                changedGoalIds.Add(goal.Id);
                RecordParallelAcceptanceProgress(
                    AcceptanceLifecycleEventFormatter.Format(goal.Id.Value[..8], retainedTerminal.Attempt.SlotIndex, AcceptanceRunDisposition(run), retainedTerminal.Attempt.AttemptId, tick),
                    changedGoalLines);
                continue;
            }

            ReconcileParallelAcceptanceTerminalState(kernel, goal, retainedTerminal.Attempt);
            state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                ParallelAcceptanceTerminal(
                    driver,
                    ConductorParallelAcceptanceCandidate.Create(
                        goal,
                        retainedTerminal.Attempt.SlotIndex,
                        retainedTerminal.Attempt.ScopePaths ?? [],
                        retainedTerminal.Attempt.BranchHeadSha,
                        retainedTerminal.Attempt.MainHeadSha),
                    policy,
                    retainedTerminal.Attempt),
                retainedTerminal.Attempt.SlotIndex);
            driver.ParallelAcceptanceAttemptCoordinator.MarkReconciled(retainedTerminal.Attempt);
            changedGoalIds.Add(goal.Id);
            RecordParallelAcceptanceProgress(
                AcceptanceLifecycleEventFormatter.Format(goal.Id.Value[..8], retainedTerminal.Attempt.SlotIndex, AcceptanceAttemptOutcomeToken(retainedTerminal.Attempt.Outcome), retainedTerminal.Attempt.AttemptId, tick),
                changedGoalLines);
            }
            catch (AcceptanceArtifactWriterLeaseBusyException ex)
            {
                state.Results[goal.Id.Value] = new(ArtifactWriterBusyHeld(goal, policy, ex), SlotIndex: null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=deferred reason=acceptance-artifact-writer-busy goal={goal.Id.Value[..8]} detail={SanitizeReason(ex.Message)}",
                    changedGoalLines);
            }
            catch (Exception ex)
            {
                var reason = BoundSingleLine(
                    $"persisted parallel acceptance reconciliation fault isolated: {ex.GetType().Name}: {ex.Message}");
                var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                    new(ParallelLandingAcceptanceEscalationCause.PersistedReconciliationFault, null, FaultType: ex.GetType().Name),
                    reason).ToRecord();
                state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                    EscalateParallelAcceptanceSafely(driver, goal, policy, reason, decision),
                    null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=escalated reason=persisted-acceptance-reconciliation-fault goal={goal.Id.Value[..8]} detail={SanitizeReason(reason)}",
                    changedGoalLines);
            }
        }
    }

    private void PrepareGroupedAcceptanceAdmission(ParallelAcceptanceBatchState state,
        IReadOnlyList<Goal> eligible, IReadOnlyList<Goal> scopedGoals,
        IReadOnlySet<GoalId> verifiedGoalIdsAtTickStart, IReadOnlySet<GoalId> preWalkIntentChangedGoalIds,
        AgentOrchestratorKernel kernel, ConductorDriver driver, ConductorAutonomyPolicy policy,
        HashSet<string> completedGoals, HashSet<string> escalatedGoals, int tick, List<string> changedGoalLines,
        HashSet<GoalId> changedGoalIds, Func<bool> suppressNewAcceptanceAdmission, bool drainAdmissionOnly)
    {
        var heldGoal = PassedPairReservation.FindHeldGoal(state.OrderedEligible);
        var seat = PassedPairReservation.BeginGroupedPass(driver.MergeTrainsEnabled, tick, changedGoalLines);
        seat?.Check(state.OrderedEligible, "not-grouped-eligible");
        if (!drainAdmissionOnly)
        {
            state.OrderedEligible = PassedAcceptanceReceiptReplay.ExcludeRefusedCarryHolds(state.OrderedEligible, state.Results);
            seat?.Check(state.OrderedEligible, "refused-carry-hold");
            state.OrderedEligible = ConductorTickStepLedger.Measure("prep-train-reconcile", () => MergeTrainAttributedFailureReconciliation.PrepareAdmission(driver, state.OrderedEligible, policy, changedGoalIds, changedGoalLines));
        }
        var speculativeCandidates = ConductorTickStepLedger.Measure("prep-projection", () => GroupedAdmissionCandidateProjection.ProjectAll(
            driver.ProjectionCache.Retain(eligible, state.OrderedEligible), driver, policy, kernel, tick, line => RecordParallelAcceptanceProgress(line, changedGoalLines), scopedGoals.Where(goal => preWalkIntentChangedGoalIds.Contains(goal.Id)), CurrentConductEventLogWriter.Value?.ApprovalHolds));
        _projectedSoloHolds = new(speculativeCandidates);
        seat?.Check(state.OrderedEligible, "prep-train-reconcile");
        state.OrderedEligible = AdmissionFactsPendingAdmission.Apply(state.OrderedEligible, speculativeCandidates, state.Results, policy, tick, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        seat?.Check(state.OrderedEligible, "admission-facts-pending");
        var passes = PassedReceiptMemberAdmissionGuard.ReadCurrent(driver.MergeTrainReceiptStore, speculativeCandidates,
            tick, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        state.ActiveCohortCapacity = passes.Capacity(driver, out var registered);
        state.AcceptanceCensus = ConductorTickStepLedger.Measure("prep-census", () => CaptureLiveAcceptanceCensus(
            state.LiveAttempts, state.ActiveAttemptIds, state.ActiveCohortCapacity, tick,
            changedGoalLines, blockAdmissionOnFailure: true, _mainFullVerification?.ActiveRunId));
        ConductorTickStepLedger.Measure("prep-plan-receipt", () => EmitSpeculativeCohortPlanReceipt(scopedGoals, verifiedGoalIdsAtTickStart,
            preWalkIntentChangedGoalIds, eligible, state.OrderedEligible, speculativeCandidates,
            state.LiveAttempts, state.ActiveCohortCapacity, state.AcceptanceCensus, driver, policy,
            completedGoals, escalatedGoals, kernel, tick));
        state.LiveAttemptGoalIds = state.LiveAttempts.Select(attempt => attempt.GoalId).ToHashSet(StringComparer.Ordinal);
        var (activeCohortMemberGoalIds, landingExclusions) = ConductorTickStepLedger.Measure("prep-cohort-members", () =>
            LiveAcceptanceOccupantListing.LandingExclusions(driver, tick, line => EmitProgress(line), registered, state.ActiveCohortCapacity));
        state.CohortEligible = PassedReceiptMemberAdmissionGuard.LandingGoals(state.OrderedEligible, state.LiveAttemptGoalIds, landingExclusions);
        seat?.Check(state.CohortEligible, "prep-cohort-members");
        state.ProductionCandidates = ConductorTickStepLedger.Measure("prep-obligation-filter", () => GroupedAdmissionCandidateFilter.Filter(ExcludeGroupedAcceptanceCandidatesWithNonAcceptanceObligations(
            speculativeCandidates, state.CohortEligible, state.LiveAttemptGoalIds, landingExclusions), kernel.Goals, landingExclusions));
        seat?.CheckCandidates(state.ProductionCandidates, "prep-obligation-filter");
        if (!drainAdmissionOnly)
            state.CohortEligible = ConductorTickStepLedger.Measure("prep-merge-conflict", () =>
                _preLandingMergeConflictLedger.EscalateExcludedGoals(state.CohortEligible, speculativeCandidates,
                    driver, policy, state.Results, tick, changedGoalLines.Add));
        seat?.Check(state.CohortEligible, "prep-merge-conflict");
        (state.CohortEligible, state.ProductionCandidates) = ConductorTickStepLedger.Measure("prep-train-receipts", () =>
            PassedMergeTrainReceiptAdmission.Apply(driver, policy, state.CohortEligible, state.ProductionCandidates,
                scopedGoals, state.Results, tick, changedGoalLines, _passedMergeTrainReceiptHolds,
                _reportedStaleMergeTrainReceiptIds, line => EmitProgress(line), RecordParallelAcceptanceProgress,
                (goal, reason) => ParallelAcceptanceHeld(goal, policy, reason, ConductorHoldOwner.AcceptanceQueue),
                kernel, BypassSeniority.BlockingSeniorThisTick, drainAdmissionOnly));
        seat?.Check(state.CohortEligible, "prep-train-receipts");
        seat?.CheckCandidates(state.ProductionCandidates, "prep-train-receipts");
        (state.CohortEligible, state.ProductionCandidates) = BypassSeniority.ExcludeBoundMembers(
            state.CohortEligible, state.ProductionCandidates, activeCohortMemberGoalIds, driver, policy, state.Results, tick, changedGoalLines);
        seat?.Check(state.CohortEligible, "passed-receipt-member-guard");
        var trainAdmission = DecideLiveAcceptanceAdmission(state.AcceptanceCensus, state.ConfiguredAcceptanceWidth);
        state.OrderedEligible = PassedAcceptanceReceiptReplay.ExcludeRefusedCarryHolds(state.OrderedEligible, state.Results);
        state.OldestWaiterObservation = ObserveOldestWaiterForAdmission(state, driver, suppressNewAcceptanceAdmission(), tick, changedGoalLines);
        var selectorInventory = new GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass(
            _declaredInventoryStore, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        PassedPairReservation.Observe(driver, heldGoal, state.OrderedEligible,
            suppressNewAcceptanceAdmission() ? null : EvaluateReservationCandidate, tick, changedGoalLines);
        state.TransientRetryPriorityGoal = PassedPairReservation.GoalId is null && !suppressNewAcceptanceAdmission() &&
            driver.MergeTrainsEnabled
            ? ConductorTickStepLedger.Measure("prep-retry-priority", () => SelectTransientRetryPriorityGoal(kernel, driver, state.CohortEligible, policy,
                state.AcceptanceCensus, state.ConfiguredAcceptanceWidth, state.ActiveAttemptSlotIndexes,
                state.ActiveCandidates, state.LiveAttemptGoalIds, state.OldestWaiterObservation, state.Results, tick, changedGoalLines))
            : null;
        var workspaceProbeBackoffGoalIds = ConductorTickStepLedger.Measure("prep-probe-backoff", () => speculativeCandidates
            .Where(candidate => candidate.ProjectionResult is GateReadyCandidateProjectionResult.Ready ready &&
            driver.ParallelAcceptanceAttemptCoordinator.TryReadWorkspaceProbeBackoff(ConductorParallelAcceptanceCandidate.Create(
                kernel.GetGoal(candidate.GoalId), 0, ready.Projection.LandingPaths, ready.Projection.BranchRevision, ready.Projection.MainRevision), out _))
            .Select(candidate => candidate.GoalId.Value).ToHashSet(StringComparer.Ordinal));
        state.CohortEligible = MergeTrainOldestWaiterPassBound.For(this)
            .ApplyProbeBackoff(state.CohortEligible, workspaceProbeBackoffGoalIds);
        state.ProductionCandidates = state.ProductionCandidates
            .Where(candidate => !workspaceProbeBackoffGoalIds.Contains(candidate.GoalId.Value)).ToArray();
        seat?.Check(state.CohortEligible, "prep-probe-backoff");
        if (PassedPairReservation.GoalId is not null || BypassSeniority.BlocksGroupedAdmissionThisTick)
            state.ProductionCandidates = []; // A grouped gather hold must not take a protected solo turn.
        var closure = SoloRepairPassedPairReservation.GroupedClosure(PassedPairReservation.GoalId, BypassSeniority.BlocksGroupedAdmissionThisTick,
            suppressNewAcceptanceAdmission, state.TransientRetryPriorityGoal, trainAdmission.IsAdmitted, driver.MergeTrainsEnabled,
            state.CohortEligible, goal => IsAcceptanceEngineCircuitHoldRequired(goal.Status, _acceptanceEngineCircuit?.Read()));
        state.GroupedAdmissionOpen = closure is null;
        seat?.Prepare(ref state.ProductionCandidates, closure);
        SoloAcceptanceAdmission? EvaluateReservationCandidate(Goal goal)
        {
            if (state.Results.ContainsKey(goal.Id.Value) || state.LiveAttemptGoalIds.Contains(goal.Id.Value) ||
                activeCohortMemberGoalIds.Contains(goal.Id.Value))
                return null;
            // Test gate-independent checks with a hypothetical slot and the real active resources.
            return EvaluateSoloAcceptanceAdmissibility(kernel, driver, goal, policy, new([]),
                state.ConfiguredAcceptanceWidth, new HashSet<int>(), state.ActiveCandidates, state.LiveAttemptGoalIds,
                state.OldestWaiterObservation, oldestServedThisTick: true, tick, selectorInventory);
        }
    }

    private void AdmitMergeTrain(ParallelAcceptanceBatchState state,
        ConductorDriver driver, AgentOrchestratorKernel kernel,
        ConductorAutonomyPolicy policy, int tick, List<string> changedGoalLines, bool drainAdmissionOnly)
    {
        if (!state.GroupedAdmissionOpen) return;
        var guard = PassedReceiptMemberAdmissionGuard.ReadCurrent(driver.MergeTrainReceiptStore,
            state.ProductionCandidates, tick, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        var (eligible, candidates) = guard.Filter(state.CohortEligible, state.ProductionCandidates, state.Results);
        var bound = MergeTrainOldestWaiterPassBound.For(this);
        void Progress(string line) => RecordParallelAcceptanceProgress(line, changedGoalLines);
        var trainSelection = PassedPairReservation.SelectTrain(bound, driver, eligible, candidates, state.LiveAttemptGoalIds,
            () => TrainIneligibleCriterionEvidenceGoalIds(eligible, GateObligationSelectorPreAdmissionClassifier.HeldGoalIds(
                kernel, eligible, candidates, _workspace, Progress, _declaredInventoryStore)), tick, Progress);
        if (trainSelection is null) return;
        if (bound.AllowsTrain(state.OldestWaiterObservation.Waiter, trainSelection.Members.Select(member => member.GoalId).ToArray(),
                state.OldestWaiterObservation.Waiter is { } waiter && state.Results.ContainsKey(waiter.Id.Value),
                eligible.Any(goal => goal.Id == state.OldestWaiterObservation.Waiter?.Id), state.AcceptanceCensus,
                (goal, census) => EvaluateSoloAcceptanceAdmissibility(kernel, driver, goal, policy, census, state.ConfiguredAcceptanceWidth,
                    state.ActiveAttemptSlotIndexes, state.ActiveCandidates, state.LiveAttemptGoalIds, state.OldestWaiterObservation, false, tick),
                tick, Progress))
        {
            MergeTrainFormationLeftOut.Record(trainSelection, bound.FormationGoals(state.CohortEligible), bound.LastLeftOut, tick, Progress);
            var trainRun = driver.RunMergeTrain(trainSelection, eligible, policy, runGateInBackground: true, gateOnly: drainAdmissionOnly);
            state.GroupedAdmissionOpen = trainRun.MemberResults.Count > 0;
            PassedPairReservation.CurrentSeat?.Resolve(state.GroupedAdmissionOpen ? null : "train-run-no-members");
            PassedMergeTrainReceiptAdmission.RecordMergeTrainResult(
                trainSelection, eligible, policy, trainRun,
                (goal, autonomy) => driver.TryHoldRepeatSoloAcceptance(goal, autonomy, bindingOnly: true),
                state.Results, tick, changedGoalLines, RecordParallelAcceptanceProgress);
            state.OrderedEligible = PassedAcceptanceReceiptReplay.ExcludeRefusedCarryHolds(state.OrderedEligible, state.Results);
            if (state.OldestWaiterObservation.Waiter is { } oldest && !state.OrderedEligible.Contains(oldest))
                state.OldestWaiterObservation = ObserveCurrentOldestWaiter(state, driver);
            state.ActiveCohortCapacity = guard.Capacity(driver, out _);
            state.AcceptanceCensus = CaptureLiveAcceptanceCensus(
                state.LiveAttempts, state.ActiveAttemptIds, state.ActiveCohortCapacity, tick, changedGoalLines,
                blockAdmissionOnFailure: true, _mainFullVerification?.ActiveRunId);
            (state.CohortEligible, state.ProductionCandidates) = PassedMergeTrainReceiptAdmission.ExcludeResults(
                state.CohortEligible, state.ProductionCandidates, state.Results);
        }
        else
            PassedPairReservation.CurrentSeat?.Resolve("oldest-waiter-solo-admissible");
    }

    private void AdmitPairCohort(ParallelAcceptanceBatchState state, AgentOrchestratorKernel kernel,
        ConductorDriver driver, ConductorAutonomyPolicy policy, int tick, List<string> changedGoalLines,
        Func<bool> suppressNewAcceptanceAdmission, bool drainAdmissionOnly)
    {
        var cohortAdmission = DecideLiveAcceptanceAdmission(state.AcceptanceCensus, state.ConfiguredAcceptanceWidth);
        if (PairTrainAdmission.CanAdmitTrain(state.GroupedAdmissionOpen, suppressNewAcceptanceAdmission(), cohortAdmission.IsAdmitted))
            AdmitMergeTrain(state, driver, kernel, policy, tick, changedGoalLines, drainAdmissionOnly);
        else
            PassedPairReservation.CurrentSeat?.ResolveClosed(state.GroupedAdmissionOpen, suppressNewAcceptanceAdmission());
    }

    internal static void HoldCohortMembers(IReadOnlyList<Goal> orderedEligible, IDictionary<string, ParallelLandingOutcome> results,
        ConductorDriver driver, ConductorAutonomyPolicy policy, int tick, List<string> changedGoalLines) =>
        ConductorAcceptanceCapacity.HoldCohortMembers(orderedEligible, results, driver, policy, tick, changedGoalLines.Add);

    private void AdmitSoloAcceptance(
        ParallelAcceptanceBatchState state, AgentOrchestratorKernel kernel,
        ConductorDriver driver, ConductorAutonomyPolicy policy, int tick,
        List<string> changedGoalLines, HashSet<GoalId> changedGoalIds,
        Func<bool> suppressNewAcceptanceAdmission,
        bool drainAdmissionOnly)
    {
        if (suppressNewAcceptanceAdmission())
        {
            PassedPairReservation.FinishTick(tick, changedGoalLines);
            return;
        }
        var queued = !drainAdmissionOnly && !DecideLiveAcceptanceAdmission(state.AcceptanceCensus, state.ConfiguredAcceptanceWidth).IsAdmitted
            ? driver.ObserveDueSoloRepairWaits(policy, acceptanceWidthFull: true,
                eligibleGoalIds: state.OrderedEligible.Select(goal => goal.Id).ToHashSet()) : null;
        var reservation = PassedPairReservation.BeginSoloAdmission(driver, kernel, state.ConfiguredAcceptanceWidth, tick, changedGoalLines);
        var oldestWaiter = state.OldestWaiterObservation.Waiter;
        var oldestServedThisTick = false;
        var selectorInventory = new GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass(
            _declaredInventoryStore, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        var order = RepairPriority.ForWalk(state.OrderedEligible, _workspace, state.LiveAttemptGoalIds, state.TransientRetryPriorityGoal?.Id,
            tick, kernel.Goals, PassedPairReservation.GoalId, BypassSeniority.GoalId, line => RecordParallelAcceptanceProgress(line, changedGoalLines));
        foreach (var goal in BypassSeniority.Prioritize(reservation.Order(order)))
        {
            // An inline completion can schedule a relaunch before the next candidate.
            if (suppressNewAcceptanceAdmission()) break;
            try
            {
            if (queued is not null && queued.TryGetValue(goal.Id, out var owner))
            {
                state.Results.TryAdd(goal.Id.Value, new(ParallelAcceptanceHeld(goal, policy,
                    "Waiting for a focused Solo repair check permit.", owner), null));
                continue;
            }
            if (ResolveBeforeSoloAdmission(state, reservation, goal, driver, policy, tick, changedGoalLines, changedGoalIds, drainAdmissionOnly)) continue;
            var soloAdmission = ActivationAdmissionProbeScope.RecordSolo(goal.Id, EvaluateSoloAcceptanceAdmissibility(
                kernel, driver, goal, policy, state.AcceptanceCensus, state.ConfiguredAcceptanceWidth,
                state.ActiveAttemptSlotIndexes, state.ActiveCandidates, state.LiveAttemptGoalIds,
                state.OldestWaiterObservation, oldestServedThisTick || reservation.IsReserved(goal), tick, selectorInventory));
            if (soloAdmission.Kind != SoloAcceptanceAdmissionKind.Admissible)
            {
                if (soloAdmission.OldestRepairPending) BypassSeniority.RecordRepairPendingOldest(goal.Id);
                reservation.RevalidateUnavailableCandidate(goal, soloAdmission.Kind);
                if (soloAdmission.Kind == SoloAcceptanceAdmissionKind.Capacity) state.DeferredByAdmission++;
                if (drainAdmissionOnly && soloAdmission.Kind is (SoloAcceptanceAdmissionKind.VerificationGate or SoloAcceptanceAdmissionKind.SlotSettings))
                    continue;
                var hold = _projectedSoloHolds.HoldOrReconcile(goal, soloAdmission, driver, policy, changedGoalLines) ??
                    (reservation.IsReserved(goal) ? new(ParallelAcceptanceHeld(goal, policy, SoloRepairPassedPairReservation.CandidateUnavailableReason, ConductorHoldOwner.AcceptanceQueue), null) : null);
                if (hold is not null) state.Results[goal.Id.Value] = hold;
                continue;
            }
            var candidate = soloAdmission.Candidate!;
            if (reservation.GetCandidateHoldReason(candidate) is { } candidateHold)
            {
                state.Results[goal.Id.Value] = new(ParallelAcceptanceHeld(candidate, policy, candidateHold, ConductorHoldOwner.AcceptanceQueue), null);
                continue;
            }
            var stalledOldestBypass = soloAdmission.StalledOldestBypass;
            var documentationExclusionAdmission = ConductorDocumentationExclusionAdmission.Describe(candidate, state.ActiveCandidates, tick);
            if (drainAdmissionOnly && suppressNewAcceptanceAdmission()) break;
            var decision = driver.ParallelAcceptanceAttemptCoordinator.Evaluate(
                candidate, policy, driver.RunParallelLandingAcceptance);
            reservation.ConsumeIfAdmitted(goal, decision);
            // Terminal outcomes need the normal goal walk and its policy checkpoints.
            if (drainAdmissionOnly && decision.Attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
                continue;
            ConductorAcceptanceLeaseReceipts.Replay(driver, decision.Attempt, changedGoalLines);

            switch (decision.Kind)
            {
                case ConductorParallelAcceptanceAttemptDecisionKind.Started:
                    if (documentationExclusionAdmission is not null)
                    {
                        RecordParallelAcceptanceProgress(documentationExclusionAdmission, changedGoalLines);
                    }

                    if (decision.Attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
                    {
                        var terminalDecision = driver.ParallelAcceptanceAttemptCoordinator.Evaluate(
                            candidate,
                            policy,
                            driver.RunParallelLandingAcceptance);
                        ConductorAcceptanceLeaseReceipts.Replay(driver, terminalDecision.Attempt, changedGoalLines);
                        if (terminalDecision.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Completed)
                        {
                            var terminalRun = terminalDecision.Run ?? ConductorParallelAcceptanceRunResult.Fault(
                                candidate,
                                new InvalidOperationException("Completed acceptance attempt had no run result."));
                            reservation.ConsumeIfAdmitted(goal, terminalDecision);
                            ReconcileParallelAcceptanceTerminalState(kernel, goal, terminalRun, terminalDecision.Attempt);
                            var terminalResult = CompleteParallelAcceptanceRun(
                                driver,
                                policy,
                                terminalRun,
                                terminalDecision.Attempt,
                                out var terminalEvidenceMutationLeaseHeld);
                            MarkParallelAcceptanceReconciledUnlessLeaseHeld(
                                driver,
                                terminalRun,
                                terminalEvidenceMutationLeaseHeld,
                                terminalDecision.Attempt);
                            oldestServedThisTick |= goal.Id == oldestWaiter?.Id;
                            RecordParallelAcceptanceFairnessGrant(goal.Id.Value, oldestWaiter?.Id.Value);
                            RecordParallelAcceptanceFairnessAdmission(
                                goal,
                                oldestWaiter,
                                stalledOldestBypass,
                                tick,
                                changedGoalLines, admitted: terminalDecision.Run?.Acceptance is not null);
                            state.Results[candidate.Goal.Id.Value] = new ParallelLandingOutcome(terminalResult, candidate.SlotIndex);
                            RecordParallelAcceptanceProgress(
                                AcceptanceLifecycleEventFormatter.Format(candidate.GoalPrefix, candidate.SlotIndex, AcceptanceRunDisposition(terminalRun), terminalDecision.Attempt.AttemptId, tick),
                                changedGoalLines);
                            break;
                        }

                        ReconcileParallelAcceptanceTerminalState(kernel, goal, terminalDecision.Attempt);
                        state.Results[candidate.Goal.Id.Value] = new ParallelLandingOutcome(
                            ParallelAcceptanceTerminal(driver, candidate, policy, terminalDecision.Attempt),
                            candidate.SlotIndex);
                        driver.ParallelAcceptanceAttemptCoordinator.MarkReconciled(terminalDecision.Attempt);
                        RecordParallelAcceptanceProgress(
                            AcceptanceLifecycleEventFormatter.Format(candidate.GoalPrefix, candidate.SlotIndex, AcceptanceAttemptOutcomeToken(terminalDecision.Attempt.Outcome), terminalDecision.Attempt.AttemptId, tick),
                            changedGoalLines);
                        break;
                    }

                    RecordRunningAttempt(started: true);
                    break;
                case ConductorParallelAcceptanceAttemptDecisionKind.Running:
                    RecordRunningAttempt(started: false);
                    break;
                case ConductorParallelAcceptanceAttemptDecisionKind.Completed:
                    var run = decision.Run ?? ConductorParallelAcceptanceRunResult.Fault(
                        candidate,
                        new InvalidOperationException("Completed acceptance attempt had no run result."));
                    PassedAcceptanceReceiptReplay.ReconcileUnlessReused(kernel, goal, run, decision.Attempt);
                    var result = CompleteParallelAcceptanceRun(
                        driver,
                        policy,
                        run,
                        decision.Attempt,
                        out var evidenceMutationLeaseHeld);
                    MarkParallelAcceptanceReconciledUnlessLeaseHeld(
                        driver,
                        run,
                        evidenceMutationLeaseHeld,
                        decision.Attempt);
                    oldestServedThisTick |= goal.Id == oldestWaiter?.Id;
                    RecordParallelAcceptanceFairnessGrant(goal.Id.Value, oldestWaiter?.Id.Value);
                    RecordParallelAcceptanceFairnessAdmission(
                        goal,
                        oldestWaiter,
                        stalledOldestBypass,
                        tick,
                        changedGoalLines, admitted: decision.Run?.Acceptance is not null);
                    state.Results[candidate.Goal.Id.Value] = new ParallelLandingOutcome(result, candidate.SlotIndex);
                    RecordParallelAcceptanceProgress(
                        AcceptanceLifecycleEventFormatter.Format(candidate.GoalPrefix, candidate.SlotIndex, AcceptanceRunDisposition(run), decision.Attempt.AttemptId, tick),
                        changedGoalLines);
                    break;
                case ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun:
                    ReconcileParallelAcceptanceTerminalState(kernel, goal, decision.Attempt);
                    state.Results[candidate.Goal.Id.Value] = new ParallelLandingOutcome(
                        ParallelAcceptanceTerminal(driver, candidate, policy, decision.Attempt),
                        candidate.SlotIndex);
                    driver.ParallelAcceptanceAttemptCoordinator.MarkReconciled(decision.Attempt);
                    RecordParallelAcceptanceProgress(
                        AcceptanceLifecycleEventFormatter.Format(candidate.GoalPrefix, candidate.SlotIndex, AcceptanceAttemptOutcomeToken(decision.Attempt.Outcome), decision.Attempt.AttemptId, tick),
                        changedGoalLines);
                    break;
            }
            state.AcceptanceCensus = CaptureLiveAcceptanceCensus(
                state.LiveAttempts,
                state.ActiveAttemptIds,
                state.ActiveCohortCapacity,
                tick,
                changedGoalLines,
                blockAdmissionOnFailure: true, _mainFullVerification?.ActiveRunId);

            void RecordRunningAttempt(bool started)
            {
                if (MarkParallelAcceptanceStarted(kernel, candidate.Goal, decision.Attempt, tick))
                    changedGoalIds.Add(candidate.Goal.Id);
                ReserveParallelAcceptanceCandidate(candidate, decision.Attempt, state.LiveAttempts,
                    state.ActiveCandidates, state.ActiveAttemptIds, state.ActiveAttemptSlotIndexes);
                oldestServedThisTick |= goal.Id == oldestWaiter?.Id;
                RecordParallelAcceptanceFairnessGrant(goal.Id.Value, oldestWaiter?.Id.Value);
                RecordParallelAcceptanceFairnessAdmission(goal, oldestWaiter, stalledOldestBypass, tick, changedGoalLines, admitted: started || BypassSeniority.IsSenior(goal));
                var hold = started
                    ? ParallelAcceptanceHeld(candidate, policy, "acceptance verification running in background")
                    : ParallelAcceptanceHeld(candidate, policy, "acceptance verification still running in background", ConductorHoldOwner.BackgroundAttempt);
                state.Results[candidate.Goal.Id.Value] = new(hold, candidate.SlotIndex);
                RecordParallelAcceptanceProgress(AcceptanceLifecycleEventFormatter.Format(candidate.GoalPrefix,
                    candidate.SlotIndex, started ? "started" : "running", decision.Attempt.AttemptId, tick), changedGoalLines);
            }
            }
            catch (AcceptanceArtifactWriterLeaseBusyException ex)
            {
                state.Results[goal.Id.Value] = new(ArtifactWriterBusyHeld(goal, policy, ex), SlotIndex: null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=deferred reason=acceptance-artifact-writer-busy goal={goal.Id.Value[..8]} detail={SanitizeReason(ex.Message)}",
                    changedGoalLines);
            }
            catch (Exception ex)
            {
                var reason = BoundSingleLine(
                    $"parallel acceptance fault isolated before goal advance: {ex.GetType().Name}: {ex.Message}");
                if (drainAdmissionOnly)
                {
                    RecordParallelAcceptanceProgress(
                        $"ADMISSION tick={tick} result=deferred reason=parallel-acceptance-fault goal={goal.Id.Value[..8]} detail={SanitizeReason(reason)}",
                        changedGoalLines);
                    continue;
                }
                var escalationDecision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
                    new(ParallelLandingAcceptanceEscalationCause.PreAdvanceIsolatedFault, null, FaultType: ex.GetType().Name),
                    reason).ToRecord();
                state.Results[goal.Id.Value] = new ParallelLandingOutcome(
                    EscalateParallelAcceptanceSafely(driver, goal, policy, reason, escalationDecision),
                    null);
                RecordParallelAcceptanceProgress(
                    $"ADMISSION tick={tick} result=escalated reason=parallel-acceptance-fault goal={goal.Id.Value[..8]} detail={SanitizeReason(reason)}",
                    changedGoalLines);
            }
            finally
            {
                BypassSeniority.ExpireIfDue(goal.Id, tick, changedGoalLines);
                TrainEjectionReport.RefreshHold(driver, goal.Id, state.Results);
            }
        }
        PassedPairReservation.FinishTick(tick, changedGoalLines);
    }

    internal static ConductorAdvanceResult ArtifactWriterBusyHeld(
        Goal goal, ConductorAutonomyPolicy policy, AcceptanceArtifactWriterLeaseBusyException exception) =>
        ParallelAcceptanceHeld(goal, policy,
            $"acceptance artifact writer busy; retry on next conduct tick. {exception.Message}", ConductorHoldOwner.AcceptanceQueue);
}
