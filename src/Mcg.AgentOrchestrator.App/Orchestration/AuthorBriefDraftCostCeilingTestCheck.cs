using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftCostCeilingTestCheck
{
    internal const string Name = "cost-ceiling-test";

    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Numbered = Pattern(@"^(\d+)[.)](?:\s+|$)");
    private static readonly Regex Clauses = Pattern(
        @"[;!?]|\.(?:\s+|$)|\b(?:but|instead|in favou?r of)\b|,\s+(?:and |then )|" +
        @"(?:\band |,\s+)(assert|add|pin|write|create|introduce|verify|ensure|commit|require|define|enforce|raise|bump|lift|loosen|relax)\b");
    private static readonly Regex Excluded = Pattern(
        @"^(?:(?:the |a |an )?(?:existing |previous |committed )?(?:\w*tests?|code|implementation|criterion|draft|author) )?" +
        @"(?:never|do not|does not|must not|should not|don't|avoid|without adding|no new|previously|historically|used to|currently|already|" +
        @"asserted|pinned|raised|edited|added|was|were)\b|^(?:the )?existing tests? (?:asserts?|pins?)\b");
    private static readonly Regex Request = Pattern(
        @"\b(?:add|write|create|introduce|commit|include|require|implement|define|set|enforce|cover|extend|use|keep|must|shall|should)\b");
    private static readonly Regex Artifact = Pattern(
        @"\b(?:tests?|assertions?|constants?|guards?|ratchets?|checks?)\b|\b\w+Tests?\b|\b(?-i:(?:Max|Limit|Ceiling)\w+|MAX_\w+)\b");
    private static readonly Regex Assertion = Pattern(
        @"\b(?:assert(?:s|ing)?|pins?|verif(?:y|ies)|ensures?|expects?|proves?|guarantees?|limits?|caps?|bounds?|checks? that)\b");
    private const string Raise = @"\b(?:raise|increase|bump|lift|loosen|relax)\b";
    private static readonly Regex Edit = Pattern(
        Raise + @"|\b(?:tighten|edit|change|update|adjust|set|modify|lower|disable|remove|rewrite|replace|amend|weaken)\b");
    private static readonly Regex RaiseCeiling = Pattern(Raise + @" .*\b(?:ceiling|ratchet)\b");
    private static readonly Regex SourceOrSize = Pattern(@"\w\.(?:cs|fs|vb|ps1|js|ts|py|cpp|h|java|go|rs)\b|\b[\d,]+ (?:lines?|bytes?|[kmgt]i?b)\b");
    private static readonly Regex Row = Pattern(
        @"\b(?:ceiling|ratchet|budget|cap)\b.{0,40}\b(?:rows?|entries|entry|constants?|enforcement|limits?)\b|" +
        @"\bSourceSize(?:Ceiling|Ratchet)\w*|\bexisting\b.{0,30}\bceiling\b|\bsize (?:ceiling|ratchet)\b|\bin the ratchet\b");
    private static readonly Regex Description = Pattern(
        @"^(?:delete|remove|retire) (?:the |a |an )?(?:existing |old )?(?:\w*tests?|assertions?|pins?|constants?)\b|^(?:the )?existing\b|,\s+which\b");
    private static readonly Regex Preparation = Pattern(
        @"\b(?:(?:prepar|creat)(?:e[sd]?|ing)|provision(?:s|ed|ing)?)\b");
    private static readonly Regex Fixture = Pattern(@"\b(?:fixtures?|repos?|repositories|repository)\b");
    private static readonly Regex Quantity = Pattern(
        @"\b(?:launch(?:es|ing)?|git (?:process )?(?:starts?|invocations?|calls?|runs?|launches)|invocations?|" +
        @"(?:file|source) sizes?|size ceilings?|line counts?|bytes?|[kmgt]i?b|durations?|wall (?:clock )?time|elapsed(?: time)?|runtime|ms|milliseconds?|seconds?|minutes?|hours?)\b");
    private const string Comparison = @"(?:\b(?:at most|at or below|no greater than|fewer than|less than)\b|≤|<=?)";
    private const string Bound = @"(?:\b(?:up to|exactly|equals?|maximum|max|upper bound|ceiling|budget|cap|total|fixed)\b|==?)";
    private static readonly Regex Minimum = Pattern(@"\b(?:at least|more than|minimum|lower bound|no fewer than|over|above)\b\s*$|[>≥]\s*$");
    private const string Number = @"(?:\d+(?:\.\d+)?|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|hundred|thousand)";
    private const string NamedLimit = @"(?-i:(?:Max|Limit|Ceiling)\w+)";
    private const string Count = @"(?:" + Number + @"|(?-i:[A-Z][A-Z_0-9]*_[A-Z_0-9]+)|" + NamedLimit + ")";
    // In ambiguous positions an environment name such as GIT_DIR can describe the launch context.
    private const string LimitCount = @"(?:" + Number + "|" + NamedLimit + @"|(?-i:MAX_[A-Z_0-9]+|[A-Z][A-Z_0-9]*_(?:MAX|LIMIT|BUDGET|CEILING|CAP)))";
    private static string BoundWithCount(string separator) =>
        "(?:" + Bound + separator + Count + @"|\b(?:under|below)\b" + separator + LimitCount + ")";
    // A runner name or CLI acronym only denotes an amount behind an explicit comparison.
    private const string Amount = @"(?:" + Count + @"|(?-i:[A-Z][A-Z_0-9]*|[A-Z][a-z]+[A-Z]\w*))";
    private static readonly Regex CountBefore = Pattern(
        @"(?:\b" + LimitCount + @"\s+(?:total |process |source |code |cold |warm |fixture |test |additional |cached |new ){0,3}|" +
        @"(?:" + Comparison + @"\s*(?:of\s+)?" + Amount + "|" + BoundWithCount(@"\s*(?:of\s+)?") + @")\s+(?:\w+ ){0,3})$");
    private const string ModifierGap = @"(?<gap>(?:[\p{L}_]\w* ){0,3})";
    private static readonly Regex GapBoundary = Pattern(@"\b(?:per|for each|at least|more than|minimum|over|above|under|below|than|after|when)\b|\b" + Count + @"\b");
    private const string PredicateLink = @"(?:is|are|(?:(?:must|should|shall) )?(?:be|stays?|remains?)|(?:(?:do|does|must|should) not )?exceeds?|count of|total of)\s+";
    private const string Preposition = @"(?:of|to|within)\s+";
    private const string Link = "(?:" + PredicateLink + "|" + Preposition + ")";
    private static readonly Regex CountAfter = Pattern(
        @"^\s*(?:for the )?(?:" + ModifierGap + Preposition + LimitCount + @"\b|" +
        "(?:" + ModifierGap + PredicateLink + ")?" + Count + @"\b|" +
        "(?:" + ModifierGap + Link + @")?(?:(?:at most|exactly|up to)\s+)?(?:once|twice)\b|" +
        ModifierGap + "(?:" + Link + ")?(?:" + Comparison + @"(?:\s+(?:of|is|to))?\s*" + Amount + "|" +
        BoundWithCount(@"(?:\s+(?:of|is|to))?\s*") + @")\b)");
    private static readonly Regex QualifiedOnce = Pattern(@"\b(?:at most|no more than|exactly|up to|only)\s+once$");
    private static readonly Regex CountContinuation = Pattern(
        @"^\s*(?:$|,|(?:per|for|in|on|during|across|when|if|and|or|then|at|after|before|within|by|until|from|with)\b)");
    private static readonly Regex AtLeastCondition = Pattern(@"^\s*at\s+least\b");
    private const string LimitNoun = @"(?:count|budget|ceiling|cap|upper bound)";
    private static readonly Regex LimitBefore = Pattern(@"\b" + LimitNoun + @" (?:on|for|of) " + ModifierGap + "$");
    private static readonly Regex LimitAfter = Pattern(@"^\s*" + LimitNoun + @"\b");
    private static readonly Regex LineAmount = Pattern(@"\b" + Count + @" lines\b");
    private static readonly Regex CommandCount = Pattern(
        @"(?:(?:`[^`]+`|\bgit\s+[\w-]+|\bcommand)\s+(?:runs?|executes?|is (?:run|invoked|launched))|\blaunch(?:es)?\s+`[^`]+`)\s+" +
        @"(?:(?:at most|no more than|exactly|up to)\s+)?(?:once|twice|" + Amount + @"\s+times?)\b");

    internal static AuthorBriefDraftCheck Run(string markdown)
    {
        var offenders = new List<string>();
        var item = new StringBuilder();
        string? section = null;
        string? number = null;
        var hasMetric = false;
        var indent = int.MaxValue;
        var lines = markdown.ReplaceLineEndings("\n");

        void FinishItem()
        {
            if (number != null && AsksForCeilingInItem(item.ToString()))
                offenders.Add($"{section} {number}");
            item.Clear();
            number = null;
        }

        foreach (var (line, index) in AuthorBriefDraftChecks.UnfencedLines(lines))
        {
            if (line.StartsWith('#'))
            {
                FinishItem();
                indent = int.MaxValue;
                var heading = line.Trim('#', ' ', '\t', ':').ToLowerInvariant();
                section = heading switch
                {
                    "acceptance criteria" => "criterion",
                    "what to build" => "build item",
                    _ => null
                };
                hasMetric |= heading == "outcome metric";
                continue;
            }

            if (section == null) continue;
            var marker = Numbered.Match(line);
            if (marker.Success)
            {
                var depth = lines.AsSpan(index).Length - lines.AsSpan(index).TrimStart().Length;
                if (depth <= indent)
                {
                    FinishItem();
                    indent = depth;
                    number = marker.Groups[1].Value;
                }
            }
            if (number != null) item.Append(' ').Append(line[marker.Length..].Trim());
        }
        FinishItem();

        if (offenders.Count == 0) return new(Name, true, "No cost ceiling tests or ceiling edits requested.");
        var remedy = hasMetric
            ? "The outcome metric already measures the result from recorded data."
            : $"Use one of the closed-set outcome metrics ({string.Join(", ", CostGoalOutcomeMetric.MetricNames)}) under ## Outcome metric or declare `metric: none; reason: <why>`.";
        return new(Name, false, $"Remove cost assertions or ceiling edits from {string.Join(", ", offenders)}. {remedy}");
    }

    private static bool AsksForCeilingInItem(string item)
    {
        var start = 0;
        foreach (Match separator in Clauses.Matches(item))
        {
            if (AsksForCeiling(item[start..separator.Index])) return true;
            // In "remove ... and assert ...", the verb belongs to the next request.
            var verb = separator.Groups[1];
            start = verb.Success ? verb.Index : separator.Index + separator.Length;
        }
        return AsksForCeiling(item[start..]);
    }

    private static bool AsksForCeiling(string clause)
    {
        var text = clause.Replace("`", "").Replace("**", "").Replace('-', ' ').Trim();
        text = text.Replace(">=", ">").Replace("no more than", "at most", StringComparison.OrdinalIgnoreCase);
        text = text.Replace("not more than", "at most", StringComparison.OrdinalIgnoreCase);
        if (Excluded.IsMatch(text)) return false;
        if (Edit.IsMatch(text) && Row.IsMatch(text)) return true;
        if (RaiseCeiling.IsMatch(text) && SourceOrSize.IsMatch(text)) return true;
        var description = Description.Match(text);
        if (description.Success && !Request.IsMatch(text[..description.Index]))
            text = text[..description.Index];
        if (!Assertion.IsMatch(text) && !(Artifact.IsMatch(text) && (Request.IsMatch(text) || text.StartsWith("Test ", StringComparison.OrdinalIgnoreCase))))
            return false;

        foreach (Match command in CommandCount.Matches(clause))
            if (IsCount(command, clause)) return true;
        foreach (Match lines in LineAmount.Matches(text))
            if (!Minimum.IsMatch(text[..lines.Index])) return true;

        var quantities = Quantity.Matches(text).Cast<Match>();
        if (Preparation.IsMatch(text)) quantities = quantities.Concat(Fixture.Matches(text).Cast<Match>());
        foreach (var quantity in quantities)
        {
            var start = Math.Max(0, quantity.Index - 80);
            var end = Math.Min(text.Length, quantity.Index + quantity.Length + 100);
            var before = text[start..quantity.Index];
            var after = text[(quantity.Index + quantity.Length)..end];
            var count = CountBefore.Match(before);
            if (LimitAfter.IsMatch(after) || Attached(LimitBefore.Match(before)) ||
                (count.Success && !Minimum.IsMatch(before[..count.Index]))) return true;
            var following = CountAfter.Match(after);
            if (Attached(following) && IsCount(following, after)) return true;
        }
        return false;
    }

    private static bool IsCount(Match match, string text)
    {
        var end = match.Index + match.Length;
        if (!match.Value.EndsWith("once", StringComparison.OrdinalIgnoreCase) || QualifiedOnce.IsMatch(text[..end]))
            return true;
        var continuation = text[end..];
        return CountContinuation.IsMatch(continuation) && !AtLeastCondition.IsMatch(continuation);
    }

    private static bool Attached(Match match) =>
        match.Success && !GapBoundary.IsMatch(match.Groups["gap"].Value);
}
