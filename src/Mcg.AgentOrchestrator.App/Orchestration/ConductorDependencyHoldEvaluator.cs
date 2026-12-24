using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static Mcg.AgentOrchestrator.App.Orchestration.DependencyWaitTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Observes the facts for M5. Apply determines the lifetime and scheduling disposition.
internal static class ConductorDependencyHoldEvaluator
{
    internal static string? Evaluate(
        Goal goal,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        AgentOrchestratorKernel kernel,
        out bool requiresPerson,
        IReadOnlySet<string>? dependencyEscalatedGoals = null,
        DateTimeOffset? observedAt = null)
    {
        var state = State.FromPersisted(goal.Id, goal.LandingBlocker);
        var decision = Decide(goal, completedGoals, escalatedGoals, kernel, state, dependencyEscalatedGoals,
            observedAt ?? DateTimeOffset.UtcNow);
        requiresPerson = decision.RequiresPerson;
        return decision.HoldReason;
    }

    internal static Decision Decide(
        Goal goal,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        AgentOrchestratorKernel kernel,
        State state,
        IReadOnlySet<string>? dependencyEscalatedGoals,
        DateTimeOffset now)
    {
        var change = Classify(goal, completedGoals, escalatedGoals, kernel, state.Current, dependencyEscalatedGoals);
        var decision = Apply(state, change, now);
        if (change is Event.DependencyObserved observed && decision is { Result: Result.Replay, Stage: Stage.Waiting } &&
            state.Current is { } wait && now - wait.Since >= AgeBudget)
        {
            return Apply(decision.State, new Event.OwningTick(observed.Binding,
                DescribeBlocker(kernel, observed.Binding.DependencyIds)), now);
        }

        return decision;
    }

    private static Event Classify(
        Goal goal,
        HashSet<string> completedGoals,
        HashSet<string> escalatedGoals,
        AgentOrchestratorKernel kernel,
        Wait? current,
        IReadOnlySet<string>? dependencyEscalatedGoals)
    {
        var allBlockersParked = false;
        Event? firstBlocker = null;
        (GoalId Id, Event Event)? terminal = null;
        foreach (var depId in goal.DependsOn)
        {
            var producer = kernel.Goals.FirstOrDefault(candidate => candidate.Id == depId);
            if (producer is not null && SliceBatchSiblingDependencyCoordinator.IsSatisfiedSibling(goal, producer))
                continue;

            if (completedGoals.Contains(depId.Value) || kernel.IsKnownCompletedDependencyGoal(depId))
                continue;

            var status = kernel.TryGetKnownDependencyGoalStatus(depId, out var knownStatus) ? knownStatus : null;
            if (string.Equals(status, "CleanedUp", StringComparison.OrdinalIgnoreCase))
                continue;

            var binding = new Binding(goal.Id, depId.Value);
            var escalated = escalatedGoals.Contains(depId.Value) && dependencyEscalatedGoals?.Contains(depId.Value) != true;
            var parked = string.Equals(status, "Parked", StringComparison.OrdinalIgnoreCase);
            var blocker = ClassifyBlocker(depId, binding, status, escalated, parked);
            allBlockersParked = (firstBlocker is null || allBlockersParked) && parked && !escalated;
            firstBlocker ??= blocker;
            // Preserve first-blocker precedence, but a parked first blocker alone cannot establish ownership.
            if (current is null && !allBlockersParked)
                return firstBlocker;

            // Retain an ended wait's set-aside while its binding still blocks.
            if (current?.Stage is Stage.Escalated or Stage.AgedOut && current.Binding == binding)
                return blocker;

            if (blocker is Event.DependencyFailedOrRetired or Event.DependencyCancelledOrSuperseded &&
                (terminal is null || StringComparer.Ordinal.Compare(depId.Value, terminal.Value.Id.Value) < 0))
                terminal = (depId, blocker);
        }

        if (allBlockersParked && firstBlocker is Event.DependencyObserved observed)
            return observed with { Owner = ConductorHoldOwner.Operator };

        return terminal?.Event ?? firstBlocker ?? new Event.DependencyLanded();

        Event ClassifyBlocker(GoalId id, Binding binding, string? status, bool escalated, bool parked)
        {
            if (status is not null)
            {
                if (status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("Superseded", StringComparison.OrdinalIgnoreCase))
                    return new Event.DependencyCancelledOrSuperseded(binding, status);

                if (status.Equals("Failed", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("Retired", StringComparison.OrdinalIgnoreCase))
                    return new Event.DependencyFailedOrRetired(binding, status);
            }

            if (escalated)
                return new Event.DependencyObserved(binding, $"dependency escalated: {id.Value[..8]}",
                    RequiresPerson: true, TrackWait: false);

            var requiresPerson = status is null || parked ||
                status.Equals("WaitingForHuman", StringComparison.OrdinalIgnoreCase);
            return new Event.DependencyObserved(binding, $"waiting on dependency {id.Value[..8]}", requiresPerson,
                TrackWait: goal.Status is GoalStatus.Verified or GoalStatus.Verifying);
        }
    }

    private static string DescribeBlocker(AgentOrchestratorKernel kernel, string dependencyId)
    {
        var dependency = kernel.Goals.FirstOrDefault(candidate => candidate.Id.Value == dependencyId);
        var context = dependency switch
        {
            { LandingBlocker: { } blocker } => $"blocker={blocker.Kind}: {blocker.Detail}",
            { CurrentHold: { } hold } => $"hold={hold.Blocker}",
            _ => "blocker unavailable"
        };
        return context.Replace('\r', ' ').Replace('\n', ' ');
    }
}
