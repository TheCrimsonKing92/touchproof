using System.Globalization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBatchLoop
{
    internal const string RelaunchDrainCapEnvironmentVariable = "MCG_ORCHESTRATOR_RELAUNCH_DRAIN_CAP_MINUTES";
    internal static readonly TimeSpan DefaultRelaunchDrainCap = TimeSpan.FromMinutes(3);
    private readonly Func<ConductorSelfRelaunchRequest, IReadOnlyList<StateSchemaCompatibilityKind?>?>? _readPendingSchemaStepKinds;
    internal Func<string?, IReadOnlyList<TimeSpan>> ReadUpgradeDrainGateDurations { get; init; } = ConductorUpgradeDrainBound.ReadGateDurations;

    internal static TimeSpan ResolveRelaunchDrainCap(string? raw) =>
        ParseRelaunchDrainCapOverride(raw) ?? DefaultRelaunchDrainCap;

    private static TimeSpan? ParseRelaunchDrainCapOverride(string? raw) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : null;

    private ConductorUpgradeDrainEpisode? StartUpgradeDrain(
        ConductorSelfRelaunchRequest request, AgentOrchestratorKernel kernel, int tick, TimeSpan elapsed)
    {
        if (_readPendingSchemaStepKinds is null ||
            !StateSchemaCompatibility.RequiresQuiescence(_readPendingSchemaStepKinds(request)))
            return null;

        var selection = ConductorUpgradeDrainBound.Resolve(ParseRelaunchDrainCapOverride(_readRelaunchDrainCap()), kernel,
            () => ReadUpgradeDrainGateDurations(_workspace?.ExecutionDirectory));
        var machine = new ConductorUpgradeDrainMachine(request.GoalId, selection.Bound, tick, elapsed);
        var episode = new ConductorUpgradeDrainEpisode(machine, selection.Source);
        EmitUpgradeDrainTransition(episode, machine.Entry);
        return episode;
    }

    private static void ObserveUpgradeDrain(ConductorUpgradeDrainEpisode episode, AgentOrchestratorKernel kernel,
        string? onlyGoalId, int tick, int activeDispatches, int liveGates, TimeSpan elapsed,
        IReadOnlyList<ConductorGroupedGateAttempt> gates)
    {
        var machine = episode.Machine;
        var expiring = machine.Current is ConductorUpgradeDrainMachine.State.UpgradePending or ConductorUpgradeDrainMachine.State.Draining
            && elapsed >= machine.Bound && (activeDispatches > 0 || liveGates > 0);
        foreach (var transition in machine.Observe(tick, activeDispatches, liveGates, elapsed,
                     expiring ? SnapshotUpgradeDrainWork(kernel, onlyGoalId, gates) : []))
            EmitUpgradeDrainTransition(episode, transition, gates.Count);
    }

    private static IReadOnlyList<ConductorUpgradeDrainMachine.RunningWork> SnapshotUpgradeDrainWork(
        AgentOrchestratorKernel kernel, string? onlyGoalId, IReadOnlyList<ConductorGroupedGateAttempt> gates)
    {
        var goals = kernel.Goals.ToDictionary(goal => goal.Id.Value, StringComparer.Ordinal);
        var work = new List<ConductorUpgradeDrainMachine.RunningWork>();
        foreach (var goal in goals.Values.Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId))
        {
            for (var index = 0; index < goal.Tasks.Count; index++)
            {
                if (IsRelaunchBlockingDispatch(goal.Tasks[index]))
                    work.Add(new("dispatch", goal.Id.Value, index + 1));
            }
        }

        foreach (var gate in gates)
        {
            foreach (var member in gate.Members)
            {
                // The gate verifies the whole goal. Keep the same attempt ID for each implementation task.
                var taskNumbers = goals.GetValueOrDefault(member.GoalId)?.Tasks
                    .Select((task, index) => (task, number: (int?)(index + 1)))
                    .Where(entry => entry.task.RequiredRole == AgentRole.Developer)
                    .Select(entry => entry.number) ?? [];
                foreach (var number in taskNumbers.DefaultIfEmpty())
                    work.Add(new("gate", member.GoalId, number, gate.AttemptId));
            }
        }
        return work;
    }

    private static void EmitUpgradeDrainTransition(ConductorUpgradeDrainEpisode episode,
        ConductorUpgradeDrainMachine.Transition transition, int namedGates = 0) =>
        EmitProgress(episode.DescribeTransition(transition, namedGates));

    private sealed class SelfRelaunchDrainCapState(TimeSpan cap)
    {
        internal TimeSpan Cap { get; } = cap;
        internal bool DispatchHandlingChanged { get; private set; }
        internal bool Detached { get; set; }

        internal void NoteLanding(IReadOnlyCollection<string> changedFiles) =>
            DispatchHandlingChanged |= RepositoryChangeClassifier.TouchesDispatchResultHandling(changedFiles);

        internal void Reset()
        {
            DispatchHandlingChanged = false;
            Detached = false;
        }

        internal SelfRelaunchCapDecision Evaluate(
            AgentOrchestratorKernel kernel,
            string? onlyGoalId,
            HashSet<string> excludedGoals,
            HashSet<string> reapedGoals,
            TimeSpan elapsed)
        {
            if (elapsed < Cap) return new(false, false, string.Empty);
            if (Detached) return new(false, true, string.Empty);
            if (DispatchHandlingChanged) return new(false, false, " reason=dispatch-handling-changed");
            if (kernel.Goals.Any(goal => (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
                goal.Tasks.Any(task => task.CompletionBuildEvidence is { IsPending: true })))
                return new(false, false, " reason=completion-build-evidence-pending");

            foreach (var goal in kernel.Goals.Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId))
            {
                foreach (var process in goal.Tasks.Select(task => task.LastProcess).OfType<TaskProcessRecord>()
                             .Where(process => process.IsRunning && !process.WasGracefullyDetachedByConductor))
                {
                    if (process.ProcessIdentityStartedAt is null)
                        return new(false, false, " reason=identity-unproven");
                    if (excludedGoals.Contains(goal.Id.Value) || ConductorWorkingSet.IsTerminalGoal(goal) ||
                        reapedGoals.Contains(goal.Id.Value))
                        return new(false, false, " reason=goal-ineligible");
                }
            }

            return new(true, false, string.Empty);
        }
    }

    private readonly record struct SelfRelaunchCapDecision(bool Detach, bool AlreadyDetached, string DrainSuffix);

    private static int CountGracefullyDetachedRunningDispatches(AgentOrchestratorKernel kernel, string? onlyGoalId) =>
        kernel.Goals.Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId)
            .Sum(goal => goal.Tasks.Count(task => task.LastProcess is
                { IsRunning: true, WasGracefullyDetachedByConductor: true }));

    private static TimeSpan GetWatchFallbackInterval(AgentOrchestratorKernel kernel, string? onlyGoalId, TimeSpan idleInterval) =>
        HasRunningDispatch(kernel, onlyGoalId) ? TimeSpan.FromSeconds(WatchStopPollIntervalSeconds) : idleInterval;

    private static bool HasRunningDispatch(AgentOrchestratorKernel kernel, string? onlyGoalId) =>
        kernel.Goals.Any(goal =>
            (onlyGoalId is null || goal.Id.Value == onlyGoalId) &&
            GoalLiveDispatchPredicate.HasLiveDispatch(goal));

    private static int CountRunningDispatches(AgentOrchestratorKernel kernel, string? onlyGoalId) =>
        kernel.Goals
            .Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId)
            .Sum(goal => goal.Tasks.Count(IsRelaunchBlockingDispatch));

    private static bool IsRelaunchBlockingDispatch(TaskSpec task) =>
        task.LastProcess is { IsRunning: true } || task.CompletionBuildEvidence is { IsPending: true };

    private static IReadOnlyList<string> GetRunningDispatchExitCodePaths(AgentOrchestratorKernel kernel, string? onlyGoalId) =>
        kernel.Goals
            .Where(goal => onlyGoalId is null || goal.Id.Value == onlyGoalId)
            .SelectMany(goal => goal.Tasks)
            .Select(task => task.LastProcess)
            .OfType<TaskProcessRecord>()
            .Where(process => process.IsRunning && !string.IsNullOrWhiteSpace(process.ExitCodePath))
            .Select(process => process.ExitCodePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
