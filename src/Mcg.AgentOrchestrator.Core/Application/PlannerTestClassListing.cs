using System.Globalization;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerTestClassListing
{
    private static Func<Goal, TaskSpec, IReadOnlyList<string>?>? defaultSource;

    internal static void InstallDefaultSource(Func<Goal, TaskSpec, IReadOnlyList<string>?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (Interlocked.CompareExchange(ref defaultSource, source, null) is not null)
            throw new InvalidOperationException("The test class listing source is already installed.");
    }

    // Acquire one snapshot per planning round, outside the kernel request lock.
    internal static IReadOnlyList<string>? Snapshot(IEnumerable<string> selectors,
        Goal goal, TaskSpec task, Func<Goal, TaskSpec, IReadOnlyList<string>?>? source)
    {
        if (!selectors.Any(selector => PlannerCommandSelectorValidation.IsClassSelector(selector) ||
                PlannerQualifiedClassSelectorRefusal.IsQualifiedSelector(selector))) return null;
        try
        {
            var listing = (source ?? Volatile.Read(ref defaultSource))?.Invoke(goal, task);
            return listing is { Count: > 0 } ? listing.ToArray() : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    // Match the C# identifier syntax used by gate pre-admission, including its exclusion of '@'.
    internal static bool IsBareIdentifier(string selector)
    {
        if (selector.Length == 0 || (selector[0] != '_' && !IsIdentifierLetter(char.GetUnicodeCategory(selector[0]))))
            return false;

        foreach (var character in selector.AsSpan(1))
        {
            var category = char.GetUnicodeCategory(character);
            if (!IsIdentifierLetter(category) && category is not (UnicodeCategory.DecimalDigitNumber or
                    UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark or
                    UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format))
                return false;
        }
        return true;
    }

    private static bool IsIdentifierLetter(UnicodeCategory category) =>
        category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;
}
