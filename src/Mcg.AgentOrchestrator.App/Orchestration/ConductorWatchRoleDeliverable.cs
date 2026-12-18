using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ConductorWatchRoleDeliverable
{
    internal static bool DeliversCommittedFiles(string role) =>
        !string.Equals(role, nameof(AgentRole.Planner), StringComparison.OrdinalIgnoreCase);
}
