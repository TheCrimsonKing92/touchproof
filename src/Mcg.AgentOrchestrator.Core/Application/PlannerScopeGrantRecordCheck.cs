using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerScopeGrantRecordCheck
{
    private const string UnquotedPath = @"[\w./\\-]*[/\\][\w./\\-]*";
    private static readonly Regex ListedPathSpelling = new(
        @"`(?<quoted>[^`\r\n]+)`|(?<bare>" + UnquotedPath + ")", RegexOptions.NonBacktracking);
    private static readonly Regex UnquotedScopeLine = new(@"\A(?:-[ \t]+)?(?<path>" + UnquotedPath + @")\z",
        RegexOptions.NonBacktracking);
    private static readonly Regex QuotedPath = new("`([^`]+)`");

    internal static string? Check(GoalBriefVersion brief, HumanInputDirective? directive)
    {
        if (directive is not { Kind: HumanWaitKind.PlannerBriefAmendment, AmendmentCriterionIndex: { } index })
            return null;

        return Check(brief.Text, new(index, brief.Version, directive.AmendmentProposedText, directive.AmendmentKind));
    }

    internal static string? Check(string briefText, PlannerBriefAmendmentPayload amendment)
    {
        if (amendment.Kind != PlannerBriefAmendmentKind.ScopeGrant ||
            PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(amendment) is not { } entries)
            return null;

        var comparer = PlannerBriefAmendmentBriefEditor.ScopePathComparer;
        // The shared amendment parser extracts file tokens and can drop part of an unquoted directory entry.
        var directories = ListedPathSpelling.Matches(amendment.ProposedText ?? string.Empty)
            .Select(match => match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value.Trim()
                : match.Groups["bare"].Value.TrimEnd('.'))
            .Where(IsDirectoryEntry).Distinct(comparer).ToArray();
        if (directories.Length > 0)
            return $"Planner, the Scope grant for criterion {amendment.CriterionIndex} lists directory entries " +
                $"({PlannerBriefAmendmentBriefEditor.DescribePaths(directories)}). List each file as a repository-relative path.";

        var paths = entries.Select(PlannerBriefAmendmentBriefEditor.NormalizeScopePath).Distinct(comparer).ToArray();
        if (paths.Length == 0)
            return null;

        var declared = ReadDeclaredPaths(briefText).ToHashSet(comparer);
        if (paths.All(declared.Contains))
            return $"Planner, every path in the Scope grant for criterion {amendment.CriterionIndex} is already declared in Scope " +
                $"({PlannerBriefAmendmentBriefEditor.DescribePaths(paths)}). File a criterion replacement or a Scope grant " +
                "that lists at least one path not yet in Scope.";

        return null;
    }

    private static bool IsDirectoryEntry(string entry)
    {
        var separator = entry.AsSpan().LastIndexOfAny('/', '\\');
        return !Path.HasExtension(entry.AsSpan(separator + 1));
    }

    private static IEnumerable<string> ReadDeclaredPaths(string briefText)
    {
        var lines = briefText.ReplaceLineEndings("\n").Split('\n');
        var heading = Array.FindIndex(lines, line => line.StartsWith('#') &&
            line.TrimStart('#').Trim().Equals("Scope", StringComparison.OrdinalIgnoreCase));
        if (heading < 0)
            yield break;

        // Match the explicit Scope region boundaries in BriefScopeSectionSelector.FindScopeRegion.
        foreach (var line in lines.Skip(heading + 1))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#') ||
                trimmed.StartsWith("Out of scope", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Post-landing check", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Dependencies:", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Verification ownership", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("Target files/scopes:", StringComparison.Ordinal))
                yield break;

            if (UnquotedScopeLine.Match(trimmed) is { Success: true } bare &&
                !IsDirectoryEntry(bare.Groups["path"].Value))
                yield return PlannerBriefAmendmentBriefEditor.NormalizeScopePath(bare.Groups["path"].Value);

            foreach (Match match in QuotedPath.Matches(trimmed))
            {
                var entry = match.Groups[1].Value.Trim().TrimEnd('.', ',', ';', ':', ')');
                if (!IsDirectoryEntry(entry))
                    yield return PlannerBriefAmendmentBriefEditor.NormalizeScopePath(entry);
            }
        }
    }
}
