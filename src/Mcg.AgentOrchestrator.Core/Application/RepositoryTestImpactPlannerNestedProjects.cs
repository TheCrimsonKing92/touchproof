namespace Mcg.AgentOrchestrator.Core;

internal static class RepositoryTestImpactPlannerNestedProjects
{
    internal sealed record Route(
        string Prefix, string Project, string CheckName, string FocusedName, RepositoryTestProject TestProject)
    {
        internal string[] Command => ["dotnet", "test", "--project", Project, "--verbosity", "minimal"];
    }

    internal static readonly IReadOnlyList<Route> Routes =
        DeclaredTestProjectCatalog.Default.Projects.Where(project => project.PartitionChangedSources)
            .Select(project => new Route(project.Prefix, project.Path, project.ImpactCheck!,
                project.FocusedImpactCheck!, project.ImpactIdentity!.Value)).ToArray();
}
