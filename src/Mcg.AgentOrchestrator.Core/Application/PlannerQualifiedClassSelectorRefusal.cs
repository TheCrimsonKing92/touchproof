namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerQualifiedClassSelectorRefusal
{
    internal static bool IsQualifiedSelector(string selector) =>
        selector.Contains('.') && selector.Split('.').All(PlannerTestClassListing.IsBareIdentifier);

    internal static string? Refusal(IReadOnlyList<string> selectors, string brief, IReadOnlyList<string> classListing)
    {
        var rejected = new List<string>();
        foreach (var selector in selectors.Distinct(StringComparer.Ordinal))
        {
            var corrections = Corrections(selector, brief, classListing);
            if (corrections.Count > 0)
                rejected.Add($"'{selector}' (use {string.Join(" or ", corrections.Select(item => item.Candidate))})");
        }

        return rejected.Count == 0 ? null :
            $"Planner gate test obligation selectors use incorrect class names: {string.Join(", ", rejected)}. " +
            "Use the exact declared full name, then replan.";
    }

    internal static IReadOnlyList<PlannerClassSelectorCorrection> Corrections(
        string selector, string brief, IReadOnlyList<string> classListing)
    {
        if (!IsQualifiedSelector(selector) || brief.Contains(selector, StringComparison.Ordinal)) return [];

        // Either the whole selector names a class or the final segment names a method.
        var lastDot = selector.LastIndexOf('.');
        var prefix = selector[..lastDot];
        if (classListing.Contains(selector, StringComparer.Ordinal) ||
            classListing.Contains(prefix, StringComparer.Ordinal)) return [];

        var finalSegment = selector[(lastDot + 1)..];
        var prefixName = prefix[(prefix.LastIndexOf('.') + 1)..];
        var corrections = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var fullName in classListing)
        {
            var simpleName = fullName.Split('.', '+')[^1];
            if (simpleName == finalSegment) corrections[fullName] = fullName;
            if (simpleName == prefixName) corrections[$"{fullName}.{finalSegment}"] = fullName;
        }

        return corrections.Select(pair => new PlannerClassSelectorCorrection(pair.Key, pair.Value)).ToArray();
    }
}

internal sealed record PlannerClassSelectorCorrection(string Candidate, string ListingEntry);
