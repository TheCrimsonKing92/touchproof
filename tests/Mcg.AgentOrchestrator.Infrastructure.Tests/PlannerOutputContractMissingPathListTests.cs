using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses its own temporary checkout.
public sealed class PlannerOutputContractMissingPathListTests : WorkerDispatchTestSupport
{
    private const string FirstLine = "- Extend `src/Zeta.cs` with focused coverage.";
    private const string ThreePaths = FirstLine + "\n- Update `src/Mid.cs` and `src/Alpha.cs`.";
    private const string Remaining = "Other unmarked new-file citations: 'src/Mid.cs', 'src/Alpha.cs'";

    [Xunit.Fact]
    public void ListsRemainingPathsInPlanOrder()
    {
        var plan = PlanWithTargets(ThreePaths);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out var validated, out var diagnostic));
        Xunit.Assert.Equal(FirstDiagnostic(validated) + Environment.NewLine + Remaining, diagnostic);
    }

    [Xunit.Fact]
    public void ResolveIncludesRemainingPaths()
    {
        var result = PlannerOutputContract.Resolve(PlanWithTargets(ThreePaths), string.Empty, CreateTempDirectory());

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains(Environment.NewLine + Remaining, result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ExcludesMarkedExistingAndRepeatedPaths()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "Exists.cs"), "// existing");
        var plan = PlanWithTargets(FirstLine + """

            - Inspect `src/Later.cs` and `src/Exists.cs`.
            - New: `src/Earlier.cs`
            - Extend `src/Mid.cs` and `src/Mid.cs::Widget`.
            - Review `src/Zeta.cs` and `src/Earlier.cs`.
            - New file: `src/Later.cs`
            """);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, root, out var validated, out var diagnostic));
        Xunit.Assert.Equal(FirstDiagnostic(validated) + Environment.NewLine + "Other unmarked new-file citations: 'src/Mid.cs'", diagnostic);
    }

    [Xunit.Fact]
    public void IncludesMissingShortNameAndSkipsPatterns()
    {
        var root = CreateTempDirectory();
        File.WriteAllText(Path.Combine(root, "Anchor.cs"), "// tracked");
        StagePlannerCitationFixtures(root, "Anchor.cs");
        var plan = PlanWithTargets(FirstLine + "\n- Inspect `src/*.cs` and `Unknown.cs`.");

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, root, out var validated, out var diagnostic));
        Xunit.Assert.Equal(FirstDiagnostic(validated) + Environment.NewLine + "Other unmarked new-file citations: 'Unknown.cs'", diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("\n")]
    [Xunit.InlineData("\r\n")]
    public void SingleMissingPathPreservesDiagnostic(string newline)
    {
        var plan = PlanWithTargets(FirstLine).ReplaceLineEndings(newline);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out var validated, out var diagnostic));
        Xunit.Assert.Equal(FirstDiagnostic(validated), diagnostic);
        Xunit.Assert.DoesNotContain("Other unmarked new-file citations:", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RejectsPreHeadingMarkedAbsentPathsInOrder()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "Exists.cs"), "// existing");
        var plan = PlanWithTargets("- Inspect `src/Exists.cs`.");
        const string prefix = """
            - New: `src/Zeta.cs`
            - Inspect `src/Unmarked.cs`.
            - `src/Alpha.cs` (new file)
            - New: `src/Zeta.cs`
            """;

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out var control), control);
        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(prefix + "\n" + plan, root, out _, out var diagnostic));
        Xunit.Assert.Contains("markers before the first required section are ignored: 'src/Zeta.cs', 'src/Alpha.cs'.", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("Mark each path as a new file inside the plan sections", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void AcceptsPreHeadingExistingPathAndUncitedPrefix()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "Exists.cs"), "// existing");
        var plan = PlanWithTargets("- Inspect `src/Exists.cs`.");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan("- New: `src/Exists.cs`\n" + plan, root, out _, out var diagnostic), diagnostic);
        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan("Research notes\n" + plan, root, out _, out diagnostic), diagnostic);
        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan("- New: `src/Tracked.cs`\n" + plan, root, out _, out diagnostic,
            readTrackedIndex: () => new GitCli.GitResult(0, "src/Tracked.cs\0", string.Empty)), diagnostic);
    }

    [Xunit.Fact]
    public void AcceptsAbsentPathMarkedInsidePlanSections()
    {
        var plan = PlanWithTargets("- New: `src/Zeta.cs`");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out _, out var diagnostic), diagnostic);
    }

    private const string NoFiles = "## New files\nNo files are created.";

    [Xunit.Fact]
    public void RequiresNewFilesSectionWhenCriteriaSupplied()
    {
        var root = CreateTempDirectory();
        File.WriteAllText(Path.Combine(root, "seed.txt"), "seed");
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        var withoutSection = plan.Replace(NoFiles, string.Empty, StringComparison.Ordinal);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(withoutSection, root, out _, out var diagnostic, ["Inspect the seed."]));
        Xunit.Assert.Equal("missing required section 'new files'", diagnostic);
        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out diagnostic, ["Inspect the seed."]), diagnostic);
    }

    [Xunit.Fact]
    public void NewFilesDeclarationCoversPreambleAndTargetMentions()
    {
        const string mention = "Inspect `src/Declared.cs` before implementing the contract.";
        var plan = mention + "\n" + PlanWithTargets(mention).Replace(
            NoFiles, "## New files\n- `src/Declared.cs` (new file)", StringComparison.Ordinal);
        var root = CreateTempDirectory();

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out var diagnostic, ["Implement the contract."]), diagnostic);
        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void InlineMarkerCoversUnmarkedPreambleWithCriteria()
    {
        var plan = "Inspect `src/Inline.cs` first.\n" + PlanWithTargets("- New: `src/Inline.cs`");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out _, out var diagnostic,
            ["Inspect the source."]), diagnostic);
    }

    [Xunit.Fact]
    public void InlineMarkerCoversBarePreambleNameWithCriteria()
    {
        var plan = "Inspect `Inline.cs` first.\n" + PlanWithTargets("- New: `src/Inline.cs`");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out _, out var diagnostic,
            ["Inspect the source."]), diagnostic);
    }

    [Xunit.Fact]
    public void InlineMarkerCoversMarkedBarePreambleNameWithoutCriteria()
    {
        var plan = "- New: `Inline.cs`\n" + PlanWithTargets("- New: `src/Inline.cs`");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out _, out var diagnostic), diagnostic);
    }

    [Xunit.Fact]
    public void PreambleUsesRepositoryCitationRules()
    {
        var root = CreateTempDirectory();
        var directory = Directory.CreateDirectory(Path.Combine(root, "tests", "Example.Tests", "Conductor"));
        File.WriteAllText(Path.Combine(directory.FullName, "Route.cs"), "// existing");
        var plan = "Compare `origin/main` and `goal/314c7793` in `Conductor/Route.cs`.\n" +
            PlanWithTargets("- New: `src/Inline.cs`");

        Xunit.Assert.True(PlannerOutputContract.TryValidatePlan(plan, root, out _, out var diagnostic,
            ["Inspect the route."]), diagnostic);
    }

    [Xunit.Fact]
    public void NamesEveryUndeclaredUnmarkedPathOnce()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "Exists.cs"), "// existing");
        var plan = PlanWithTargets(FirstLine + "\n- Review `src/Exists.cs`.\n- New: `src/Inline.cs`\n- Check `src/Alpha.cs` twice: `src/Alpha.cs`.");

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, root, out var validated, out var diagnostic, ["Check the paths."]));
        Xunit.Assert.Equal(FirstDiagnostic(validated) + Environment.NewLine + "Other unmarked new-file citations: 'src/Alpha.cs'", diagnostic);
    }

    [Xunit.Fact]
    public void CombinesMissingPreambleAndTargetPaths()
    {
        var plan = "Inspect `src/Prefix.cs` before planning.\n" + PlanWithTargets(FirstLine);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out var validated, out var diagnostic,
            ["Check the paths."]));
        Xunit.Assert.Equal(FirstDiagnostic(validated) + Environment.NewLine + "Other unmarked new-file citations: 'src/Prefix.cs'", diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("")]
    [Xunit.InlineData("src/Unknown.cs (new file)")]
    [Xunit.InlineData("`src/Unknown.cs`")]
    [Xunit.InlineData("No files are created.\n- `src/Unknown.cs` (new file)")]
    public void RejectsInvalidNewFilesBody(string body)
    {
        var plan = PlanWithTargets("- Inspect `src/Inline.cs` (new file).")
            .Replace(NoFiles, "## New files\n" + body, StringComparison.Ordinal);

        Xunit.Assert.False(PlannerOutputContract.TryValidatePlan(plan, CreateTempDirectory(), out _, out var diagnostic));
        Xunit.Assert.Contains("new files", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void PlannerDirectiveTeachesNewFilesSection()
    {
        var directive = AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)[0];
        Xunit.Assert.Contains("## External and edge contracts; ## New files; ## Integration seams", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("Under ## New files, list each created path in backticks followed by (new file), or write No files are created.", directive, StringComparison.Ordinal);
    }

    private static string FirstDiagnostic(string validated)
    {
        const string citation = "src/Zeta.cs";
        var start = validated.IndexOf(citation, StringComparison.Ordinal);
        var number = validated[..start].Count(character => character == '\n') + 1;
        return $"target citation '{citation}' does not exist and is not marked as a new file; source span [{start}..{start + citation.Length}). " +
            NewFileCitationMarkerRule.AcceptedMarkersSentence +
            $"{Environment.NewLine}Offending citation: '{citation}' Offending plan line {number}: '{FirstLine}'";
    }

    private static string PlanWithTargets(string lines)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        const string targetContext = "The planner validates the cited path against the repository.";
        return plan[..bodyStart] + "\n\n" + targetContext + "\n" + lines + "\n" + plan[bodyEnd..];
    }
}
