using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftLiveMeasurementCheck
{
    internal const string Name = "live-measurement-criterion";
    private const string Ownership = "Operator owns; Operator executes. REAL-WORLD-DEPENDENT.";
    private const string Integer = @"\d+(?:,\d{3})*";
    private const string Unit = @"(?:attempts?|landings?|gates?|ticks?|sessions?)\b";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex LiveCount = new(
        $@"\bunknown for {Integer} of {Integer}\b|" +
        $@"\b{Integer} of (?:the )?{Integer}\b[^.;]{{0,80}}?\b{Unit}|" +
        $@"\b{Integer}(?:\.\d+)? (?:[\w-]+ ){{0,3}}per gate\b|" +
        $@"\b(?:no|none|zero|missing|unknown)\b[^.;]{{0,120}}?\b(?:any|all|each|none) of (?:the )?(?:last )?{Integer} (?:[\w-]+ ){{0,3}}{Unit}",
        Options);
    private static readonly Regex NumericBar = new(
        @"(?:[<>=≤≥]|at least|at most|no more than|no fewer than|fewer than|less than|more than|below|under|exactly|equals?)\s*\d|" +
        @"\d+(?:\.\d+)?%?\s*(?:[<>]=?|[≤≥])\s*[a-z]", Options);

    internal static AuthorBriefDraftCheck Run(string markdown, bool costGoal)
    {
        if (!CostGoalOutcomeMetric.IsCostBrief(markdown, costGoal))
            return new(Name, true, "Not a cost brief.");

        var (metrics, defects) = CostGoalOutcomeMetric.Parse(markdown);
        if (metrics.Count != 0 || defects.Count != 0)
            return new(Name, true, "No lone outcome metric waiver.");

        var premise = string.Join(" ", Section(markdown, "Measured premise"));
        var counts = Regex.Split(Regex.Replace(premise, @"\s+", " "), @"(?<=[.!?])\s+")
            .Where(sentence => LiveCount.IsMatch(sentence)).ToArray();
        if (counts.Length == 0)
            return new(Name, true, "Measured premise states no live count.");

        if (Criteria(markdown).Any(item => Qualifies(item, counts)))
            return new(Name, true, "An Operator criterion re-runs the live measurement with a numeric bar.");

        var waiver = Section(markdown, "Outcome metric").FirstOrDefault(line => Regex.IsMatch(line, @"\bmetric\s*:", Options));
        if (waiver is null)
            return new(Name, true, "No outcome metric declaration.");
        return new(Name, false,
            $"Outcome metric waives the measurement with \"{waiver}\" while Measured premise states \"{counts[0]}\". " +
            "Replace the waiver with a metric from the closed set or add a numbered criterion that runs the candidate build " +
            "against the live ledgers before merge, names the measurement command and numeric bar, " +
            $"and ends with \"{Ownership}\"");
    }

    private static IEnumerable<string> Section(string markdown, string title)
    {
        var inside = false;
        foreach (var (text, _) in AuthorBriefDraftChecks.UnfencedLines(markdown))
        {
            if (text.StartsWith("## ", StringComparison.Ordinal) || text.StartsWith("##\t", StringComparison.Ordinal))
                inside = text[2..].Trim().Equals(title, StringComparison.OrdinalIgnoreCase);
            else if (inside)
                yield return text.Trim();
        }
    }

    private static IEnumerable<string> Criteria(string markdown)
    {
        var lines = new List<string>();
        foreach (var line in Section(markdown, "Acceptance criteria"))
        {
            var number = BriefLint.NumberedLine().Match(line);
            if (number.Success || Regex.IsMatch(line, @"^(?:[-*+]\s|#|>)"))
            {
                if (lines.Count > 0)
                    yield return string.Join(" ", lines);
                lines.Clear();
                if (number.Success)
                    lines.Add(line[number.Length..]);
            }
            else if (lines.Count > 0 && line.Length > 0)
                lines.Add(line);
        }
        if (lines.Count > 0)
            yield return string.Join(" ", lines);
    }

    private static bool Qualifies(string item, string[] counts)
    {
        if (!item.EndsWith(" " + Ownership, StringComparison.Ordinal))
            return false;

        var body = Regex.Replace(item[..^Ownership.Length], @"\s+", " ");
        if (!Regex.IsMatch(body, @"\blive[ -]+(?:ledgers?|data|system|records?|reports?|landings?|gates?)\b|--live\b", Options))
            return false;

        // A command argument can select a sample, but cannot supply the acceptance bar.
        var command = Regex.Match(body,
            @"`[\w./\\:-]+ +[^`]+`|\b(?:run|runs|re-?run|executes?) +[\w./\\:-]+ +(?:[\w-]+ +)*--?[\w-]+", Options);
        if (!command.Success)
            return false;
        var prose = Regex.Replace(body, @"`[^`]* [^`]*`|--[\w-]+=\S+", " ");
        if (!NumericBar.IsMatch(prose))
            return false;

        // Require a measurement term shared with the counted sentence, including CLI subcommands.
        return counts.Any(sentence => Regex.Matches(sentence, @"\b[a-z]{3,}\b", Options)
            .Any(match => IsMeasurementTerm(match.Value) &&
                Regex.IsMatch(body, $@"\b{match.Value.TrimEnd('s')}s?\b", Options)));
    }

    private static bool IsMeasurementTerm(string word) => word.ToLowerInvariant() is not
        ("the" or "for" or "and" or "any" or "recent" or "per" or "last" or "with" or "about" or
         "operator" or "live" or "ledgers" or "reported" or "during" or "one" or "sampling");
}
