namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class PlannerStringValueMarker
{
    private const string Marker = "(string value)";

    internal static bool IsMarkedStringValue(string section, int citationEnd, string citation, string candidate)
    {
        return citation.IndexOfAny(['*', '?']) < 0 &&
            candidate.IndexOfAny(['*', '?']) < 0 &&
            section.AsSpan(citationEnd).TrimStart(" \t").StartsWith(Marker, StringComparison.Ordinal);
    }
}
