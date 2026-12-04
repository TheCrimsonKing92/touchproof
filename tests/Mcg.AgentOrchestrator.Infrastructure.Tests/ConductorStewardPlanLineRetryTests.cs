using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: route cases use local stubs, and the contract case owns its temporary root.
public sealed class ConductorStewardPlanLineRetryTests : WorkerDispatchTestSupport
{
    private const string ConcreteFileRule = "Cite a concrete repository-relative file path that exists at HEAD, without wildcards, or explicitly mark the path as new.";
    private const string SameLineRule = "Write the disposition and non-empty one-sentence plan summary on the same mapping line: N. maps to <subject>. disposition=planned; plan=<non-empty one-sentence summary>.";
    private const string RewriteInstruction = "Rewrite any backticked pattern containing a wildcard, or a root-relative string value, in words or label it as a string value beside its full repository path.";

    [Fact]
    public void TryBuild_HistoricalGlob_QuotesLine33AndTellsPlannerToRewriteInWords()
    {
        // Goal 489b98cb's line from PlannerOutputContractWildcardMentionTests.
        const string line = "- `FindOwningProjectFile(repositoryRoot, repositoryRelativePath)`: walk up from the file's folder to the repository root and return the first folder holding a `*.csproj`.";
        const string diagnostic = "target citation '*.csproj' does not exist and is not marked as a new file; source span [100..108).";
        var files = new RecordingFiles();
        var router = new ConductorStewardDeterministicRoute(files);

        Assert.Null(router.TryBuild(Trigger(diagnostic), "unused"));
        var text = RouteText(router, $"{diagnostic}\r\nOffending citation: '*.csproj' Offending plan line 33: '{line}'\r\n");

        Assert.Equal($"Offending target citation: '*.csproj'. {ConcreteFileRule} {SameLineRule} " +
            $"Offending plan line 33: '{line}'. {RewriteInstruction}", text);
        Assert.Empty(files.Stems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryBuild_TrackedPath_PreservesCorrectionAndQuotesItsOwnLine(bool includePlanLine)
    {
        const string citation = "...Target's.cs:43";
        const string path = "src/TrackedTarget's.cs";
        const string line = "- `...Target's.cs:43` describes the target's 'current behavior'.";
        var evidence = JsonSerializer.Serialize(new PlannerOutputContract.ResolvedCitationEvidence(citation, path));
        var diagnostic = $"target citation '{citation}' does not exist and is not marked as a new file; source span [1..17). " +
            $"Tracked match `{path}` is unavailable as an existing target citation in this checkout.\r\n" +
            $"{PlannerOutputContract.ResolvedCitationEvidencePrefix}{evidence}\r\nOffending citation: '{citation}'" +
            (includePlanLine ? $" Offending plan line 8: '{line}'" : "");
        var expected = $"Offending target citation: '{citation}'. The tracked path '{path}' is unavailable as an existing target in this checkout. " +
            $"Verify that path before citing it. {ConcreteFileRule} {SameLineRule}";
        if (includePlanLine)
            expected += $" Offending plan line 8: '{line}'. {RewriteInstruction}";

        Assert.Equal(expected, RouteText(new ConductorStewardDeterministicRoute(), diagnostic));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryBuild_MixedCitations_QuotesOnlyEachCorrectionsOwnLine(bool includeMissingPlanLine)
    {
        const string missing = "src/Foo*.cs";
        const string missingLine = "- Inspect `src/Foo*.cs` for the current seam.";
        const string ambiguous = "Program.cs";
        const string ambiguousLine = "- Extend `Program.cs` at the entry point.";
        string[] candidates = ["src/First/Program.cs", "src/Second/Program.cs"];
        const string listedPaths = "'src/First/Program.cs', 'src/Second/Program.cs'";
        var evidence = JsonSerializer.Serialize(new PlannerOutputContract.AmbiguousCitationEvidence(ambiguous, candidates));
        var diagnostic = $"target citation '{missing}' does not exist and is not marked as a new file; source span [1..12).\n" +
            $"Offending citation: '{missing}'" +
            (includeMissingPlanLine ? $" Offending plan line 24: '{missingLine}'" : "") + "\n" +
            $"target citation '{ambiguous}' is ambiguous; at least these repository files match: {listedPaths}; source span [30..40).\n" +
            $"{PlannerOutputContract.AmbiguousCitationEvidencePrefix}{evidence}\n" +
            $"Offending citation: '{ambiguous}' Offending plan line 31: '{ambiguousLine}'";
        var files = new RecordingFiles("src/FooOne.cs", "src/FooTwo.cs");

        var text = RouteText(new ConductorStewardDeterministicRoute(files), diagnostic);

        var expectedMissing = $"Offending target citation: '{missing}'. {ConcreteFileRule} {SameLineRule} " +
            "Tracked files matching the cited stem 'Foo': src/FooOne.cs, src/FooTwo.cs.";
        if (includeMissingPlanLine)
            expectedMissing += $" Offending plan line 24: '{missingLine}'. {RewriteInstruction}";
        var expectedAmbiguous = $"Offending ambiguous target citation: '{ambiguous}'. " +
            $"Cite exactly one of these full repository-relative paths on the same mapping line: {listedPaths}. " +
            $"{ConcreteFileRule} {SameLineRule} Offending plan line 31: '{ambiguousLine}'. {RewriteInstruction}";
        Assert.Equal(expectedMissing + " " + expectedAmbiguous, text);
        Assert.Equal("Foo", Assert.Single(files.Stems));
    }

    [Fact]
    public void TryBuild_InlinePlanLine_KeepsWhitespaceAndEveryApostrophe()
    {
        const string line = "  - Inspect the file's `src/Missing.cs` and preserve 'quoted text'";
        var text = RouteText(new ConductorStewardDeterministicRoute(new RecordingFiles()),
            "target citation 'src/Missing.cs' does not exist and is not marked as a new file; source span [1..15). " +
            $"Offending plan line 4: '{line}'");

        Assert.EndsWith($" Offending plan line 4: '{line}'. {RewriteInstruction}", text, StringComparison.Ordinal);
        var extracted = PlannerRejectionPlanLine.TryRead($"Offending plan line 4: '{line}'\r");
        Assert.Equal(new PlannerRejectionPlanLine(4, line), extracted);
    }

    [Theory]
    [InlineData("Offending plan line 4: 'unterminated")]
    [InlineData("Offending plan line 0: 'zero'")]
    [InlineData("Offending plan line -1: 'negative'")]
    [InlineData("Offending plan line 2147483648: 'overflow'")]
    [InlineData("Offending plan line : 'absent number'")]
    [InlineData("offending plan line 4: 'lowercase marker'")]
    [InlineData("Offending plan line 4: 'not at the end' extra text")]
    public void TryBuild_MalformedOrAbsentSuffix_PreservesExactLegacyText(string suffix)
    {
        const string diagnostic = "target citation 'src/Foo*.cs' does not exist and is not marked as a new file; source span [1..12).";
        var router = new ConductorStewardDeterministicRoute(new RecordingFiles("src/FooOne.cs", "src/FooTwo.cs"));
        const string expected = "Offending target citation: 'src/Foo*.cs'. " + ConcreteFileRule + " " + SameLineRule +
            " Tracked files matching the cited stem 'Foo': src/FooOne.cs, src/FooTwo.cs.";

        Assert.Equal(expected, RouteText(router, diagnostic));
        Assert.Equal(expected, RouteText(router, $"{diagnostic}\nOffending citation: 'src/Foo*.cs' {suffix}"));
        Assert.Null(PlannerRejectionPlanLine.TryRead(suffix));
    }

    [Fact]
    public void TryBuild_MissingConcreteFile_RoutesThePersistedContractRejection()
    {
        const string citation = "src/Missing.cs";
        const string line = "- Extend `src/Missing.cs` with focused coverage.";
        var root = CreateTempDirectory();
        try
        {
            var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
            const string heading = "## Target seams and symbols";
            var headingStart = plan.IndexOf(heading, StringComparison.Ordinal);
            Assert.True(headingStart >= 0, "Fixture must contain the target section.");
            var bodyStart = headingStart + heading.Length;
            var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
            Assert.True(bodyEnd > bodyStart, "Fixture must contain the following section.");
            plan = plan[..bodyStart] + "\n\n" + line + "\n" + plan[bodyEnd..];
            var lineNumber = Array.IndexOf(plan.Split('\n'), line) + 1;
            Assert.True(lineNumber > 0);

            Assert.False(PlannerOutputContract.TryValidatePlan(plan, root, out _, out var rejection));
            Assert.StartsWith($"target citation '{citation}' does not exist and is not marked as a new file; source span", rejection,
                StringComparison.Ordinal);
            Assert.EndsWith($"Offending citation: '{citation}' Offending plan line {lineNumber}: '{line}'", rejection,
                StringComparison.Ordinal);
            var stderrPath = Path.Combine(root, "planner.stderr.txt");
            Assert.True(PlannerOutputContract.TryPersistRejectionDiagnostic(stderrPath, rejection, out var diagnostic), diagnostic);
            var files = new RecordingFiles();
            var text = RouteText(new ConductorStewardDeterministicRoute(files), File.ReadAllText(stderrPath), root);

            Assert.StartsWith($"Offending target citation: '{citation}'. {ConcreteFileRule} {SameLineRule} " +
                "No tracked file matches the cited stem 'Missing'.", text, StringComparison.Ordinal);
            Assert.EndsWith($" Offending plan line {lineNumber}: '{line}'. {RewriteInstruction}", text, StringComparison.Ordinal);
            Assert.Equal("Missing", Assert.Single(files.Stems));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(root);
        }
    }

    private static ConductorStewardTrigger Trigger(string evidence) => new(
        "goal", "planner-task", "sha", ConductorStewardTriggerKind.PlannerOutputContractRejected,
        DateTimeOffset.UnixEpoch, evidence, "", ["planner-rule=planner-output-contract-rejected"], ["Repair citation"]);

    private static string RouteText(ConductorStewardDeterministicRoute router, string evidence, string root = "unused")
    {
        var output = router.TryBuild(Trigger(evidence), root);
        Assert.NotNull(output);
        return ConductorStewardAdjudicationParser.Parse(output).Text!;
    }

    private sealed class RecordingFiles(params string[] matches) : IConductorStewardTrackedFileLister
    {
        internal List<string> Stems { get; } = [];

        public IReadOnlyList<string> MatchingFiles(string worktree, string stem)
        {
            Stems.Add(stem);
            return matches;
        }
    }
}
