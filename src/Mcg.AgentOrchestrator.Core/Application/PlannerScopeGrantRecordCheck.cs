using System.Globalization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

internal static class PlannerScopeGrantRecordCheck
{
    private const string UnquotedListPath = @"[\w.+-]*(?:[/\\][\w.+-]*)+";
    private const string ListEntry = @"(?:`[^`]+`|" + UnquotedListPath + ")";
    private static readonly Regex ExplicitPathList = new(
        @"\A(?:(?:(?:add(?:\s+to\s+scope)?|scope\s+adds?):?|" +
        @"add\s+(?:these\s+)?files?\s+to\s+(?:the\s+)?scope:)\s+|[-+*]\s+)?" +
        @"(?<paths>" + ListEntry + @"(?:\s*(?:,\s*(?:and\s+)?|\band\s+)" + ListEntry + @")*)" +
        @"(?:\s+(?:to\s+(?:the\s+)?scope|for|because)\b.*|[!?]?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ListPathSpelling = new(@"`[^`]+`|(?<bare>" + UnquotedListPath + ")",
        RegexOptions.NonBacktracking);
    private static readonly Regex QuotedPath = new("`([^`]+)`");

    internal static PlannerScopeGrantRefusal? Classify(GoalBriefVersion brief, HumanInputDirective? directive)
    {
        if (directive is not { Kind: HumanWaitKind.PlannerBriefAmendment, AmendmentCriterionIndex: { } index })
            return null;

        return Classify(brief.Text, new(index, brief.Version, directive.AmendmentProposedText, directive.AmendmentKind));
    }

    internal static PlannerScopeGrantRefusal? Classify(string briefText, PlannerBriefAmendmentPayload amendment)
    {
        if (amendment.Kind == PlannerBriefAmendmentKind.CriterionReplacement)
        {
            if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(amendment) is not null ||
                !PlannerBriefAmendmentCriterionText.LacksOnlyVerifiabilityTag(amendment.ProposedText))
                return null;

            return new($"Planner, criterion {amendment.CriterionIndex} has no verifiability tag. " +
                "Supply the complete criterion ending with its owner sentence and verifiability tag.");
        }

        if (amendment.Kind != PlannerBriefAmendmentKind.ScopeGrant ||
            PlannerBriefAmendmentBriefEditor.GetScopeOnlyEntries(amendment) is not { } entries)
            return null;

        var comparer = PlannerBriefAmendmentBriefEditor.ScopePathComparer;
        var listed = entries.ToArray();
        var directories = listed.Select(entry => entry.Trim())
            .Concat(ReadUnquotedListPaths(amendment.ProposedText ?? string.Empty))
            .Where(IsDirectoryEntry).Distinct(comparer).ToArray();
        if (directories.Length > 0)
            return new($"Planner, the Scope grant for criterion {amendment.CriterionIndex} lists directory entries " +
                $"({PlannerBriefAmendmentBriefEditor.DescribePaths(directories)}). List each file as a repository-relative path.");

        if (PlannerBriefAmendmentBriefEditor.GetScopeOnlyAdditions(amendment) is not { } paths)
            return new($"Planner, criterion {amendment.CriterionIndex}: a scope_grant amendment requires proposed_text to begin " +
                "with the file list, for example: Add `path` to Scope. Put any bound or reason after the list or in a separate note. " +
                "File a change to criterion wording as kind criterion_replacement with a complete criterion that ends with its owner sentence.",
                IsFormatOnly: true);

        var declared = ReadDeclaredPaths(briefText).ToHashSet(comparer);
        if (paths.All(declared.Contains))
            return new($"Planner, every path in the Scope grant for criterion {amendment.CriterionIndex} is already declared in Scope " +
                $"({PlannerBriefAmendmentBriefEditor.DescribePaths(paths)}). File a criterion replacement or a Scope grant " +
                "that lists at least one path not yet in Scope.");

        return null;
    }

    internal static string DescribeUnresolvedEntries(int criterionIndex, IReadOnlyList<(string Detail, string Source)> unresolved)
    {
        var items = unresolved.Select(item => $"{item.Detail}, read from \"{item.Source}\"");
        return $"Planner, the Scope grant for criterion {criterionIndex.ToString(CultureInfo.InvariantCulture)} " +
            $"lists file names that do not match exactly one tracked file ({string.Join("; ", items)}). " +
            "List each file as a full repository-relative path.";
    }

    private static IEnumerable<string> ReadUnquotedListPaths(string proposal)
    {
        // File-token extraction can omit bare directories or drop their trailing separator.
        // Recover those spellings only from explicit path lists, where they represent entries.
        foreach (var line in proposal.ReplaceLineEndings("\n").Split('\n'))
        {
            var list = ExplicitPathList.Match(line.Trim());
            var paths = list.Groups["paths"];
            foreach (Match entry in ListPathSpelling.Matches(paths.Value))
            {
                if (entry.Groups["bare"] is { Success: true } bare)
                    yield return paths.Index + bare.Index + bare.Length == list.Length
                        ? bare.Value.TrimEnd('.')
                        : bare.Value;
            }
        }
    }

    private static bool IsDirectoryEntry(string entry)
    {
        var separator = entry.AsSpan().LastIndexOfAny('/', '\\');
        return !Path.HasExtension(entry.AsSpan(separator + 1));
    }

    internal static IEnumerable<string> ReadDeclaredPaths(string briefText)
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

            // Read a bare declaration as a whole token, including punctuation within a file name.
            var token = trimmed is ['-', ' ' or '\t', ..] ? trimmed[2..].Trim() : trimmed;
            if (token.EndsWith(" (new)", StringComparison.OrdinalIgnoreCase))
                token = token[..^6].TrimEnd();
            if (token.Length > 0 && token.IndexOfAny(['`', '\'', '"']) < 0 &&
                !token.Any(char.IsWhiteSpace) && !IsDirectoryEntry(token))
                yield return PlannerBriefAmendmentBriefEditor.NormalizeScopePath(token);

            foreach (Match match in QuotedPath.Matches(trimmed))
            {
                var entry = match.Groups[1].Value.Trim().TrimEnd('.', ',', ';', ':', ')');
                if (!IsDirectoryEntry(entry))
                    yield return PlannerBriefAmendmentBriefEditor.NormalizeScopePath(entry);
            }
        }
    }
}
