namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairFailingTestFiles
{
    internal static IReadOnlyList<string> Resolve(SoloRepairTestSourceScan scan, string identity,
        IEnumerable<string>? coFailingIdentities = null)
    {
        if (!scan.Complete) return [];

        var classes = scan.Sources.ToLookup(source => source.FullName, StringComparer.Ordinal);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in (coFailingIdentities ?? []).Prepend(identity))
        {
            if (string.IsNullOrWhiteSpace(name) ||
                !SoloRepairTestIdentityAbsence.TrySplitIdentity(name, out var className, out _))
                continue;

            var matches = classes[className];
            if (matches.Count() == 1)
                paths.UnionWith(matches.Single().SourcePaths.Where(path => !string.IsNullOrWhiteSpace(path)));
        }
        return paths.ToArray();
    }
}
