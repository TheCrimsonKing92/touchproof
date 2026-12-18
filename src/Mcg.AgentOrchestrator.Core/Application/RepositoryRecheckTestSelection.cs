namespace Mcg.AgentOrchestrator.Core;

/// <summary>The bounded dependency evidence used when removing a train member.</summary>
public sealed record RepositoryRecheckTestSelection(bool Resolved, IReadOnlyList<string> TestClasses, string? Reason = null)
{
    internal IReadOnlyDictionary<string, IReadOnlyList<string>>? TestClassesByProject { get; init; }

    public static RepositoryRecheckTestSelection Read(string repositoryRoot, IReadOnlyList<string> changedSourcePaths)
        => Read(repositoryRoot, changedSourcePaths, null);

    internal static RepositoryRecheckTestSelection Read(string repositoryRoot,
        IReadOnlyList<string> changedSourcePaths, SelectionSourceTexts? sourceTexts,
        DeclaredTestProjectCatalog? catalog = null)
    {
        // Missing paths include deletions and rename sources; silently skipping them
        // would turn an incomplete dependency closure into authorization to land.
        if (changedSourcePaths.Any(path => !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(repositoryRoot, path))))
            return new(false, [], "non-source-or-missing-path");
        var selection = ReverseDependencyTestImpactReader.Read(repositoryRoot, changedSourcePaths,
            propagateShippingSourceReach: true, sourceTexts: sourceTexts, catalog: catalog);
        return new(selection.Outcome == ReverseDependencySelectionOutcome.Resolved,
            selection.TestClassNames, selection.Reason)
        {
            TestClassesByProject = selection.TestClassesByProject
        };
    }
}
