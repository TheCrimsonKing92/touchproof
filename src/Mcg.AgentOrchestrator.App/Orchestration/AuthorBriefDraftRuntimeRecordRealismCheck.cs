using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AuthorBriefDraftRuntimeRecordRealismCheck
{
    internal const string Name = "runtime-record-realism";

    // Established reader and command names also identify the data source in filed briefs.
    private static readonly (string Name, Regex Alias)[] Roots =
    [
        ("acceptance-gate-attempts", Pattern(@"\b(?:acceptance-gate-attempts|AcceptanceGateAttempt\w*|\w*GateStats\w*|gate-stats|gate (?:results?|attempts?)|per-attempt result files)\b")),
        ("conduct-events", Pattern(@"\bconduct-events\b")),
        ("cost-goal-outcomes", Pattern(@"\b(?:cost-goal[- ]outcomes?|CostGoalOutcome\w*)\b")),
        ("goal-events", Pattern(@"\b(?:goal-events|GoalLifecycleEvents?)\b")),
        ("operator-intents", Pattern(@"\b(?:operator-intents|OperatorIntentStore|operator[- ]intent store)\b"))
    ];

    private const string OperationNoun = @"reports?|replays?|scorers?|census(?:es)?";
    private static readonly Regex Operation = Pattern(
        $@"\b(?:{OperationNoun}|back[- ]scor\w*|gate-stats)\b|(?-i:\b\w*(?:Report|Replay|Scorer?|Census|Stats)\w*\b)");
    private const string ChangeVerb = @"(?:add|adjust|build|change|create|enhance|extend|give|implement|introduce|make|modify|replace|revise|support|update|wire)";
    private static readonly Regex Change = Pattern(
        $@"^(?:(?:in|for|to)\b(?:\x60[^\x60]+\x60|\.(?!\s)|[^,.!?\x60]){{1,180}},\s*)?{ChangeVerb}\b");
    private static readonly Regex TestItem = Pattern(
        @"^(?:(?:add|extend|update|rewrite)\s+(?:(?:a|the|new|existing)\s+)*tests?\b|in \x60tests[/\\])");
    private static readonly Regex OperationLabel = Pattern(
        $@"\x60(?<id>[\w-]+)\x60|\b(?<id>[\w-]+[ \t]+(?:{OperationNoun}))\b");
    private static readonly Regex GenericLabel = Pattern(
        $@"^(?:the|a|an|new|existing|record|runtime|this|that)[ \t]+(?:{OperationNoun})$");
    private const string CoordinatedOperation = $@"(?:a|an|the)\s+(?:[\w-]+\s+){{0,3}}(?:{OperationNoun})\b";
    private static readonly Regex OperationClauseSeparator = Pattern($@"\s+and\s+(?={ChangeVerb}\b|{CoordinatedOperation})");
    private static readonly Regex CoordinatedOperationStart = Pattern($@"^{CoordinatedOperation}");
    // A plural possessive can have a parenthetical before the word it modifies.
    // After whitespace, require a text boundary after any trailing punctuation so './path' starts a new span.
    private static readonly Regex CriterionClauseToken = Pattern(
        @"(?<!\x60)(?<ticks>\x60+)(?!\x60).*?(?<!\x60)\k<ticks>(?!\x60)|" +
        @"\x22(?:\\.|[^\x22\\])*\x22|“[^”]*”|" +
        @"(?<!\w)'(?:\\.|[^'\\]|(?<=\w)'(?=\w)|(?<=\ws)'(?=\s+(?:\([^()']*\)\s+)?\w))*" +
        @"(?:(?<!\s)'(?!\w)|'(?=[.,;:!?)}\]]*(?:\s|$)))|" +
        @"‘(?:[^‘’]|(?<=\w)’(?=\w)|(?<=\ws)’(?!\w))*’(?!\w)|" +
        @"(?<separator>;\x20|(?<=[.!?])\s+)");
    private static readonly Regex BuildStatementSeparator = Pattern(@";\s+|(?<=[.!?])\s+");
    private static readonly Regex InputContinuation = Pattern(@"^it\s+(?:reads|loads|queries|scans|processes|consumes)\b");
    private static readonly Regex HistoricalInputAside = Pattern(
        $@"\([^()]*\b(?:(?:legacy|previous|prior|old|original|former)\s+(?:[\w-]+\s+){{0,3}}(?:{OperationNoun})\s+|(?:previously|formerly|historically)\s+)" +
        @"(?:(?:had|has|have)\s+)?(?:already\s+)?(?:used|read|loaded|queried|scanned|processed|consumed|ran over)\b[^()]*\)");
    private static readonly Regex Heading = Pattern(@"^#{1,6}[ \t]+(?<title>.*?)[ \t]*#*$");
    private static readonly Regex NumberedItem = Pattern(@"^[0-9]+[.)][ \t]+(?<text>\S.*)$");
    private static readonly Regex Bullet = Pattern(@"^[-*+•][ \t]+");

    private static readonly Regex CommittedFixture = Pattern(
        @"\bcommitted\b.{0,50}\bfixture\b|\bfixture\b.{0,80}\b(?:committed|checked in|versioned)\b");
    private static readonly Regex LiveCapture = Pattern(
        @"\b(?:captured|exported|sampled)\s+from\s+(?:the\s+)?live (?:store|runtime (?:store|records))\b");
    private static readonly Regex CaptureCommand = Pattern(
        @"\b(?:capture|export) command\b[^.;]{0,50}\x60[^\x60\s]+\s+[^\x60\n]+\x60|\b(?:capture|export) (?:the fixture )?(?:with|using|by running)\s+\x60[^\x60\s]+\s+[^\x60\n]+\x60");
    private static readonly Regex KindCensus = Pattern(
        @"\b(?:census|inventory|counts?)\b.{0,50}\b(?:every|all|each)\s+(?:live\s+)?record kinds?\b|\b(?:complete|full) (?:record[- ]kind |kind )census\b");
    private static readonly Regex DefaultWindow = Pattern(@"\bdefault (?:[\w-]+\s+){0,3}window\b");
    private static readonly Regex PremiseCases = Pattern(@"\b(?:premise (?:cases?|records?)|(?:cases?|records?) (?:counted|named) in the premise)\b");
    private static readonly Regex CaseCoverage = Pattern(
        @"\b(?:include[sd]?|contain[sd]?|cover[sd]?|capture[sd]?)\b[^.;]{0,100}\b(?:all|each|every|[1-9][0-9]*|K)\b[^.;]{0,60}\b(?:premise |motivating )?(?:cases?|records?)\b");
    private static readonly Regex DecisionBar = Pattern(
        @"\b(?:at least\s+(?<count>[1-9][0-9]*|K)\s+of\s+(?:the\s+)?\k<count>\b|all|every|each)\b" +
        @"[^.;]{0,120}?\b(?:premise|cases?|records?)\b[^.;]{0,80}?\b(?:reach(?:es)?|receive[sd]?|produce[sd]?)\s+(?:a\s+)?(?:non[- ]skip\s+)?decisions?\b");
    private static readonly Regex FixtureIdentity = Pattern(
        @"\bfixture\s+(?:(?:at|named|called)\s+)?\x60(?<id>[^\x60\s]+)\x60|\bfixture\s+(?:(?:at|named|called)\s+)?(?<id>[\w./\\-]+[/\\][\w./\\-]+)|\x60(?<id>[^\x60\s]+)\x60\s+fixture\b");
    private static readonly Regex SameFixture = Pattern(@"\b(?:the|that|this)\s+(?:(?:same|committed|captured|live[- ]store)\s+)*fixture\b");
    private static readonly Regex FixtureRun = Pattern(
        $@"\b(?:runs?|running|execut(?:e|es|ing)|{OperationNoun})\b[^.;]{{0,100}}\b(?:on|over|against|using)\b[^.;]{{0,50}}\bfixture\b");

    private const string WallTime = @"(?:wall[- ](?:clock[- ])?time|elapsed (?:wall[- ])?time)";
    private const string TempBytes = @"(?:temp(?:orary)?[- ](?:bytes|(?:disk|storage)(?: usage)?))";
    private static readonly Regex WallTimeBound = UpperBound(WallTime, @"ms|milliseconds?|s|sec|seconds?|min|minutes?|h|hours?");
    private static readonly Regex TempBytesBound = UpperBound(TempBytes, @"B|bytes?|[KMGT]i?B");

    private const string RecordId = @"(?:\x60?[0-9a-f]{8,32}\x60?(?!\w)|\x60[^\x60\s]*[/\\][^\x60\s]+\x60)";
    private const string RecordList = $@"{RecordId}(?:\s*(?:,\s*(?:and\s+)?|\band\s+){RecordId})*";
    private static readonly Regex NamedRecords = Pattern(
        $@"\b(?:records?|live attempts?)\s*(?:[:(]\s*)?(?<ids>{RecordList})");
    private static readonly Regex RecordIdentifier = Pattern(RecordId);
    private const string NamedRecordDescription = @"\b(?:(?:the )?(?:named|listed|enumerated) (?:live )?records?|(?:the |these |those )?(?:live )?records? (?:named|listed) in the premise)\b";
    private const string RecordChangeTarget = $@"(?:(?<description>{NamedRecordDescription})|(?<ids>{RecordList}))";
    private const string RecordChangeEnd = @"(?=$|[.,;:!?]|\s+(?:with|to|from|using|by|as|so)\b)";
    private static readonly Regex RecordChange = Pattern(
        @"^\s*(?:(?:verify|assert|confirm|check|ensure|demonstrate|show)(?:\s+that)?\s+)?(?:" +
        $@"(?:chang(?:e|es)|updat(?:e|es)|re-?scor(?:e|es)|recovers?|transitions?)\s+{RecordChangeTarget}" +
        $@"|{RecordChangeTarget}\s+(?:(?:must|will|shall)\s+)?" +
        @"(?:(?:is|are|be)\s+(?:changed|updated|re-?scored|recovered|transitioned)|(?:changes?|transitions?|becomes?)))" +
        RecordChangeEnd);
    private static readonly Regex Unchanged = Pattern(
        @"\b(?:unchanged|no change|remain(?:s)? the same|(?:not|never|may|can)\s+(?:\w+\s+){0,2}(?:change|update|re-?score|transition))\b");

    internal static AuthorBriefDraftCheck Run(string markdown) =>
        Evaluate(markdown) ?? new(Name, true, "No build item changes a report, replay, scorer or census over a runtime record root.");

    internal static IReadOnlyList<AuthorBriefDraftCheck> ApplicableChecks(string markdown) =>
        Evaluate(markdown) is { } check ? [check] : [];

    private static AuthorBriefDraftCheck? Evaluate(string markdown)
    {
        var text = markdown.ReplaceLineEndings("\n");
        var lines = AuthorBriefDraftChecks.UnfencedLines(text)
            .Where(line => !line.Text.StartsWith('>'))
            .Select(line => (line.Text, Indent: Indentation(text, line.Index)))
            .ToArray();
        var operations = ReadItems(lines, "What to build")
            .SelectMany((item, index) => ReadOperations(item, index + 1))
            .ToArray();
        if (operations.Length == 0)
            return null;

        var criteria = ReadItems(lines, "Acceptance criteria").ToArray();
        var missing = new List<string>();
        foreach (var item in operations)
        {
            var relevant = criteria.Where(criterion => Covers(criterion, item, operations)).ToArray();
            var captures = relevant.Where(criterion => FixtureIdentity.IsMatch(criterion) && LiveCapture.IsMatch(criterion)).ToArray();
            var realism = captures.Where(IsRealism).ToArray();
            var scope = operations.Length == 1 ? "" : $" for build item {item.Number}";
            if (realism.Length == 0)
                missing.Add($"realism{scope} (committed live-store fixture, capture command, complete default-window kind census, and decisions for all premise cases)");

            var cost = relevant.Where(IsCostBound).ToArray();
            if (!cost.Any(bound => UsesSameFixture(bound, realism.Length > 0 ? realism : captures)))
                missing.Add($"cost-bound{scope} (separate wall-time and temp-bytes limits on the captured fixture)");
        }

        var premise = BoardFillVerifierContract.Premise(string.Join('\n', lines.Select(line => line.Text)));
        var namedRecords = NamedRecords.Matches(premise)
            .SelectMany(match => RecordIdentifier.Matches(match.Groups["ids"].Value))
            .Select(match => match.Value.Trim('\u0060')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (namedRecords.Length > 0 && !criteria.Any(criterion => RequiresRecordChange(criterion, namedRecords)))
            missing.Add("named-records (require the specific motivating records to change as intended)");

        var roots = Roots.Select(root => root.Name)
            .Where(root => operations.Any(item => item.Roots.Contains(root)));
        var detail = $"Build items read runtime record roots: {string.Join(", ", roots)}.";
        return new(Name, missing.Count == 0, missing.Count == 0 ? detail : $"{detail} Missing: {string.Join(", ", missing.Distinct())}.");
    }

    private static IEnumerable<BuildItem> ReadOperations(string item, int number)
    {
        var statements = BuildStatementSeparator.Split(HistoricalInputAside.Replace(item, ""));
        for (var index = 0; index < statements.Length; index++)
        {
            var statement = statements[index];
            if (!Change.IsMatch(statement) || TestItem.IsMatch(statement))
                continue;

            var clauses = OperationClauseSeparator.Split(statement);
            for (var position = 0; position < clauses.Length; position++)
            {
                var text = clauses[position];
                if (!Operation.IsMatch(text) || TestItem.IsMatch(text) ||
                    (position > 0 && !Change.IsMatch(text) && !CoordinatedOperationStart.IsMatch(text)))
                    continue;

                if (clauses.Length == 1 && index + 1 < statements.Length && InputContinuation.IsMatch(statements[index + 1]))
                    text += " " + OperationClauseSeparator.Split(statements[index + 1], 2)[0];

                var roots = GetRoots(text);
                if (roots.Length > 0)
                    yield return new(number, text, roots);
            }
        }
    }

    private static string[] GetRoots(string text) =>
        Roots.Where(root => root.Alias.IsMatch(text)).Select(root => root.Name).ToArray();

    private static bool IsRealism(string criterion) =>
        CommittedFixture.IsMatch(criterion) && CaptureCommand.IsMatch(criterion) &&
        KindCensus.IsMatch(criterion) && DefaultWindow.IsMatch(criterion) &&
        PremiseCases.IsMatch(criterion) && CaseCoverage.IsMatch(criterion) && DecisionBar.IsMatch(criterion);

    private static bool IsCostBound(string criterion)
    {
        var prose = criterion.Replace("**", "").Replace("\u0060", "");
        return FixtureRun.IsMatch(criterion) && WallTimeBound.IsMatch(prose) && TempBytesBound.IsMatch(prose);
    }

    private static bool UsesSameFixture(string bound, string[] realism)
    {
        var namedFixture = FixtureIdentity.Match(bound).Groups["id"].Value;
        if (namedFixture.Length == 0 && !SameFixture.IsMatch(bound))
            return false;

        var fixtureNames = realism.Where(criterion => criterion != bound)
            .Select(criterion => FixtureIdentity.Match(criterion).Groups["id"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return namedFixture.Length == 0
            ? fixtureNames.Length == 1
            : fixtureNames.Contains(namedFixture, StringComparer.OrdinalIgnoreCase);
    }

    private static bool RequiresRecordChange(string criterion, string[] records) =>
        ReadCriterionClauses(criterion).Any(clause =>
            !Unchanged.IsMatch(clause) && RecordChange.Matches(clause).Any(match =>
                match.Groups["description"].Success || records.All(record => ContainsIdentity(match.Groups["ids"].Value, record))));

    private static IEnumerable<string> ReadCriterionClauses(string criterion)
    {
        var start = 0;
        // Ignore separators inside inline code and quotations while preserving the original clause text.
        foreach (Match token in CriterionClauseToken.Matches(criterion))
        {
            if (!token.Groups["separator"].Success)
                continue;

            yield return criterion[start..token.Index];
            start = token.Index + token.Length;
        }

        yield return criterion[start..];
    }

    private static bool Covers(string criterion, BuildItem item, BuildItem[] operations)
    {
        var shared = operations.Length == 2 ? "all|each|every|both" : "all|each|every";
        if (operations.Length == 1 ||
            Pattern($@"\bbuild item {item.Number}\b").IsMatch(criterion) ||
            Pattern($@"\b(?:{shared})\s+(?:{OperationNoun}|operations|build items)\b").IsMatch(criterion))
            return true;

        if (item.Roots.All(name => Roots.Single(root => root.Name == name).Alias.IsMatch(criterion)) &&
            !operations.Any(other => other != item && other.Roots.Intersect(item.Roots).Any()))
            return true;

        return OperationLabel.Matches(item.Text).Select(match => match.Groups["id"].Value)
            .Where(label => !Roots.Any(root => root.Name.Equals(label, StringComparison.OrdinalIgnoreCase)) &&
                !GenericLabel.IsMatch(label))
            .Any(label => ContainsIdentity(criterion, label));
    }

    private static bool ContainsIdentity(string text, string identity) =>
        Pattern($@"(?<![\w./\\-]){Regex.Escape(identity)}(?![\w/\\-])").IsMatch(text);

    private static IEnumerable<string> ReadItems((string Text, int Indent)[] lines, string section)
    {
        var start = Array.FindIndex(lines, line => IsSection(line.Text, section));
        if (start < 0)
            yield break;

        string? item = null;
        int? listIndent = null;
        var continuationIndent = 0;
        var afterBlank = false;
        foreach (var (line, indent) in lines.Skip(start + 1))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) ||
                (section == "Acceptance criteria" && IsSection(line, "Operating instructions")))
                break;

            var numbered = NumberedItem.Match(line);
            if (numbered.Success && (listIndent is null || indent <= listIndent))
            {
                if (item is not null)
                    yield return item;
                item = numbered.Groups["text"].Value;
                listIndent = indent;
                continuationIndent = indent + numbered.Groups["text"].Index;
            }
            else if (item is not null && line.Length > 0)
            {
                if (indent >= continuationIndent + 4)
                    continue;
                if (indent > listIndent || (section == "What to build" && !afterBlank &&
                    !Bullet.IsMatch(line) && !Heading.IsMatch(line)))
                    item += " " + line.Trim();
                else
                {
                    yield return item;
                    item = null;
                }
            }
            afterBlank = line.Length == 0;
        }
        if (item is not null)
            yield return item;
    }

    private static bool IsSection(string line, string section) =>
        (line.StartsWith("## ", StringComparison.Ordinal) &&
            Heading.Match(line).Groups["title"].Value.Trim().Equals(section, StringComparison.OrdinalIgnoreCase)) ||
        line.TrimEnd(':', ' ').Equals(section, StringComparison.OrdinalIgnoreCase);

    private static int Indentation(string text, int index)
    {
        var column = 0;
        while (index < text.Length && text[index] is ' ' or '\t')
            column += text[index++] == '\t' ? 4 - column % 4 : 1;
        return column;
    }

    private static Regex UpperBound(string metric, string unit)
    {
        const string upper = @"(?:<=|≤|<|at most|no more than|under|within|up to|maximum(?: of)?|limit(?:ed)?(?: of| to|:))";
        var amount = $@"\d+(?:\.\d+)?\s*(?:{unit})\b";
        return Pattern($@"\b{metric}\b\s*(?:usage\s+)?(?:must be\s+|is\s+|of\s+|to\s+)?{upper}\s*{amount}|" +
            $@"{upper}\s*{amount}\s+(?:of\s+)?{metric}\b");
    }

    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record BuildItem(int Number, string Text, string[] Roots);
}
