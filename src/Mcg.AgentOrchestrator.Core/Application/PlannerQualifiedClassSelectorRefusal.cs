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
            if (!IsQualifiedSelector(selector) || brief.Contains(selector, StringComparison.Ordinal)) continue;

            // Either the whole selector names a class or the final segment names a method.
            var lastDot = selector.LastIndexOf('.');
            var prefix = selector[..lastDot];
            if (classListing.Contains(selector, StringComparer.Ordinal) ||
                classListing.Contains(prefix, StringComparer.Ordinal)) continue;

            var finalSegment = selector[(lastDot + 1)..];
            var prefixName = prefix[(prefix.LastIndexOf('.') + 1)..];
            var corrections = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var fullName in classListing)
            {
                var simpleName = fullName.Split('.', '+')[^1];
                if (simpleName == finalSegment) corrections.Add(fullName);
                if (simpleName == prefixName) corrections.Add($"{fullName}.{finalSegment}");
            }

            if (corrections.Count > 0)
                rejected.Add($"'{selector}' (use {string.Join(" or ", corrections)})");
        }

        return rejected.Count == 0 ? null :
            $"Planner gate test obligation selectors use incorrect class names: {string.Join(", ", rejected)}. " +
            "Use the exact declared full name, then replan.";
    }
}
