using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorSelfRelaunchDrainIdleGoals
{
    internal static bool Walk(
        IEnumerable<Goal> scoped, AgentOrchestratorKernel kernel, ConductorDriver driver,
        ConductorAutonomyPolicy policy, GoalProjectionCache projectionCache, int tick,
        TerminalGoalSweepResult? sweepResult, string relaunchGoalId,
        Func<bool> stopRequested, Action<Goal, GoalWalkPass> walkGoal, HashSet<TaskId> idleDrainWorkerTaskIds,
        IReadOnlyList<OperatorIntentRecord>? pendingIntents)
    {
        // A gate-only hold can skip intent servicing. Leave captured targets for the boundary.
        var pendingIntentGoalIds = pendingIntents?.Select(intent => intent.GoalId).ToHashSet(StringComparer.Ordinal);
        using var planMemo = driver.BeginTestImpactPlanTick();
        var selected = Select(scoped.Where(goal => pendingIntentGoalIds?.Contains(goal.Id.Value) != true),
            goal => ConductorWorkingSet.IsLoopEligibleGoal(goal, driver, projectionCache),
            driver, policy);
        if (selected.Count == 0) return false;

        var pass = new GoalWalkPass(tick, sweepResult) { IsRelaunchDrain = true };
        var dispatches = new List<string>();
        driver.BeginTick(kernel, tick, pass.ChangedGoalIds);
        foreach (var goal in selected)
        {
            if (stopRequested()) break;
            walkGoal(goal, pass);
            var current = kernel.Goals.FirstOrDefault(candidate => candidate.Id == goal.Id);
            if (current is null) continue;
            foreach (var task in current.Tasks)
            {
                if (task.LastProcess is not { IsRunning: true }) continue;
                idleDrainWorkerTaskIds.Add(task.Id);
                dispatches.Add($"{goal.Id.Value[..8]}:{task.RequiredRole.ToString().ToLowerInvariant()}");
            }
        }

        foreach (var line in pass.ChangedGoalLines)
            ConductorBatchLoop.EmitProgress(line, pass.Lines, pass.ProgressFields.GetValueOrDefault(line));
        if (dispatches.Count == 0) return false;

        ConductorBatchLoop.EmitProgress($"LOOP_RELAUNCH_IDLE_DISPATCH tick={tick} goal={relaunchGoalId} dispatched={string.Join(",", dispatches)}");
        return true;
    }

    internal static bool HasPreexistingDrainWorker(
        AgentOrchestratorKernel kernel, string? onlyGoalId, HashSet<TaskId> idleDrainWorkerTaskIds) =>
        idleDrainWorkerTaskIds.Count == 0 ||
        kernel.Goals.Any(goal => (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
            goal.Tasks.Any(task => !idleDrainWorkerTaskIds.Contains(task.Id) &&
                task.LastProcess is { IsRunning: true, WasGracefullyDetachedByConductor: false } process &&
                !File.Exists(process.ExitCodePath)));

    internal static IReadOnlyList<Goal> Select(
        IEnumerable<Goal> scoped,
        Func<Goal, bool> isLoopEligible,
        ConductorDriver driver,
        ConductorAutonomyPolicy policy)
    {
        // Use the same unfiltered latest attempt that the ordinary advance would evaluate.
        var candidates = scoped.Where(goal => CanFollowUp(goal) && isLoopEligible(goal))
            .Select(goal => (Goal: goal, Attempt: driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(goal.Id.Value)))
            .Where(candidate => HasFinishedPreReviewEvidence(candidate.Attempt)).ToArray();
        if (candidates.Length == 0) return [];

        var ownLiveGateGoalIds = driver.ParallelAcceptanceAttemptCoordinator.GetLiveAttemptGoalIds(
                candidates.Select(candidate => candidate.Goal.Id.Value))
            .ToHashSet(StringComparer.Ordinal);
        if (driver._groupedGateAttempts is { } groupedGates)
        {
            ownLiveGateGoalIds.UnionWith(groupedGates.ReadOpen().Where(groupedGates.ReservesCapacity)
                .SelectMany(attempt => attempt.Members.Select(member => member.GoalId)));
        }

        return GoalWalkOrder.Order(candidates
            .Where(candidate => !ownLiveGateGoalIds.Contains(candidate.Goal.Id.Value) &&
                MatchesCurrentPreReviewEvidence(candidate.Goal, driver, policy, candidate.Attempt!))
            .Select(candidate => candidate.Goal).ToArray());
    }

    internal static bool CanFollowUp(Goal goal) =>
        goal.Status != GoalStatus.Verified &&
        !GoalLiveDispatchPredicate.HasLiveDispatch(goal) &&
        PreReviewPlanningAttemptCoordinator.PrepareReviewer(
            goal, null, null, GoalLifecycleState.WorkspaceReady).Reviewer is not null;

    private static bool HasFinishedPreReviewEvidence(ConductorParallelAcceptanceAttempt? attempt) =>
        attempt is
        {
            Kind: ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind,
            ReconciledAt: null, SupersededBy: null, InvalidatedAt: null, RegateRequestedAt: null
        } &&
        attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Reconciled &&
        (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running ||
            ConductorParallelAcceptanceAttemptCoordinator.HasUnreconciledTerminalArtifact(attempt) ||
            File.Exists(attempt.ExitCodePath));

    internal static bool HasCurrentFinishedPreReviewEvidence(Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy)
    {
        var attempt = driver.FocusedEvidenceAttemptCoordinator.TryReadLatest(goal.Id.Value);
        return attempt is not null && HasFinishedPreReviewEvidence(attempt) &&
            MatchesCurrentPreReviewEvidence(goal, driver, policy, attempt);
    }

    private static bool MatchesCurrentPreReviewEvidence(
        Goal goal, ConductorDriver driver, ConductorAutonomyPolicy policy, ConductorParallelAcceptanceAttempt attempt)
    {
        var context = driver.GetPreReviewEvidenceContext(goal);
        var gateAttempts = driver.ParallelAcceptanceAttemptCoordinator;
        var (failingIdentities, laneClasses) = FailedGateFocusedClasses.ReadSets(
            goal, gateAttempts.TryReadLatest, driver.ExecutionDirectory);
        context = PreReviewEvidenceContextBuilder.WithFailedGateClasses(
            context, failingIdentities, laneClasses,
            laneAdditions => FailedGateLaneSerialCostGuard.Read(driver.ExecutionDirectory, goal.Id,
                driver._cohortWorkspace?.IntegrationBranch ?? TrunkBranchName.Default,
                gateAttempts.ProjectHomeDirectory, laneAdditions));
        if (context.MappingNeedsInput || context.NoApplicableTests || string.IsNullOrWhiteSpace(context.CandidateSha) ||
            string.IsNullOrWhiteSpace(context.FocusedRequest)) return false;

        var (candidate, request) = FocusedEvidenceAttemptDeadline.CreatePreReviewRequest(
            goal, context, policy, driver._getFindingEvidenceEngineSettings);
        return ConductorParallelAcceptanceAttemptCoordinator.MatchesPreReviewRequest(
            attempt, candidate, context.FocusedRequest, request);
    }
}

internal sealed partial class ConductorParallelAcceptanceAttemptCoordinator
{
    internal static bool MatchesPreReviewRequest(
        ConductorParallelAcceptanceAttempt attempt, ConductorParallelAcceptanceCandidate candidate,
        string focusedRequest, ConductorFocusedEvidenceRequestContext request) =>
        MatchesCandidate(attempt, candidate, PreReviewEvidenceDispatchKind, focusedRequest, request);
}

internal sealed class GoalWalkPass(int tick, TerminalGoalSweepResult? sweepResult)
{
    internal int Tick { get; } = tick;
    internal ConductorAcceptanceAdmissionHold? AdmissionHold { get; init; }
    internal TerminalGoalSweepResult? SweepResult { get; } = sweepResult;
    internal bool IsRelaunchDrain { get; init; }
    internal List<string> Lines { get; init; } = [];
    internal List<string> ChangedGoalLines { get; init; } = [];
    internal HashSet<GoalId> ChangedGoalIds { get; init; } = [];
    internal Dictionary<string, GoalProgressEventFields?> ProgressFields { get; init; } = [];
    internal IReadOnlyDictionary<string, ParallelLandingOutcome> ParallelLandingResults { get; init; } =
        new Dictionary<string, ParallelLandingOutcome>(StringComparer.Ordinal);
    internal IReadOnlySet<GoalId> IntentChangedGoalIds { get; init; } = new HashSet<GoalId>();
    internal IReadOnlySet<string> ActionableIntentGoalIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal IReadOnlyList<TaskDurationStatsRecord> GlanceDurationStats { get; set; } = [];
    internal List<GoalWalkTiming> Timings { get; } = [];
    internal HashSet<string> DispatchRecordWriteSkippedGoals { get; } = new(StringComparer.Ordinal);
    internal HashSet<GoalId> DispatchRecordWriteBoundGoalIds { get; } = [];
    internal int Advanced;
    internal int Held;
    internal int Escalated;
    internal int Retried;
    internal int Done;

    internal Dictionary<(string Worktree, string? BaseCommit), DispatchLiveChangeSnapshot> LiveChangeSnapshots { get; } = [];

    internal DispatchLiveChangeSnapshot LiveChangesFor(TaskSpec task)
    {
        var dispatch = task.LastDispatch!;
        var key = (dispatch.WorkingDirectory, dispatch.BaseCommit);
        if (!LiveChangeSnapshots.TryGetValue(key, out var snapshot))
        {
            snapshot = GoalChangesReader.BuildLiveDispatchSnapshot(
                dispatch.WorkingDirectory, dispatch.BaseCommit, displayLimit: 3);
            LiveChangeSnapshots[key] = snapshot;
        }

        return snapshot;
    }

    internal ConductorHeldVisitWakeProbe CreateHeldVisitWakeProbe(
        AgentOrchestratorKernel kernel, Goal goal, FocusedEvidenceDeadlineCaptureStep? deadlineCapture,
        Func<ProcessBatchExecutionResult?> refreshRunningDispatches, TimeSpan? watchInterval,
        ProgressiveReviewGlanceCoordinator? glances, ProgressiveReviewSteeringCoordinator? steering)
    {
        // Reused worker visits and full walks share a single glance observation per visit.
        var runningGlances = !IsRelaunchDrain && watchInterval is not null && glances is not null
            ? new Lazy<bool>(() => ObserveProgressiveReviewGlances(goal, kernel, glances))
            : null;
        return new(deadlineCapture, refreshRunningDispatches, ChangedGoalIds, runningGlances,
            watchInterval is not null && steering is not null ? () => steering.HasPendingIntent(goal) : null);
    }

    private bool ObserveProgressiveReviewGlances(
        Goal goal, AgentOrchestratorKernel kernel, ProgressiveReviewGlanceCoordinator glances)
    {
        var glanceResult = ConductorTickStepLedger.Measure("walk-running-glance", () => glances.Observe(
            kernel, [goal], GlanceDurationStats, LiveChangesFor));
        foreach (var line in glanceResult.ProgressLines)
        {
            ConductorBatchLoop.EmitProgress(line, Lines);
        }

        if (glanceResult.MutatedTaskState)
        {
            ChangedGoalIds.Add(goal.Id);
        }

        return glanceResult.MutatedTaskState;
    }

    internal bool TryApplyProgressiveReview(
        Goal goal, AgentOrchestratorKernel kernel, ConductorDriver driver, ConductorAutonomyPolicy policy,
        TimeSpan? watchInterval, ConductorHeldVisitWakeProbe wakeProbe, ProgressiveReviewSteeringCoordinator? steering,
        GoalProjectionCache projectionCache, Action<string> finishGoalWalk, out ConductorAdvanceResult? result)
    {
        result = null;
        if (IsRelaunchDrain) return false;

        _ = wakeProbe.RunningGlances?.Value;
        if (steering?.CanExecutePending(goal, driver, watchInterval) == true)
        {
            if (driver.EnvironmentGate?.Check(goal, policy, GoalLifecycleState.Running) is { } environmentHold)
            {
                result = environmentHold;
                return true;
            }

            var steerResult = steering.ExecutePending(kernel, goal, policy);
            foreach (var line in steerResult.ProgressLines)
            {
                ConductorBatchLoop.EmitProgress(line, Lines);
            }

            if (steerResult.MutatedTaskState)
            {
                ChangedGoalIds.Add(goal.Id);
                kernel.ClearGoalHold(goal.Id);
                Held++;
                ConductorTickStepLedger.Measure("walk-projection-invalidate", () => projectionCache.Invalidate(goal.Id));
                finishGoalWalk("progressive-review-steer");
                return true;
            }
        }

        return false;
    }
}
