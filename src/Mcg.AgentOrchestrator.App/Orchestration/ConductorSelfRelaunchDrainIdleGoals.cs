using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorSelfRelaunchDrainIdleGoals
{
    internal static bool Walk(
        IEnumerable<Goal> scoped, AgentOrchestratorKernel kernel, ConductorDriver driver,
        GoalProjectionCache projectionCache, int tick, TerminalGoalSweepResult? sweepResult, string relaunchGoalId,
        Func<bool> stopRequested, Action<Goal, GoalWalkPass> walkGoal, HashSet<TaskId> idleDrainWorkerTaskIds)
    {
        var selected = Select(scoped,
            goal => ConductorWorkingSet.IsLoopEligibleGoal(goal, driver, projectionCache),
            driver._groupedGateAttempts, driver.ParallelAcceptanceAttemptCoordinator, driver.FocusedEvidenceAttemptCoordinator);
        if (selected.Count == 0) return false;

        var pass = new GoalWalkPass(tick, sweepResult) { IsRelaunchDrain = true };
        var dispatches = new List<string>();
        using var planMemo = driver.BeginTestImpactPlanTick();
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
        ConductorGroupedGateAttemptCoordinator? groupedGates,
        ConductorParallelAcceptanceAttemptCoordinator parallelGates,
        ConductorParallelAcceptanceAttemptCoordinator focusedEvidence)
    {
        var candidates = scoped.Where(goal =>
            goal.Status != GoalStatus.Verified &&
            !GoalLiveDispatchPredicate.HasLiveDispatch(goal) &&
            PreReviewPlanningAttemptCoordinator.PrepareReviewer(
                goal, null, null, GoalLifecycleState.WorkspaceReady).Reviewer is not null &&
            isLoopEligible(goal) &&
            HasFinishedPreReviewEvidence(focusedEvidence.TryReadLatest(goal.Id.Value,
                ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind))).ToArray();
        if (candidates.Length == 0) return [];

        var ownLiveGateGoalIds = parallelGates.GetLiveAttemptGoalIds(candidates.Select(goal => goal.Id.Value))
            .ToHashSet(StringComparer.Ordinal);
        if (groupedGates is not null)
        {
            ownLiveGateGoalIds.UnionWith(groupedGates.ReadOpen().Where(groupedGates.ReservesCapacity)
                .SelectMany(attempt => attempt.Members.Select(member => member.GoalId)));
        }

        return GoalWalkOrder.Order(candidates.Where(goal => !ownLiveGateGoalIds.Contains(goal.Id.Value)).ToArray());
    }

    private static bool HasFinishedPreReviewEvidence(ConductorParallelAcceptanceAttempt? attempt) =>
        attempt is { Kind: ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind, ReconciledAt: null } &&
        attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Reconciled &&
        (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running ||
            ConductorParallelAcceptanceAttemptCoordinator.HasUnreconciledTerminalArtifact(attempt) ||
            File.Exists(attempt.ExitCodePath));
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

    internal bool TryApplyProgressiveReview(
        Goal goal, AgentOrchestratorKernel kernel, ConductorDriver driver, ConductorAutonomyPolicy policy,
        TimeSpan? watchInterval, ProgressiveReviewGlanceCoordinator? glances, ProgressiveReviewSteeringCoordinator? steering,
        GoalProjectionCache projectionCache, Action<string> finishGoalWalk, out ConductorAdvanceResult? result)
    {
        result = null;
        if (IsRelaunchDrain) return false;

        if (glances is not null && watchInterval is not null)
        {
            var glanceResult = ConductorTickStepLedger.Measure("walk-running-glance", () => glances.Observe(
                kernel,
                [goal],
                GlanceDurationStats,
                LiveChangesFor));
            foreach (var line in glanceResult.ProgressLines)
            {
                ConductorBatchLoop.EmitProgress(line, Lines);
            }

            if (glanceResult.MutatedTaskState)
            {
                ChangedGoalIds.Add(goal.Id);
            }
        }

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
