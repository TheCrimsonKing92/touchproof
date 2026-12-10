using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Application;

/// <summary>
/// Resolves the agent a task is assigned to. Dispatch preparation and goal advancement both need
/// this rule, so it lives beside them rather than being duplicated into either operation.
/// </summary>
internal static class AssignedAgentResolver
{
    private static readonly IReadOnlyList<AgentDefinition> FormerDefaultSeats = AgentCatalog.Default().Agents;

    internal static AgentDefinition? FindOmittedDefaultSeat(TaskSpec task, IReadOnlyList<AgentDefinition> agents) =>
        FormerDefaultSeats.FirstOrDefault(seat => seat.Id == task.AssignedAgentId && seat.Role == task.RequiredRole &&
            !agents.Any(agent => agent.Id == seat.Id));

    internal static AgentDefinition? ResolveOmittedDefaultSeat(Goal goal, TaskSpec task,
        IReadOnlyList<AgentDefinition> agents, ProviderAvailabilityResolver? availability, out ProviderUnavailableHold? hold)
    {
        hold = null;
        if (availability is null || FindOmittedDefaultSeat(task, agents) is not { } seat)
            return null;

        // Only observed unavailability or recovery from this assignment's hold supplies a binding.
        var profileName = WorkerProfileDispatcher.ResolveSubscriptionProfileName(seat);
        var (unavailable, signedIn) = availability.GetAvailabilityForProfile(profileName, seat.Model.ProviderName);
        hold = unavailable;
        return hold is not null || signedIn && goal.Timeline.Any(evt =>
            evt.TaskId == task.Id && evt.ProviderUnavailableHold is { } priorHold &&
            priorHold.AssignedAgentId == seat.Id && priorHold.Provider == seat.Model.ProviderName &&
            string.Equals(priorHold.ProfileName, profileName, StringComparison.OrdinalIgnoreCase))
                ? seat : null;
    }

    internal static AgentDefinition Resolve(TaskSpec task, IReadOnlyList<AgentDefinition> agents)
    {
        if (task.AssignedAgentId is null)
        {
            throw new InvalidOperationException($"Task '{task.Id}' is not assigned to an agent.");
        }

        return agents.FirstOrDefault(agent => agent.Id == task.AssignedAgentId)
            ?? throw new KeyNotFoundException($"Assigned agent '{task.AssignedAgentId}' was not found.");
    }
}
