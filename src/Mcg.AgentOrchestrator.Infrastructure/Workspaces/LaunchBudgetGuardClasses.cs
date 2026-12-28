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
        new("CliCommandTestsTerminalSweepColdFacts", "Pin cold terminal sweep git launches and verify the conductor enables in-process facts.")
    ]);

    internal static IEnumerable<string> Select(IReadOnlyList<string> changedFiles,
        IReadOnlyList<AcceptanceTestClassDescriptor> inventory)
    {
        var changedPaths = GuardClassCallPaths.ChangedSources(changedFiles);

        // Apply only where these selectors resolve in the candidate's lane inventory.
        var classNames = inventory.Select(test => test.FullName.Split('.', '+')[^1]).ToHashSet(StringComparer.Ordinal);
        return Entries.Select(entry => entry.TestClass)
            .Where(name => classNames.Contains(name) && GuardClassCallPaths.LaunchBudget[name].Any(changedPaths.Contains));
    }
}
