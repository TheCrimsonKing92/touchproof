using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses its own temporary filesystem root from the support fixture.
public sealed class PlannerOutputContractPlanWideNewFileMarkerTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void Resolve_AcceptsLaterUnmarkedMentionOfSamePath()
    {
        var workingDirectory = CreateTempDirectory();
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, "src/Planned.cs")));
        var plan = PlanWithTargets("""
            - `src/Planned.cs` (new file)
            - Verify the implementation in `src/Planned.cs`.
            """);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Fact]
    public void Resolve_AcceptsSharedExemplarAsOnlyMarker()
    {
        var workingDirectory = CreateTempDirectory();
        var exemplar = NewFileCitationMarkerRule.ExemplarLine;
        var citationParts = exemplar.Split('`');
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, citationParts[1])));
        Xunit.Assert.Matches(NewFileCitationMarkerRule.PrefixPattern, citationParts[0]);
        Xunit.Assert.Matches(NewFileCitationMarkerRule.SuffixPattern, citationParts[2]);

        var result = PlannerOutputContract.Resolve(PlanWithTargets(exemplar), string.Empty, workingDirectory);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- Inspect `src/Unmarked.cs`.")]
    [Xunit.InlineData("""
        - `src/Planned.cs` (new file)
        - Verify the implementation in `src/Planned.cs`.
        - Inspect `src/Unmarked.cs`.
        """)]
    [Xunit.InlineData("""
        - Inspect `src/Unmarked.cs`.
        - `src/Unmarked.cs` (new file)
        """)]
    public void Resolve_RejectsMissingPathWithoutApplicableMarker(string targetLines)
    {
        var workingDirectory = CreateTempDirectory();
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, "src/Unmarked.cs")));

        var result = PlannerOutputContract.Resolve(PlanWithTargets(targetLines), string.Empty, workingDirectory);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("target citation 'src/Unmarked.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
    }

    private static string PlanWithTargets(string targetLines)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        return plan[..bodyStart] + "\n\nValidate new-file markers against absent target paths.\n" +
            targetLines.ReplaceLineEndings("\n") + "\n" + plan[bodyEnd..];
    }
}
