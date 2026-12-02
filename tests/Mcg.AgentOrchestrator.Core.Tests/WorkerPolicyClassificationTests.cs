using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

[LiveTreeStructural]
public sealed class WorkerPolicyClassificationTests
{
    private const string WorkerGuidance = "worker-guidance";
    private const string DriverGuidance = "driver-and-operator-guidance";
    private const string LiveEntryPointId = "architecture-and-design-discipline/live-entry-point";
    private const string OperatorMonitoringId = "output-discipline/operator-monitoring";

    // These sections were included in full by the section-level classification.
    private static readonly HashSet<string> SectionLevelPolicySections = new(StringComparer.Ordinal)
    {
        "output-discipline",
        "retry-and-loop-control",
        "repository-rules",
        "architecture-and-design-discipline",
        "diagnosis-discipline",
        "safety"
    };

    private static readonly Regex SectionAnchor = new(@"^<!-- shared-discipline:(?<id>[a-z0-9-]+) -->$");
    private static readonly Regex H2Heading = new(@"^ {0,3}##(?!#)(?:[ \t].*)?$");
    private static readonly Regex AtxHeading = new(@"^ {0,3}#{1,6}(?:[ \t].*)?$");
    private static readonly Regex BlockStart = new(@"^<!-- (?<name>[A-Z-]+):BEGIN -->$");
    private static readonly Regex ListItem = new(@"^(?<indent> {0,3})(?:[-+*]|[0-9]{1,9}[.)])(?=[ \t]|$)");
    private static readonly Regex BlockQuote = new(@"^(?<indent> {0,3})>");
    private static readonly Regex ThematicBreak = new(@"^ {0,3}(?:(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,})$");
    private static readonly Regex CodeFence = new(@"^ {0,3}(?:(?<marker>`{3,})(?<info>[^`]*)|(?<marker>~{3,})(?<info>.*))$");

