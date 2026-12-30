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
