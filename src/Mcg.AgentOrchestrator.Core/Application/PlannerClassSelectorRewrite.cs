namespace Mcg.AgentOrchestrator.Core;

internal sealed record PlannerClassSelectorRewrite(
    IReadOnlyDictionary<string, PlannerClassSelectorCorrection> Map)
{
    // Null blocks the entire submission so validation can report the original candidates.
    internal static PlannerClassSelectorRewrite? Rewrite(IEnumerable<string> selectors, string brief,
        IReadOnlyList<string>? classListing)
    {
        var map = new Dictionary<string, PlannerClassSelectorCorrection>(StringComparer.Ordinal);
        if (classListing is { Count: > 0 })
        {
            foreach (var selector in selectors.Distinct(StringComparer.Ordinal))
            {
                var candidates = PlannerQualifiedClassSelectorRefusal.Corrections(selector, brief, classListing);
                if (candidates.Count > 1) return null;
                if (candidates.Count == 1) map.Add(selector, candidates[0]);
            }
        }
        return new(map);
    }

    internal IReadOnlyList<string> Apply(IReadOnlyList<string> selectors) =>
        selectors.Select(selector => Map.TryGetValue(selector, out var correction)
            ? correction.Candidate : selector).ToArray();

    internal IEnumerable<string> Notes(IEnumerable<string> originals)
    {
        foreach (var original in originals.Distinct(StringComparer.Ordinal))
        {
            if (Map.TryGetValue(original, out var correction))
                yield return $"PLANNER_GATE_SELECTOR_REWRITTEN original='{original}' corrected='{correction.Candidate}' listing_entry='{correction.ListingEntry}'";
        }
    }
}
