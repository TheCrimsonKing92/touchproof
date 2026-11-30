namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record HostSharedCacheOwnership(bool OwnsHostSharedCaches, string? OwnerRoot)
{
    internal static HostSharedCacheOwnership Resolve(OrchestratorHome home, string executionDirectory) =>
        new(home.IsHome(executionDirectory), home.SourceRootDirectory);
}
