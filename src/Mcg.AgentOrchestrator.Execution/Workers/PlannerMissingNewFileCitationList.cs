namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class PlannerMissingNewFileCitationList
{
    private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> paths = [];

    private PlannerMissingNewFileCitationList(string firstCandidate)
    {
        seen.Add(firstCandidate);
    }

    internal void Add(string candidate, string citedPath)
    {
        if (seen.Add(candidate))
            paths.Add(citedPath);
    }

    internal static IReadOnlyList<string> Collect(
        string firstCandidate, Action<PlannerMissingNewFileCitationList> resolve)
    {
        var missing = new PlannerMissingNewFileCitationList(firstCandidate);
        resolve(missing);
        return missing.paths;
    }
}