    [Fact]
    public void WorkerPolicyContainsExactlyTheClassifiedWorkerUnits()
    {
        var (agents, policy, classification) = ReadInputs();
        var violations = Validate(agents, policy, classification);

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData(LiveEntryPointId, "- A new implementation rule requires a classification.")]
    [InlineData("operating-the-goal-loop/worker-build-entry", " - A Developer must record the affected paths before editing.")]
    public void RejectsAnUnclassifiedTopLevelBullet(string precedingUnitId, string unclassified)
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, precedingUnitId);
        var mutatedAgents = agents.Replace(precedingUnit, precedingUnit + unclassified + "\n", StringComparison.Ordinal);

        Assert.Contains($"Unclassified AGENTS.md unit: {unclassified}", Validate(mutatedAgents, policy, classification));
    }

    [Fact]
    public void RejectsAnUnclassifiedIndentedTopLevelBlockQuote()
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, "dogfood-boundary/provider-provisioning");
        const string unclassified = " > A Developer must record the affected paths before editing.";
        var mutatedAgents = agents.Replace(precedingUnit, precedingUnit + unclassified + "\n\n", StringComparison.Ordinal);

        Assert.Contains($"Unclassified AGENTS.md unit: {unclassified}", Validate(mutatedAgents, policy, classification));
    }

    [Fact]
    public void RejectsAnUnclassifiedIndentedTopLevelParagraph()
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, "dogfood-boundary/provider-provisioning");
        const string unclassified = " A Developer must record the affected paths before editing.";
        var mutatedAgents = agents.Replace(precedingUnit, precedingUnit + unclassified + "\n\n", StringComparison.Ordinal);

        Assert.Contains($"Unclassified AGENTS.md unit: {unclassified}", Validate(mutatedAgents, policy, classification));
    }

    [Theory]
    [InlineData("    ")]
    [InlineData("\t")]
    public void RejectsAnUnclassifiedIndentedCodeBlock(string indent)
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, "dogfood-boundary/provider-provisioning");
        var unclassified = indent + "A Developer must record the affected paths before editing.";
        var mutatedAgents = agents.Replace(precedingUnit, precedingUnit + unclassified + "\n\n", StringComparison.Ordinal);

        Assert.Contains($"Unclassified AGENTS.md unit: {unclassified}", Validate(mutatedAgents, policy, classification));
    }

    [Theory]
    [InlineData("    example")]
    [InlineData("\texample\n\n\tanother example")]
    public void RejectsAnUnclassifiedParagraphAfterIndentedCode(string code)
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, "dogfood-boundary/provider-provisioning");
        const string unclassified = "A Developer must record the affected paths before editing.";
        var mutatedAgents = agents.Replace(precedingUnit, precedingUnit + code + "\n" + unclassified + "\n\n", StringComparison.Ordinal);
        var mutatedClassification = JsonNode.Parse(classification)!.AsObject();
        mutatedClassification["units"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "dogfood-boundary/operator-example",
            ["startsWith"] = FirstLine(code),
            ["classification"] = DriverGuidance,
            ["reason"] = "Example for operators."
        });

        var violations = Validate(mutatedAgents, policy, mutatedClassification.ToJsonString());
        Assert.Equal($"Unclassified AGENTS.md unit: {unclassified}", Assert.Single(violations));
    }

    [Fact]
    public void RejectsAnUnclassifiedParagraphImmediatelyAfterHarnessContract()
    {
        var (agents, policy, classification) = ReadInputs();
        const string endMarker = "<!-- HARNESS-COUNTERPART-CONTRACT:END -->";
        const string unclassified = "A Developer must record the affected paths before editing.";
        var markerStart = agents.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(markerStart >= 0);
        var markerEnd = markerStart + endMarker.Length;
        var paragraphStart = agents.IndexOf('\n', markerEnd) + 1;
        Assert.True(paragraphStart > markerEnd);
        var lineEnding = agents[markerEnd..paragraphStart];
        var mutatedAgents = agents.Insert(paragraphStart, unclassified + lineEnding);

        var violations = Validate(mutatedAgents, policy, classification);
        Assert.Equal($"Unclassified AGENTS.md unit: {unclassified}", Assert.Single(violations));
    }

    [Theory]
    [InlineData("### Worker build rule", "A Developer must record the affected paths before editing.")]
    [InlineData("```text", "## A heading inside the fence\n```")]
    [InlineData("***", "")]
    public void RejectsAnUnclassifiedBlockInterruptingAParagraph(string firstLine, string restOfBlock)
    {
        var (agents, policy, classification) = ReadInputs();
        var precedingUnit = ReadUnit(agents, classification, "dogfood-boundary/provider-provisioning");
        var replacement = precedingUnit.TrimEnd('\r', '\n') + "\n" + firstLine + "\n" + restOfBlock + "\n\n";
        var mutatedAgents = agents.Replace(precedingUnit, replacement, StringComparison.Ordinal);

        var violations = Validate(mutatedAgents, policy, classification);
        Assert.Contains($"Unclassified AGENTS.md unit: {firstLine}", violations);
        Assert.DoesNotContain("Unanchored H2 heading: ## A heading inside the fence", violations);
    }

    [Fact]
    public void RejectsARemovedWorkerUnit()
    {
        var (agents, policy, classification) = ReadInputs();
        var unit = ReadUnit(agents, classification, LiveEntryPointId);
        Assert.Contains(unit, policy, StringComparison.Ordinal);
        var mutatedPolicy = policy.Replace(unit, "", StringComparison.Ordinal);

        Assert.Contains($"Worker guidance '{LiveEntryPointId}' is missing or altered.",
            Validate(agents, mutatedPolicy, classification));
    }

    [Fact]
    public void RejectsAnAlteredWorkerUnit()
    {
        var (agents, policy, classification) = ReadInputs();
        var unit = ReadUnit(agents, classification, LiveEntryPointId);
        Assert.Contains(unit, policy, StringComparison.Ordinal);
        var mutatedPolicy = policy.Replace(unit, unit.Insert(2, "Altered guidance: "), StringComparison.Ordinal);

        Assert.Contains($"Worker guidance '{LiveEntryPointId}' is missing or altered.",
            Validate(agents, mutatedPolicy, classification));
    }

    [Fact]
    public void RejectsAnInsertedDriverUnit()
    {
        var (agents, policy, classification) = ReadInputs();
        var unit = ReadUnit(agents, classification, OperatorMonitoringId);
        Assert.DoesNotContain(unit, policy, StringComparison.Ordinal);
        var mutatedPolicy = unit + policy;

        Assert.Contains($"Driver and operator guidance '{OperatorMonitoringId}' appears in the worker policy.",
            Validate(agents, mutatedPolicy, classification));
    }

    private static IReadOnlyList<string> Validate(string agents, string policy, string classification)
    {
        var violations = new List<string>();
        var units = ParseUnits(agents, violations);
        var rules = ReadClassifications(classification);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var classified = new Dictionary<SourceUnit, UnitClassification>();
        foreach (var rule in rules)
        {
            if (!ids.Add(rule.Id))
            {
                violations.Add($"Duplicate unit id '{rule.Id}'.");
            }

            if (string.IsNullOrWhiteSpace(rule.Reason) || rule.Reason.ReplaceLineEndings("") != rule.Reason)
            {
                violations.Add($"'{rule.Id}' must have a one-line classification reason.");
            }

            if (rule.Classification is not (WorkerGuidance or DriverGuidance))
            {
                violations.Add($"'{rule.Id}' has an unknown classification.");
            }

            var matches = units.Where(unit => unit.Text.StartsWith(rule.StartsWith, StringComparison.Ordinal)).ToArray();
            if (string.IsNullOrWhiteSpace(rule.StartsWith) || matches.Length != 1)
            {
                violations.Add($"'{rule.Id}' must identify exactly one source unit. Found {matches.Length} matching units.");
                continue;
            }

            var match = matches[0];
            var idPrefix = match.Section + "/";
            if (!rule.Id.StartsWith(idPrefix, StringComparison.Ordinal) || rule.Id.Length == idPrefix.Length)
            {
                violations.Add($"'{rule.Id}' must begin with '{idPrefix}' followed by a unit name.");
            }

            if (!classified.TryAdd(match, rule))
            {
                violations.Add($"AGENTS.md unit has multiple classifications: {FirstLine(match.Text)}");
            }
        }

        foreach (var unit in units.Where(unit => !classified.ContainsKey(unit)))
        {
            violations.Add($"Unclassified AGENTS.md unit: {FirstLine(unit.Text)}");
        }

        bool IsWorker(SourceUnit unit) =>
            classified.TryGetValue(unit, out var rule) && rule.Classification == WorkerGuidance;

        foreach (var section in units.Where(unit => unit.IsHeading))
        {
            if (IsWorker(section) != units.Any(unit => !unit.IsHeading && unit.Section == section.Section && IsWorker(unit)))
            {
                violations.Add($"The heading for '{section.Section}' must be included exactly when its section contains worker guidance.");
            }
        }

        var workerUnits = units.Where(IsWorker).ToArray();
        var expected = string.Concat(workerUnits.Select(unit => unit.Text));
        if (!string.Equals(expected, policy, StringComparison.Ordinal))
        {
            violations.Add("The policy must equal the verbatim worker units in AGENTS.md source order.");
            foreach (var unit in workerUnits.Where(unit => !policy.Contains(unit.Text, StringComparison.Ordinal)))
            {
                violations.Add($"Worker guidance '{classified[unit].Id}' is missing or altered.");
            }

            foreach (var (unit, rule) in classified.Where(entry => entry.Value.Classification == DriverGuidance))
            {
                var pattern = "^" + Regex.Escape(unit.Text.TrimEnd('\r', '\n')) + @"\r?$";
                if (Regex.IsMatch(policy, pattern, RegexOptions.Multiline) && !Regex.IsMatch(expected, pattern, RegexOptions.Multiline))
                {
                    violations.Add($"Driver and operator guidance '{rule.Id}' appears in the worker policy.");
                }
            }
        }

        var sectionLevelPolicyLength = units
            .Where(unit => SectionLevelPolicySections.Contains(unit.Section))
            .Sum(unit => unit.Text.Length);
        if (policy.Length >= sectionLevelPolicyLength)
        {
            violations.Add($"Worker policy length {policy.Length} must be less than the section-level policy length {sectionLevelPolicyLength}.");
        }

        return violations;
    }

    private static IReadOnlyList<SourceUnit> ParseUnits(string agents, List<string> violations)
    {
        var starts = new List<(int Offset, string Section, bool IsHeading)>();
        var sections = new HashSet<string>(StringComparer.Ordinal);
        var section = "preamble";
        string? pendingHeading = null;
        string? blockEnd = null;
        string? openFence = null;
        var canStartParagraph = true;
        var inIndentedCodeBlock = false;
        var listContentIndent = 0;
        foreach (Match match in Regex.Matches(agents, @"^[^\n]*\n?", RegexOptions.Multiline))
        {
            if (match.Length == 0)
            {
                continue;
            }

            var line = match.Value.TrimEnd('\r', '\n');
            if (blockEnd is not null)
            {
                if (line == blockEnd)
                {
                    blockEnd = null;
                    canStartParagraph = true;
                }

                continue;
            }

            var fence = CodeFence.Match(line);
            var fenceMarker = fence.Groups["marker"].Value;
            if (openFence is not null)
            {
                if (fenceMarker.Length >= openFence.Length && fenceMarker[0] == openFence[0] &&
                    string.IsNullOrWhiteSpace(fence.Groups["info"].Value))
                {
                    openFence = null;
                    canStartParagraph = true;
                }

                continue;
            }

            var blank = string.IsNullOrWhiteSpace(line);
            var leadingIndent = GetLeadingIndent(line);
            if (inIndentedCodeBlock)
            {
                if (blank || leadingIndent >= 4)
                {
                    continue;
                }

                inIndentedCodeBlock = false;
                canStartParagraph = true;
            }

            var isHeading = H2Heading.IsMatch(line);
            if (pendingHeading is not null)
            {
                if (!isHeading)
                {
                    violations.Add($"'{pendingHeading}' must immediately precede an H2 heading.");
                }

                pendingHeading = null;
                if (isHeading)
                {
                    canStartParagraph = true;
                    continue;
                }
            }

            if (isHeading)
            {
                violations.Add($"Unanchored H2 heading: {line}");
            }

            var anchor = SectionAnchor.Match(line);
            if (anchor.Success)
            {
                section = anchor.Groups["id"].Value;
                pendingHeading = section;
                if (!sections.Add(section))
                {
                    violations.Add($"Duplicate shared-discipline anchor '{section}'.");
                }
            }

            var block = BlockStart.Match(line);
            if (block.Success)
            {
                blockEnd = $"<!-- {block.Groups["name"].Value}:END -->";
            }

            var isTopLevelText = !blank &&
                (listContentIndent == 0 || leadingIndent < listContentIndent);
            var isStandaloneBlock = isTopLevelText &&
                (AtxHeading.IsMatch(line) || fence.Success || ThematicBreak.IsMatch(line));
            if (isTopLevelText && fence.Success)
            {
                openFence = fenceMarker;
            }

            var item = ListItem.Match(line);
            var isTopLevelItem = !isStandaloneBlock && item.Success &&
                (listContentIndent == 0 || item.Groups["indent"].Length < listContentIndent);
            var quote = BlockQuote.Match(line);
            var isTopLevelQuote = quote.Success &&
                (listContentIndent == 0 || quote.Groups["indent"].Length < listContentIndent);
            // Indented continuations and trailing blank lines belong to the unit before the next boundary.
            if (anchor.Success || block.Success || isHeading || isStandaloneBlock || isTopLevelItem || isTopLevelQuote ||
                (canStartParagraph && isTopLevelText))
            {
                starts.Add((match.Index, section, anchor.Success));
                listContentIndent = isTopLevelItem ? GetListContentIndent(line, item.Length) : 0;
                inIndentedCodeBlock = leadingIndent >= 4;
            }

            canStartParagraph = blank || isStandaloneBlock;
        }

        if (pendingHeading is not null)
        {
            violations.Add($"'{pendingHeading}' must immediately precede an H2 heading.");
        }

        if (blockEnd is not null)
        {
            violations.Add($"Unclosed AGENTS.md block. Expected '{blockEnd}'.");
        }

        var units = new List<SourceUnit>();
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1].Offset : agents.Length;
            units.Add(new SourceUnit(start.Section, start.IsHeading, agents[start.Offset..end]));
        }

        if (!string.Equals(string.Concat(units.Select(unit => unit.Text)), agents, StringComparison.Ordinal))
        {
            violations.Add("The parsed units must cover all of AGENTS.md.");
        }

        return units;
    }

    private static int GetLeadingIndent(string line)
    {
        var indent = 0;
        foreach (var character in line)
        {
            switch (character)
            {
                case ' ':
                    indent++;
                    break;
                case '\t':
                    indent += 4 - indent % 4;
                    break;
                default:
                    return indent;
            }
        }

        return indent;
    }

    private static int GetListContentIndent(string line, int markerEnd)
    {
        var contentIndent = markerEnd;
        for (var i = markerEnd; i < line.Length; i++)
        {
            switch (line[i])
            {
                case ' ':
                    contentIndent++;
                    break;
                case '\t':
                    contentIndent += 4 - contentIndent % 4;
                    break;
                default:
                    return contentIndent - markerEnd <= 4 ? contentIndent : markerEnd + 1;
            }
        }

        return markerEnd + 1;
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd('\r');

    private static IReadOnlyList<UnitClassification> ReadClassifications(string classification)
    {
        using var document = JsonDocument.Parse(classification);
        return document.RootElement.GetProperty("units").EnumerateArray()
            .Select(rule => new UnitClassification(
                rule.GetProperty("id").GetString() ?? "",
                rule.GetProperty("startsWith").GetString() ?? "",
                rule.GetProperty("classification").GetString() ?? "",
                rule.GetProperty("reason").GetString() ?? ""))
            .ToArray();
    }

    private static string ReadUnit(string agents, string classification, string id)
    {
        var rule = Assert.Single(ReadClassifications(classification), rule => rule.Id == id);
        var violations = new List<string>();
        var units = ParseUnits(agents, violations);
        Assert.Empty(violations);
        return Assert.Single(units, unit => unit.Text.StartsWith(rule.StartsWith, StringComparison.Ordinal)).Text;
    }

    private static (string Agents, string Policy, string Classification) ReadInputs()
    {
        var root = FindRepositoryRoot();
        return (
            File.ReadAllText(Path.Combine(root, "AGENTS.md"), Encoding.UTF8),
            File.ReadAllText(Path.Combine(root, "docs", "worker-policy.md"), Encoding.UTF8),
            File.ReadAllText(Path.Combine(root, "docs", "worker-policy-classification.json"), Encoding.UTF8));
    }

    private sealed record SourceUnit(string Section, bool IsHeading, string Text);
    private sealed record UnitClassification(string Id, string StartsWith, string Classification, string Reason);

    private static string FindRepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        if (VerifiedRepositoryRoot.TryGetVerifiedRoot(out var verifiedRoot))
        {
            return verifiedRoot;
        }

        for (var directory = new DirectoryInfo(Path.GetDirectoryName(sourceFilePath)!);
             directory is not null;
             directory = directory.Parent)
        {
            var gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate the repository from '{sourceFilePath}'.");
    }
}
