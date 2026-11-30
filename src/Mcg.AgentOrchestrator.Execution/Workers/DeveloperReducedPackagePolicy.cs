using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class DeveloperReducedPackagePolicy
{
    internal static bool Applies(AgentRole role, string identity, bool enabled) =>
        enabled && role == AgentRole.Developer && identity is
            "context/source-survey.md" or
            "context/prior-task-evidence.md" or
            "context/AGENTS.md" or
            "goal/timeline.json";
}
