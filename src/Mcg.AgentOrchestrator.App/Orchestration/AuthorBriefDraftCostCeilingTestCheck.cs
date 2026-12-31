using System.Text;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftCostCeilingTestCheck
{
    internal const string Name = "cost-ceiling-test";

    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex Numbered = Pattern(@"^(\d+)[.)](?:\s+|$)");
    private static readonly Regex Clauses = Pattern(@"[;!?]|\.(?:\s+|$)|\b(?:but|instead)\b");
    private static readonly Regex Excluded = Pattern(
        @"\b(?:never|do not|does not|must not|don't|avoid|without adding|no new|previously|historically|used to|currently|already|existing tests? (?:asserts?|pins?)|asserted|pinned|raised|edited)\b");
    private static readonly Regex Request = Pattern(
        @"\b(?:add|write|create|introduce|commit|include|require|implement|define|set|enforce|cover|extend|use|keep|must|shall|should)\b");
    private static readonly Regex Artifact = Pattern(
        @"\b(?:tests?|assertions?|constants?|guards?|ratchets?|checks?)\b|\b\w+Tests?\b|\b(?-i:(?:Max|Limit|Ceiling)\w+|MAX_\w+)\b");
    private static readonly Regex Assertion = Pattern(
        @"\b(?:asserts?|pins?|verif(?:y|ies)|ensures?|expects?|proves?|guarantees?|limits?|caps?|bounds?|checks? that)\b");
    private static readonly Regex Edit = Pattern(
        @"\b(?:raise|increase|bump|lift|loosen|tighten|edit|change|update|adjust|set|modify|lower|disable|remove|relax|rewrite|replace|amend|weaken)\b");
    private static readonly Regex Row = Pattern(
        @"\b(?:ceiling|ratchet|budget|cap)\b.{0,40}\b(?:rows?|entries|entry|constants?|enforcement|limits?)\b|\bSourceSizeCeiling\w*|\bexisting\b.{0,30}\bceiling\b");
    private static readonly Regex Quantity = Pattern(
        @"\b(?:launch(?:es|ing)?|git (?:process )?(?:starts?|invocations?|calls?|runs?)|invocations?|" +
        @"(?:prepared|created|provisioned) (?:test )?(?:fixtures?|repos?|repositories|repository)|" +
        @"(?:fixtures?|repos?|repositories|repository) (?:are |is )?(?:prepared|created|provisioned)|" +
        @"(?:file|source) sizes?|size ceilings?|line counts?|lines|bytes?|[kmgt]i?b|durations?|wall (?:clock )?time|elapsed(?: time)?|runtime|ms|milliseconds?|seconds?|minutes?|hours?)\b");
    private static readonly Regex Bound = Pattern(
        @"\b(?:at most|at or below|no more than|no greater than|up to|fewer than|less than|under|below|exactly|equals?|maximum|max|upper bound|ceiling|budget|cap|total|fixed|zero|once|twice|no (?:git starts|launches))\b|[≤<=]");
    private static readonly Regex Minimum = Pattern(@"\b(?:at least|more than|minimum|lower bound|no fewer than|over|above)\b|[>≥]");
    private const string Amount = @"(?:\d+(?:\.\d+)?|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|twenty|hundred|thousand|(?-i:[A-Z][A-Z_0-9]+|[A-Z][a-z]+[A-Z]\w*))";
    private static readonly Regex CountBefore = Pattern(@"\b" + Amount + @"\s+(?:\w+ ){0,2}$");
    private static readonly Regex CountAfter = Pattern(@"^\s*(?:(?:is|of|to|equals?|within|count of|total of)\s+)?" + Amount + @"\b");
    private static readonly Regex CommandCount = Pattern(
        @"(?:`[^`]+`|\bgit\s+[\w-]+|\bcommand)\s+(?:runs?|executes?|is (?:run|invoked|launched))\s+" +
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
            if (number != null && Clauses.Split(item.ToString()).Any(AsksForCeiling))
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

    private static bool AsksForCeiling(string clause)
    {
        var text = clause.Replace("`", "").Replace("**", "").Replace('-', ' ').Trim();
        text = text.Replace(">=", ">");
        if (Excluded.IsMatch(text)) return false;
        if (Edit.IsMatch(text) && Row.IsMatch(text)) return true;
        if (!Assertion.IsMatch(text) && !(Artifact.IsMatch(text) && (Request.IsMatch(text) || text.StartsWith("Test ", StringComparison.OrdinalIgnoreCase))))
            return false;

        if (CommandCount.IsMatch(clause)) return true;

        foreach (Match quantity in Quantity.Matches(text))
        {
            var start = Math.Max(0, quantity.Index - 80);
            var end = Math.Min(text.Length, quantity.Index + quantity.Length + 60);
            var before = text[start..quantity.Index];
            var after = text[(quantity.Index + quantity.Length)..end];
            var context = text[start..end];
            if (Bound.IsMatch(context)) return true;
            if (!Minimum.IsMatch(context) && (CountBefore.IsMatch(before) || CountAfter.IsMatch(after))) return true;
        }
        return false;
    }
}
