namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PlannerTrackedPathReference
{
    internal const int MaximumChoices = 5;

    internal static string[] Resolve(IReadOnlyList<string>? trackedPaths, string citation)
    {
        citation = citation.Replace('\\', '/');
        if (trackedPaths is null || citation.Length == 0 || citation.EndsWith('/') || Path.IsPathRooted(citation))
            return [];

        var tail = "/" + citation;
        var partialSuffix = citation.Contains('/') ? null : "." + citation;
        return trackedPaths
            .Select(path => path.Replace('\\', '/'))
            .Where(path => path.Equals(citation, StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ||
                partialSuffix is not null && path.EndsWith(partialSuffix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static string DescribeChoices(IReadOnlyList<string> matches) =>
        matches.Count < 2 ? string.Empty : $"Did you mean: {string.Join(", ", matches.Take(MaximumChoices))}?";
}
