using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static WorkerSpecificationDeliveryTests;

public sealed class DeveloperPackageFactUniquenessTests
{
    private const string ObjectiveIdentity = "goal/objective.md";
    private const string ObjectiveProjection = "goal/current-objective.md";
    private const string SpecificationIdentity = "goal/refined-spec.json";
    private const string SpecificationProjection = "goal/current-specification.json";
    private const string FeedbackIdentity = "task/criterion-retry-feedback.json";
    private const string HeaderIdentity = "brief/header-residual.md";
    private const string AcceptedNote = "Inspect the candidate report for a missing route.";
    private static readonly Regex ListPrefix = new(@"\A(?:[-*+]|[0-9]+[.)])[ \t]+");
    private static readonly Regex ExactPointer = new(
        @"\A(?:See (?:[A-Za-z0-9_.-]+/)+[A-Za-z0-9_.-]+, (?:line [1-9][0-9]*|lines [1-9][0-9]*-[1-9][0-9]*|item [1-9][0-9]*)|" +
        @"See current specification, acceptance criterion [1-9][0-9]*|" +
        @"See accepted retry note, item 1, in (?:brief/header-residual\.md|goal/current-specification\.md)|" +
        @"See the accepted retry note in task/criterion-retry-feedback\.json)\.?\z|" +
        @"\AFull verification plan \(on demand\): \.orchestrator-context/[A-Fa-f0-9]+/authoritative/[A-Fa-f0-9]+/typed/task/verification-plan-source\.md\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    [Xunit.Theory]
    [Xunit.InlineData(false, ContractShape.Exact)]
    [Xunit.InlineData(true, ContractShape.Exact)]
    [Xunit.InlineData(false, ContractShape.Embedded)]
    [Xunit.InlineData(false, ContractShape.Partial)]
    public void DeveloperPackageRendersEachFactInOneInlinedSection(bool acceptedRetryNote, ContractShape contractShape)
    {
        const string independentRequirement = "Retain the recorded layout for subsequent audits.";
        var partialContract = $"{independentRequirement}\r\n* {ObjectiveStatement}  \r\n## Scope\r\n" +
            $"2. {ScopeEntries[0][2..]}\n{ScopeEntries[1][2..]}";
        string CreateContract(string objective) => contractShape switch
        {
            ContractShape.Exact => objective,
            ContractShape.Embedded => $"Implement: {objective.ReplaceLineEndings("\n")}\r\nAlso apply: {objective}",
            ContractShape.Partial => partialContract,
            _ => throw new ArgumentOutOfRangeException(nameof(contractShape))
        };

        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var (source, package, task) = BuildCriterionQuotationPackage(fixture, includePlan: !acceptedRetryNote,
            behavioralContractFromObjective: CreateContract,
            acceptedRetryNote: acceptedRetryNote ? AcceptedNote : null);
        var sections = RenderedSections(fixture.Root, source, package);

        Assert.Empty(RepeatedFacts(sections, package.TargetRole));

        Assert.Contains("Brief reminder: see current specification, acceptance criterion 3",
            sections["brief/current.md"], StringComparison.Ordinal);
        Assert.Contains("Decision context:", sections[HeaderIdentity], StringComparison.Ordinal);
        var objectiveFacts = TextFacts(sections[ObjectiveProjection]).ToArray();
        Assert.Contains(ObjectiveStatement, objectiveFacts);
        Assert.All(ScopeEntries, entry => Assert.Contains(entry[2..], objectiveFacts));

        using var specification = JsonDocument.Parse(sections[SpecificationProjection]);
        var criteria = specification.RootElement.GetProperty("AcceptanceCriteria").EnumerateArray()
            .Select(item => item.GetString()!).ToArray();
        Assert.Equal(fixture.Goal.RefinedSpec!.AcceptanceCriteria, criteria);

        var objectivePath = OnDemandPath(fixture.Root, package, ObjectiveIdentity);
        var objectiveLines = File.ReadAllLines(objectivePath);
        var location = $"goal/objective.md, lines 1-{objectiveLines.Length}";
        var contract = specification.RootElement.GetProperty("BehavioralContract").GetString();
        Assert.Equal(contractShape switch
        {
            ContractShape.Exact => $"See {location}.",
            ContractShape.Embedded => $"Implement: see {location}\r\nAlso apply: see {location}",
            ContractShape.Partial => $"{independentRequirement}\r\n* See goal/objective.md, line 2.  \r\n## Scope\r\n" +
                "2. See goal/objective.md, line 8.\nSee goal/objective.md, line 9.",
            _ => throw new ArgumentOutOfRangeException(nameof(contractShape))
        }, contract);
        Assert.Equal(ObjectiveStatement, objectiveLines[1]);
        Assert.Equal(ScopeEntries, objectiveLines[7..9]);
        var originalObjective = File.ReadAllText(objectivePath);
        Assert.Equal(fixture.Goal.Objective, originalObjective);
        var fullSpecification = OnDemandPath(fixture.Root, package, SpecificationIdentity);
        Assert.Equal(CurrentSpecificationProjection.SourceBytes(fixture.Goal.RefinedSpec), File.ReadAllBytes(fullSpecification));
        using var originalSpec = JsonDocument.Parse(File.ReadAllBytes(fullSpecification));
        Assert.Equal(CreateContract(originalObjective), originalSpec.RootElement.GetProperty("BehavioralContract").GetString());

        var retryItems = JsonSerializer.Deserialize<string[]>(sections[FeedbackIdentity])!;
        if (acceptedRetryNote)
        {
            Assert.Equal(AcceptedNote, Assert.Single(task.CriterionRetryFeedback));
            Assert.Equal($"See accepted retry note, item 1, in {HeaderIdentity}.", Assert.Single(retryItems));
            var headerLines = sections[HeaderIdentity].ReplaceLineEndings("\n").Split('\n');
            var noteHeading = Array.IndexOf(headerLines, "## Accepted retry note (item 1)");
            Assert.True(noteHeading >= 0);
            Assert.Contains(AcceptedNote, headerLines.Skip(noteHeading + 1).TakeWhile(line => line.Length > 0));
        }
        else
        {
            Assert.Contains("see current specification, acceptance criterion 2", retryItems[0], StringComparison.Ordinal);
            Assert.Equal(task.CriterionRetryFeedback, retryItems.Select(item =>
                item.Replace("see current specification, acceptance criterion 2", criteria[1], StringComparison.Ordinal)));
        }
    }

    public enum ContractShape
    {
        Exact,
        Embedded,
        Partial
    }

    [Xunit.Fact]
    public void RepeatDetectorFailsOnAnyCrossSectionRepeat()
    {
        using var fixture = WorkerSpecificationComparisonTests.CreateFixture(AgentRole.Developer, false);
        var (source, package, _) = BuildCriterionQuotationPackage(fixture, includePlan: true);
        var sections = RenderedSections(fixture.Root, source, package);
        var role = package.TargetRole;
        Assert.Empty(RepeatedFacts(sections, role));

        foreach (var (sourceIdentity, sourceText) in sections)
        {
            const string injectedFact = "Keep the new evidence available for the next worker.";
            var existingFact = InlineFacts(sourceIdentity, sourceText, role).FirstOrDefault();
            foreach (var (targetIdentity, targetText) in sections.Where(section => section.Key != sourceIdentity))
            {
                var fact = existingFact ?? injectedFact;
                var mutated = new Dictionary<string, string>(sections, StringComparer.Ordinal)
                {
                    [sourceIdentity] = existingFact is null ? AddFact(sourceIdentity, sourceText, fact) : sourceText,
                    [targetIdentity] = AddFact(targetIdentity, targetText, fact)
                };
                var repeat = Assert.Single(RepeatedFacts(mutated, role));
                Assert.Equal(fact, repeat.Key);
                Assert.Equal(new[] { sourceIdentity, targetIdentity }.Order(StringComparer.Ordinal),
                    repeat.Value.Order(StringComparer.Ordinal));
            }
        }

        var manifest = WorkerContextPackageBuilder.ManifestIdentity;
        sections[manifest] = AddFact(manifest, sections[manifest], role.ToString());
        var repeatedRole = Assert.Single(RepeatedFacts(sections, role));
        Assert.Equal(role.ToString(), repeatedRole.Key);
        Assert.Equal(new[] { manifest, "task/metadata.json" }, repeatedRole.Value.Order(StringComparer.Ordinal));
    }

    private static Dictionary<string, string> RenderedSections(string root, TaskBriefSource source, WorkerContextPackage package)
    {
        var prompt = WorkerContextRenderer.Render(source, package, root, WorkerContextDeliveryPolicy.RetryFeedback);
        return package.Artifacts.Where(artifact => artifact.DeliveryMode == ContextDeliveryMode.InlineFull)
            .ToDictionary(artifact => artifact.Identity.Value,
                artifact => WorkerContextInlinePayloadFixture.ReadText(prompt, artifact.Identity.Value), StringComparer.Ordinal);
    }

    private static string OnDemandPath(string root, WorkerContextPackage package, string identity)
    {
        var artifact = Assert.Single(package.Artifacts, artifact => artifact.Identity.Value == identity);
        Assert.Equal(ContextDeliveryMode.OnDemandFile, artifact.DeliveryMode);
        var path = Assert.IsType<string>(artifact.MandatoryRelativePath);
        Assert.EndsWith("/typed/" + identity, path, StringComparison.Ordinal);
        return Path.Combine(root, path);
    }

    private static IEnumerable<KeyValuePair<string, HashSet<string>>> RepeatedFacts(
        Dictionary<string, string> sections, AgentRole role)
    {
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (identity, text) in sections)
        {
            foreach (var fact in InlineFacts(identity, text, role))
            {
                if (!owners.TryGetValue(fact, out var identities))
                    owners[fact] = identities = new HashSet<string>(StringComparer.Ordinal);
                identities.Add(identity);
            }
        }
        return owners.Where(fact => fact.Value.Count > 1);
    }

