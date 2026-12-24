using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class PlannerPlanWideNewFilePaths
{
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> uniquePaths = new(StringComparer.OrdinalIgnoreCase);

    internal static PlannerPlanWideNewFilePaths Collect(
        string section,
        IEnumerable<PlannerOutputContract.ResolvedTargetCitation> citations,
        Func<string, Match, bool> isMarkedAsNewFile)
    {
        var marked = new PlannerPlanWideNewFilePaths();
        foreach (var target in citations)
        {
            var candidate = target.Candidate;
            if (target.Citation.IndexOfAny(['*', '?']) >= 0 || candidate.IndexOfAny(['*', '?']) >= 0 ||
                !isMarkedAsNewFile(section, target.Match) || !marked.paths.Add(candidate))
                continue;

            // Only distinct paths can make a filename ambiguous.
            var name = Path.GetFileName(candidate);
            if (!marked.uniquePaths.TryAdd(name, candidate))
                marked.uniquePaths[name] = null;
        }

        return marked;
    }

    internal bool Contains(string candidate) => paths.Contains(candidate);

    internal string? UniquePathForFileName(string name) => uniquePaths.GetValueOrDefault(name);
}
