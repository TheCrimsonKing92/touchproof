using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class DeveloperReducedPackagePolicy
{
    internal static bool AppliesToRole(AgentRole role, bool enabled) =>
        enabled && role == AgentRole.Developer;

    internal static bool Applies(AgentRole role, string identity, bool enabled) =>
        AppliesToRole(role, enabled) && identity is
            "context/source-survey.md" or
            "context/prior-task-evidence.md" or
            "context/AGENTS.md" or
            "goal/timeline.json";
}

public static partial class WorkerProfileDispatcher
{
    internal static WorkerContextPackageReceipt CreateDispatchReceipt(
        WorkerContextPackage package, string renderedBrief, AgentRole role, bool reducedDeveloperPackage) =>
        WorkerContextPackageBuilder.CreateReceipt(package, renderedBrief) with
        {
            ReducedDeveloperPackage = DeveloperReducedPackagePolicy.AppliesToRole(role, reducedDeveloperPackage)
        };
}
