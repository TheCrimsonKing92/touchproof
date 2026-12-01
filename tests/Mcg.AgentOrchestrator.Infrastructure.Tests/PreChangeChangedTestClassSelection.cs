using Mcg.AgentOrchestrator.Core;

using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Frozen from bb6f63c35badbd5c3639ccbd03acb258a2d91385 for selection parity.

internal static class PreChangeChangedTestClassSelection
{
    internal static (IReadOnlyList<string> Classes, bool Gained, string? AbandonReason, IReadOnlyList<string> OtherFiles,
        IReadOnlyList<string> QualifiedClasses, ImpactReplayChangedSupportSelection Support) Read(
        string checkout, IReadOnlyList<string> changedFiles, IReadOnlyList<string> reverseDependentClasses,
        ImpactReplayChangedSourceRouting routing, int threshold = PreChangeChangedSupportReferenceScan.DefaultClosureThreshold,
        ImpactReplayTestSourceIndex? sources = null)
    {
        var changed = PreChangeChangedSupportReferenceScan.Select(checkout, changedFiles, routing.TestProjects,
            () => ImpactReplayChangedTestSupportSelection.RunnableClasses(checkout, routing).Runnable, threshold: threshold,
            deletedSourceProjects: routing.DeletedSourceProjects, sources: sources);
        var classes = new SortedSet<string>(reverseDependentClasses, StringComparer.Ordinal);
        var previousCount = classes.Count;
        classes.UnionWith(changed.Classes.Select(name => name.Split('.', '+').Last()));
        return (classes.ToArray(), classes.Count > previousCount, changed.AbandonReason, changed.OtherFiles, changed.Classes, changed);
    }
}