    private static IEnumerable<string> InlineFacts(string identity, string text, AgentRole role)
    {
        if (identity.EndsWith(".json", StringComparison.Ordinal))
        {
            using var document = JsonDocument.Parse(text);
            return JsonFacts(document.RootElement, identity, role).ToArray();
        }
        if (identity == WorkerSpecificationArtifacts.SpecificationWithRetryIdentity)
        {
            var markdown = text.ReplaceLineEndings("\n");
            var block = Regex.Match(markdown, @"^~~~json\n(?<json>[^\n]+)\n~~~$", RegexOptions.Multiline);
            Assert.True(block.Success, "Missing the current specification JSON block.");
            using var document = JsonDocument.Parse(block.Groups["json"].Value);
            return JsonFacts(document.RootElement, identity, role).Concat(TextFacts(markdown.Remove(block.Index, block.Length))).ToArray();
        }
        return TextFacts(text);
    }

    private static IEnumerable<string> JsonFacts(JsonElement element, string identity, AgentRole role, string path = "")
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return element.EnumerateObject().SelectMany(property => JsonFacts(property.Value, identity, role,
                    path + "/" + property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)));
            case JsonValueKind.Array:
                return element.EnumerateArray().SelectMany((item, index) => JsonFacts(item, identity, role, path + "/" + index));
            case JsonValueKind.String:
                var text = element.GetString()!;
                if (identity == WorkerContextPackageBuilder.ManifestIdentity && path == "/RoleVisibility/Default" && text == role.ToString())
                    return [];
                var lines = TextFacts(text).ToArray();
                var whole = text.ReplaceLineEndings("\n").Trim();
                return lines.Length > 0 && whole.Contains('\n') ? [.. lines, whole] : lines;
            default:
                return [];
        }
    }

    private static IEnumerable<string> TextFacts(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(line => ListPrefix.Replace(line.Trim(), ""))
            .Where(line => line.Length > 0 && !line.StartsWith('#') && !ExactPointer.IsMatch(line));

    private static string AddFact(string identity, string text, string fact)
    {
        if (!identity.EndsWith(".json", StringComparison.Ordinal))
            return text + "\n" + fact;

        var json = JsonNode.Parse(text)!;
        if (json is JsonObject obj)
            obj.Add("InjectedFact", fact);
        else
            json.AsArray().Add(fact);
        return json.ToJsonString();
    }
}
