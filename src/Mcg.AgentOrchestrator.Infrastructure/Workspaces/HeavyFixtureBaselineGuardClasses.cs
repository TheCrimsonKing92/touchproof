namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class HeavyFixtureBaselineGuardClasses
{
    internal static IReadOnlyList<string> MemberClasses { get; } = HeavyFixtureGitLaunchBoundCheck.Baselines
        .SelectMany(baseline => baseline.Classes).Select(member => member.ClassName)
        .Distinct(StringComparer.Ordinal).ToArray();

    internal static IEnumerable<string> Select(IReadOnlyList<string> changedFiles,
        IReadOnlyList<AcceptanceTestClassDescriptor> inventory)
    {
        var changedPaths = GuardClassCallPaths.ChangedSources(changedFiles);
        if (!GuardClassCallPaths.HeavyFixtureGroup.Any(changedPaths.Contains))
            return [];

        var classNames = inventory.Select(test => test.FullName.Split('.', '+')[^1]).ToHashSet(StringComparer.Ordinal);
        return MemberClasses.Where(classNames.Contains);
    }
}
