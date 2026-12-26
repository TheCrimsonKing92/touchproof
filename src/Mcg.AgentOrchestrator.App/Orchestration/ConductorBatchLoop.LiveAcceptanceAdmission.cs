using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    internal sealed record LiveAcceptanceCensus(IReadOnlyList<string> Occupants, Exception? CaptureFailure = null)
    {
        internal IReadOnlyList<LiveAcceptanceOccupant> Entries { get; init; } = [];
        internal int OccupiedCount => Occupants.Count;

        internal LiveAcceptanceCensus WithoutMainVerification() => this with
        {
            Occupants = Occupants.Where(label => label != "main-full-verification").ToArray(),
            Entries = Entries.Where(entry => entry.Label != "main-full-verification").ToArray()
        };

        internal string Describe() => Occupants.Count == 0
            ? "live acceptance occupants none"
            : $"live acceptance occupants {string.Join(',', Occupants)}";
    }

    internal sealed record LiveAcceptanceAdmissionDecision(bool IsAdmitted, string Reason,
        ConductorHoldOwner Owner = ConductorHoldOwner.None);

    internal sealed record ActiveParallelAcceptanceReservations(
        IReadOnlyList<ConductorParallelAcceptanceAttempt> Attempts, List<ConductorParallelAcceptanceCandidate> Candidates,
        HashSet<string> AttemptIds, HashSet<int> StableSlotIndexes, Exception? Failure = null);

    internal static ActiveParallelAcceptanceReservations BuildActiveParallelAcceptanceReservations(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, IReadOnlyCollection<Goal> goals)
    {
        try
        {
            var liveAttempts = coordinator.GetAllCapacityReservingAttempts();
            var goalsById = goals.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
            var candidates = liveAttempts
                .Where(attempt => goalsById.ContainsKey(attempt.GoalId))
                .Select(attempt => ConductorParallelAcceptanceCandidate.Create(
                    goalsById[attempt.GoalId], attempt.SlotIndex, attempt.ScopePaths ?? [],
                    attempt.BranchHeadSha, attempt.MainHeadSha))
                .ToList();
            return new ActiveParallelAcceptanceReservations(
                liveAttempts,
                candidates,
                liveAttempts.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal),
                liveAttempts.Select(attempt => attempt.SlotIndex).ToHashSet());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RecordActivationAdmissionFailure();
            (coordinator.ReportAdmissionCensusFailure ?? EmitAdmissionCensusFailure)(ex);
            return new ActiveParallelAcceptanceReservations([], [], [], [], ex);
        }
    }

    private static void EmitAdmissionCensusFailure(Exception ex) => EmitProgress(FormatAdmissionCensusFailure(ex));
    private static string FormatAdmissionCensusFailure(Exception ex) =>
        $"LIVE_ACCEPTANCE_CENSUS_FAILED type={ex.GetType().FullName} message={SanitizeReason(ex.Message)}";

    internal static Action<Exception> CreateAdmissionCensusFailureReporter(
        Func<ConductorTickStepLedger?> currentTick, Action<string> emit)
    {
        ConductorTickStepLedger? lastFailedTick = null;
        return ex =>
        {
            var tick = currentTick();
            if (tick is null || !ReferenceEquals(Interlocked.Exchange(ref lastFailedTick, tick), tick))
                emit(FormatAdmissionCensusFailure(ex));
        };
    }

    internal static LiveAcceptanceCensus BuildLiveAcceptanceCensus(
        IReadOnlyList<ConductorParallelAcceptanceAttempt> activeAttempts, IReadOnlySet<string> activeAttemptIds,
        ConductorAcceptanceCapacitySnapshot activeCohorts,
        IReadOnlyList<GateLoadContextProbe.LiveGateOccupant> liveGates, string? mainVerificationRunId = null)
    {
        var entries = LiveAcceptanceOccupantListing.ListLiveAcceptanceOccupants(
            activeAttempts, activeAttemptIds, activeCohorts, liveGates, mainVerificationRunId);
        return new LiveAcceptanceCensus(entries.Select(entry => entry.Label).ToArray()) { Entries = entries };
    }

    internal static LiveAcceptanceAdmissionDecision DecideLiveAcceptanceAdmission(LiveAcceptanceCensus census, int width)
    {
        if (census.CaptureFailure is { } captureFailure)
            return new(false,
                $"live acceptance census unavailable: {SanitizeReason(captureFailure.Message)}; retry on next conduct tick");
        return census.OccupiedCount < width
            ? new(true, string.Empty)
            : new(false,
                $"acceptance width {width} reached; {census.Describe()}; retry on next conduct tick",
                ConductorHoldOwner.AcceptanceQueue);
    }

    internal static ConductorAdvanceResult AdmissionDeniedHeld(
        Goal goal, ConductorAutonomyPolicy policy, LiveAcceptanceAdmissionDecision decision) =>
        ParallelAcceptanceHeld(goal, policy, decision.Reason, decision.Owner);

    private static LiveAcceptanceCensus CaptureLiveAcceptanceCensus(
        IReadOnlyList<ConductorParallelAcceptanceAttempt> activeAttempts, IReadOnlySet<string> activeAttemptIds,
        ConductorAcceptanceCapacitySnapshot activeCohorts, int tick, List<string> changedGoalLines,
        bool blockAdmissionOnFailure, string? mainVerificationRunId = null)
    {
        try
        {
            var liveGates = GateLoadContextProbe.CaptureLiveGateOccupants();
            var census = BuildLiveAcceptanceCensus(activeAttempts, activeAttemptIds, activeCohorts, liveGates, mainVerificationRunId);
            var tally = ActivationAdmissionRemoteVerificationCensus.Evaluate(activeAttempts, liveGates, GateHeartbeatOwner.Current, DateTimeOffset.UtcNow);
            ActivationAdmissionAccumulator.Current.Value?.RecordCensus(census.OccupiedCount, tally);
            return census;
        }
        catch (Exception ex) when (ex is GateLoadContextProbe.LoadProbeUnavailableException or IOException or UnauthorizedAccessException)
        {
            RecordActivationAdmissionFailure();
            RecordParallelAcceptanceProgress(
                $"ADMISSION tick={tick} detail=live-census-unavailable error={SanitizeReason(ex.Message)}",
                changedGoalLines);
            var lifecycleCensus = BuildLiveAcceptanceCensus(activeAttempts, activeAttemptIds, activeCohorts, [], mainVerificationRunId);
            return blockAdmissionOnFailure
                ? lifecycleCensus with { CaptureFailure = ex }
                : lifecycleCensus;
        }
    }

    private bool CanAdmitIdleMainVerification(ConductorDriver driver, int width, int tick)
    {
        var attempts = driver.ParallelAcceptanceAttemptCoordinator.GetAllCapacityReservingAttempts();
        var ids = attempts.Select(attempt => attempt.AttemptId).ToHashSet(StringComparer.Ordinal);
        var census = CaptureLiveAcceptanceCensus(attempts, ids, driver.GetActiveAcceptanceCohortCapacity(),
            tick, [], blockAdmissionOnFailure: true);
        return DecideLiveAcceptanceAdmission(census, width).IsAdmitted;
    }

    private bool YieldIdleMainVerification(ParallelAcceptanceBatchState state, AgentOrchestratorKernel kernel,
        ConductorDriver driver, ConductorAutonomyPolicy policy, int tick, List<string> progress, HashSet<GoalId> changedGoalIds, Func<bool> suppressGoalAdmission, bool grouped)
    {
        if (_mainFullVerification is not { ActiveRunId: { } runId } verification) return false;
        var withoutMain = state.AcceptanceCensus.WithoutMainVerification();
        if (withoutMain.OccupiedCount == state.AcceptanceCensus.OccupiedCount ||
            !DecideLiveAcceptanceAdmission(withoutMain, state.ConfiguredAcceptanceWidth).IsAdmitted ||
            !verification.TryYield(grouped ? HasAdmissibleTrain : HasAdmissibleGoal)) return false;

        state.AcceptanceCensus = CaptureLiveAcceptanceCensus(state.LiveAttempts, state.ActiveAttemptIds,
            state.ActiveCohortCapacity, tick, progress, blockAdmissionOnFailure: true, runId).WithoutMainVerification();
        if (grouped) state.GroupedAdmissionOpen = true;
        return true;

        bool HasAdmissibleGoal()
        {
            var reservation = PassedPairReservation.BeginSoloAdmission(driver, kernel, state.ConfiguredAcceptanceWidth, tick, progress);
            var inventory = new GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass(_declaredInventoryStore, progress.Add);
            return IdleMainVerificationSoloProbe.HasAdmissibleGoal(BypassSeniority.Prioritize(reservation.Order(state.OrderedEligible)),
                driver, policy, tick, state.Results, line => RecordParallelAcceptanceProgress(line, progress), suppressGoalAdmission,
                goal => !state.LiveAttemptGoalIds.Contains(goal.Id.Value) && !state.Results.ContainsKey(goal.Id.Value) &&
                    Evaluate(goal, state.AcceptanceCensus, reservation.IsReserved(goal)).Kind == SoloAcceptanceAdmissionKind.Capacity,
                goal => ResolveBeforeSoloAdmission(state, reservation, goal, driver, policy, tick, progress, changedGoalIds, drainAdmissionOnly: false),
                goal => Evaluate(goal, withoutMain, reservation.IsReserved(goal), inventory) is { Kind: SoloAcceptanceAdmissionKind.Admissible, Candidate: { } candidate } &&
                    reservation.GetCandidateHoldReason(candidate) is null);
        }

        SoloAcceptanceAdmission Evaluate(Goal goal, LiveAcceptanceCensus census, bool reserved,
            GateObligationSelectorPreAdmissionClassifier.SoloInventoryPass? inventory = null) =>
            EvaluateSoloAcceptanceAdmissibility(kernel, driver, goal, policy, census, state.ConfiguredAcceptanceWidth,
                state.ActiveAttemptSlotIndexes, state.ActiveCandidates, state.LiveAttemptGoalIds, state.OldestWaiterObservation,
                reserved, tick, inventory);

        bool HasAdmissibleTrain()
        {
            if (DecideLiveAcceptanceAdmission(state.AcceptanceCensus, state.ConfiguredAcceptanceWidth).IsAdmitted ||
                PassedPairReservation.GoalId is not null || BypassSeniority.BlocksGroupedAdmissionThisTick || !driver.MergeTrainsEnabled ||
                state.CohortEligible.Length < ConductorMergeTrainSelector.MinimumMembers ||
                state.CohortEligible.Any(goal => IsAcceptanceEngineCircuitHoldRequired(goal.Status, _acceptanceEngineCircuit?.Read())) ||
                SelectTransientRetryPriorityGoal(kernel, driver, state.CohortEligible, policy, withoutMain, state.ConfiguredAcceptanceWidth,
                    state.ActiveAttemptSlotIndexes, state.ActiveCandidates, state.LiveAttemptGoalIds, state.OldestWaiterObservation,
                    state.Results, tick, []) is not null) return false;

            var selection = ConductorMergeTrainSelector.Select(state.ProductionCandidates, driver.ReadSuppressedGroupedPairs(),
                TrainIneligibleCriterionEvidenceGoalIds(state.CohortEligible,
                    GateObligationSelectorPreAdmissionClassifier.HeldGoalIds(kernel, state.CohortEligible, state.ProductionCandidates,
                        _workspace, progress.Add, _declaredInventoryStore)), driver.ReadTrainImplicatedMemberKeys());
            if (selection is null) return false;
            var members = selection.Members.Select(member => member.GoalId).ToArray();
            var waiter = state.OldestWaiterObservation.Waiter;
            return GoalSchedulingOrder.GroupKeepsHead(members.Select(id => id.Value), state.CohortEligible, state.LiveAttemptGoalIds) &&
                !MergeTrainOldestWaiterPassBound.ShouldDecline(waiter, members, waiter is not null && state.Results.ContainsKey(waiter.Id.Value),
                    state.CohortEligible.Any(goal => goal.Id == waiter?.Id), withoutMain, (goal, census) => Evaluate(goal, census, false));
        }
    }

    private void ConfigureAcceptanceOccupantSources(ConductorDriver driver, Func<int> acceptanceWidth)
    {
        var coordinator = driver.ParallelAcceptanceAttemptCoordinator;
        coordinator.ReportAdmissionCensusFailure =
            CreateAdmissionCensusFailureReporter(() => _stepLedger, line => EmitProgress(line));
        if (_mainFullVerification is { } scheduledVerification)
            coordinator.GetMainFullVerificationRunId = () => scheduledVerification.ActiveRunId;
        _steward?.UseAcceptanceOccupants(() =>
            (LiveAcceptanceOccupantListing.CaptureStewardAcceptanceOccupants(coordinator.GetAllCapacityReservingAttempts,
                driver.GetActiveAcceptanceCohortCapacity, coordinator.GetMainFullVerificationRunId), acceptanceWidth()),
            driver.GetAcceptanceSlotCount);
    }

    internal static string ShortIdentity(string value) => value.Length <= 8 ? value : value[..8];

    private static ParallelLandingOutcome ReserveRunningParallelAcceptanceAttempts(
        AgentOrchestratorKernel kernel, ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy, int tick,
        IReadOnlyList<ConductorParallelAcceptanceAttemptDecision> running,
        List<string> changedGoalLines, HashSet<GoalId> changedGoalIds)
    {
        var runningCandidates = running
            .Select(runningDecision => ConductorParallelAcceptanceCandidate.Create(
                goal, runningDecision.Attempt.SlotIndex, runningDecision.Attempt.ScopePaths ?? [],
                runningDecision.Attempt.BranchHeadSha, runningDecision.Attempt.MainHeadSha))
            .ToArray();
        foreach (var runningDecision in running)
            ConductorAcceptanceLeaseReceipts.Replay(driver, runningDecision.Attempt, changedGoalLines);

        var retainedRunning = running[0];
        var retainedCandidate = runningCandidates[0];
        if (MarkParallelAcceptanceStarted(kernel, goal, retainedRunning.Attempt, tick))
            changedGoalIds.Add(goal.Id);

        RecordParallelAcceptanceProgress(
            AcceptanceLifecycleEventFormatter.Format(retainedCandidate.GoalPrefix, retainedCandidate.SlotIndex,
                "running", retainedRunning.Attempt.AttemptId, tick),
            changedGoalLines);
        return new ParallelLandingOutcome(
            ParallelAcceptanceHeld(retainedCandidate, policy, "acceptance verification still running in background",
                ConductorHoldOwner.BackgroundAttempt),
            retainedCandidate.SlotIndex);
    }

    private static int SelectAvailableParallelAcceptanceSlot(IReadOnlySet<int> activeAttemptSlotIndexes, int acceptanceSlotCount)
    {
        for (var slot = 0; slot < acceptanceSlotCount; slot++)
        {
            if (!activeAttemptSlotIndexes.Contains(slot))
                return slot;
        }

        throw new InvalidOperationException("Acceptance capacity reported room but every stable slot is reserved.");
    }

    private static void ReserveParallelAcceptanceCandidate(
        ConductorParallelAcceptanceCandidate candidate, ConductorParallelAcceptanceAttempt attempt,
        List<ConductorParallelAcceptanceAttempt> activeAttempts,
        List<ConductorParallelAcceptanceCandidate> activeCandidates,
        HashSet<string> activeAttemptIds, HashSet<int> activeAttemptSlotIndexes)
    {
        if (!activeAttemptIds.Add(attempt.AttemptId)) return;

        activeAttempts.Add(attempt);
        activeCandidates.Add(candidate);
        activeAttemptSlotIndexes.Add(candidate.SlotIndex);
    }

    internal static ConductorParallelAcceptanceCandidate? TryBuildParallelAcceptanceCandidate(
        ConductorDriver driver, Goal goal, ConductorAutonomyPolicy policy, int slotIndex,
        out Exception? exception, out string? declineReason) =>
        SoloAcceptanceCandidatePreparation.TryBuild(driver, goal, policy, slotIndex, out exception, out declineReason);

    internal static IReadOnlyList<Goal> OrderParallelAcceptanceEligibleGoals(IReadOnlyList<Goal> eligible) => GoalSchedulingOrder.ForAcceptance(eligible);
}
