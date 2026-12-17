namespace Mcg.AgentOrchestrator.Core;

internal sealed record PlannerDeclaredClassTraits(string FullName,
    IReadOnlyList<KeyValuePair<string, string>> ClassTraits, bool GateExcludesHostIntegration);

internal static class PlannerGateExcludedClassRefusal
{
    internal const string HostIntegrationTrait = "Category=HostIntegration";
    private static Func<Goal, TaskSpec, IReadOnlyList<PlannerDeclaredClassTraits>?>? defaultSource;

    internal static void InstallDefaultSource(Func<Goal, TaskSpec, IReadOnlyList<PlannerDeclaredClassTraits>?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Interlocked.CompareExchange(ref defaultSource, source, null) is not null)
            throw new InvalidOperationException("The gate class trait listing source is already installed.");
    }

    internal static bool IsTraitAttributeName(string name)
    {
        if (name.StartsWith("global::", StringComparison.Ordinal)) name = name[8..];
        return name is "Trait" or "TraitAttribute" or "Xunit.Trait" or "Xunit.TraitAttribute";
    }

    internal static string? Refusal(IEnumerable<string> homeSelectors, Goal goal, TaskSpec task,
        Func<Goal, TaskSpec, IReadOnlyList<PlannerDeclaredClassTraits>?>? source)
    {
        var selectors = homeSelectors.Where(PlannerCommandSelectorValidation.IsClassSelector)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (selectors.Length == 0) return null;

        IReadOnlyList<PlannerDeclaredClassTraits>? listing;
        try
        {
            listing = (source ?? Volatile.Read(ref defaultSource))?.Invoke(goal, task);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
        if (listing is not { Count: > 0 }) return null;

        // Match the simple-name substring used by ClassRefusal. A brief-created class
        // has no existing declaration. A mention of a declared class does not change its traits.
        var classes = listing.Select(entry => (Name: entry.FullName.Split('.', '+')[^1],
            Excluded: entry.GateExcludesHostIntegration &&
                entry.ClassTraits.Any(trait => trait is { Key: "Category", Value: "HostIntegration" }))).ToArray();
        var offenders = selectors.Where(selector =>
        {
            var matches = classes.Where(entry => entry.Name.Contains(selector, StringComparison.Ordinal)).ToArray();
            return matches.Length > 0 && matches.All(entry => entry.Excluded);
        }).Select(selector => $"'{selector}'").ToArray();
        if (offenders.Length == 0) return null;

        return $"Planner gate test obligation selectors name classes the acceptance gate excludes by trait {HostIntegrationTrait}: {string.Join(", ", offenders)}. " +
            "Assign an owner other than the gate (Reviewer, or a Developer-committed negative-control test that runs on the candidate), then replan.";
    }
}
