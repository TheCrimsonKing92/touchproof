using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class LaunchBudgetGuardClasses
{
    internal sealed record Entry(string TestClass, string Reason);

    internal static IReadOnlyList<Entry> Entries { get; } = Array.AsReadOnly<Entry>(
    [
        new("MultiRepositoryLandingRepairLaunchBudgetTests", "Bound aggregate git launches across landing-repair call paths."),
        new("HeavyFixtureGitLaunchReductionTests", "Enforce measured git launch baselines across heavy fixture rows."),
        new("MergeTrainWorkspaceGitLaunchBudgetTests", "Pin per-verb git launch counts across merge-train workspace operations."),
        new("GoalWorktreeEnsureLaunchBudgetTests", "Pin the total git launches for goal worktree creation and reuse."),
        new("CliCommandTestsTerminalSweepCommands", "Pin batched terminal sweep git launches and verify sweep spawn telemetry."),
        new("CliCommandTestsTerminalSweepColdFacts", "Pin cold terminal sweep git launches and verify the conductor enables in-process facts.")
    ]);

    internal static IEnumerable<string> Select(IReadOnlyList<string> changedFiles,
        IReadOnlyList<AcceptanceTestClassDescriptor> inventory)
    {
        // Match PreTesterReverseDependencySelections.ShippingSourcePaths, including path normalization.
        var changedPaths = changedFiles.Select(path => string.Join('/', path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".")));
        if (!RepositoryChangeClassifier.Classify(changedPaths).Files.Any(file =>
            file.Categories.Contains(RepositoryChangeCategory.Source) && !file.IsGeneratedArtifact &&
            file.Path.StartsWith("src/", StringComparison.OrdinalIgnoreCase)))
            return [];

        // Apply only where these selectors resolve in the candidate's lane inventory.
        var classNames = inventory.Select(test => test.FullName.Split('.', '+')[^1]).ToHashSet(StringComparer.Ordinal);
        return Entries.Select(entry => entry.TestClass).Where(classNames.Contains);
    }
}
