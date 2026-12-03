using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class HeavyFixtureBaselineGuardClasses
{
    private static readonly string[] Directories =
    [
        "src/Mcg.AgentOrchestrator.App/Orchestration/",
        "src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/"
    ];

    internal static IReadOnlyList<string> MemberClasses { get; } = HeavyFixtureGitLaunchBoundCheck.Baselines
        .SelectMany(baseline => baseline.Classes).Select(member => member.ClassName)
        .Distinct(StringComparer.Ordinal).ToArray();

    internal static IEnumerable<string> Select(IReadOnlyList<string> changedFiles,
        IReadOnlyList<AcceptanceTestClassDescriptor> inventory)
    {
        // Match the path normalization in LaunchBudgetGuardClasses.Select.
        var changedPaths = changedFiles.Select(path => string.Join('/', path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".")));
        if (!RepositoryChangeClassifier.Classify(changedPaths).Files.Any(file =>
            file.Categories.Contains(RepositoryChangeCategory.Source) && !file.IsGeneratedArtifact &&
            Directories.Any(directory => file.Path.StartsWith(directory, StringComparison.OrdinalIgnoreCase))))
            return [];

        var classNames = inventory.Select(test => test.FullName.Split('.', '+')[^1]).ToHashSet(StringComparer.Ordinal);
        return MemberClasses.Where(classNames.Contains);
    }
}
