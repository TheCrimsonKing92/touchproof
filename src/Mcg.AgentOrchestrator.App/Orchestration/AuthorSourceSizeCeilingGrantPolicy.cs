using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorSourceSizeCeilingGrantPolicy
{
    internal const string Detail =
        "Only lower a ceiling or remove a retired entry. Extract new code into a new type in its own file. " +
        "For tests, use a new class whose name starts with the parent class name to preserve lane membership.";

    // Match the entire action. An unfamiliar suffix could be a second change to the ratchet.
    private const string Entry = @"(?:ceiling(?: entry| row)?|entry|row|size limit|limit)";
    private const string Target = @"(?: for (?:[\w./\\-]+\.cs|(?:the |a )?(?:retightened |smaller |deleted )?(?:test |source )?file))?";
    private const string Lower =
        @"(?:lower|reduce|decrease|tighten|shrink|lowering|reducing|decreasing|tightening|shrinking) (?:the |a )?" +
        @"(?:stale |existing |size |source size )?" + Entry + Target + @"(?: to (?:its |a )?smaller size)?";
    private const string Remove =
        @"(?:remove|delete|drop|removing|deleting|dropping) (?:the |a )?retired " + Entry + Target;

    private static readonly Regex PermittedAction = new(
        @"\A(?:" + Lower + "|" + Remove + @")\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IsCeilingRaise(string path, string? purpose)
    {
        if (!AuthorScopeGrantEligibility.PathComparer.Equals(path.Replace('\\', '/'), SourceSizeRatchet.SourcePath))
            return false;

        var actions = Regex.Split(purpose?.Trim().TrimEnd('.') ?? "", @"\s+(?:and|then|also|plus)\s+|[;,]\s*|\.\s+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return actions.Any(action => !PermittedAction.IsMatch(action));
    }
}
