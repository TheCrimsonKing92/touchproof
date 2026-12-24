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
    public void Resolve_RejectsMissingPathWithoutApplicableMarker(string targetLines)
    {
        var workingDirectory = CreateTempDirectory();
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, "src/Unmarked.cs")));

        var result = PlannerOutputContract.Resolve(PlanWithTargets(targetLines), string.Empty, workingDirectory);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("target citation 'src/Unmarked.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("""
        - Inspect `src/Unmarked.cs`.
        - `src/Unmarked.cs` (new file)
        """, "src/Unmarked.cs")]
    [Xunit.InlineData("""
        - Inspect `PlanWideShortFixture.cs`.
        - `src/PlanWideShortFixture.cs` (new file)
        - `src/PlanWideShortFixture.cs` (new file)
        """, "src/PlanWideShortFixture.cs")]
    [Xunit.InlineData("""
        - `src/PlanWideMemberFixture.cs` (new file)
        - Inspect `src/PlanWideMemberFixture.cs::Get`.
        """, "src/PlanWideMemberFixture.cs")]
    [Xunit.InlineData("""
        - Inspect `src/PlanWideMemberFixture.cs::Get`.
        - `src/PlanWideMemberFixture.cs` (new file)
        """, "src/PlanWideMemberFixture.cs")]
    [Xunit.InlineData("""
        - `src/PlanWideAnchorFixture.cs` (new file)
        - Inspect `src/PlanWideAnchorFixture.cs`.
        - Verify `src/PlanWideAnchorFixture.cs#L10`.
        """, "src/PlanWideAnchorFixture.cs")]
    public void Resolve_SameFileMarkedAnywhere_AcceptsCitation(string targets, string path)
    {
        var workingDirectory = CreateTempDirectory();
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, path)));
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, Path.GetFileName(path))));

        var result = PlannerOutputContract.Resolve(PlanWithTargets(targets), string.Empty, workingDirectory);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("""
        - `PlanWideMappedFixture.cs` (new file)
        - Inspect `src/Feature/PlanWideMappedFixture.cs::Get`.
        """)]
    [Xunit.InlineData("""
        - Inspect `src/Feature/PlanWideMappedFixture.cs::Get`.
        - `PlanWideMappedFixture.cs` (new file)
        """)]
    public void Resolve_MarkedShortNameUsesPrecedingPathInEitherOrder(string targets)
    {
        var workingDirectory = CreateTempDirectory();
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, "PlanWideMappedFixture.cs")));
        Xunit.Assert.False(File.Exists(Path.Combine(workingDirectory, "src/Feature/PlanWideMappedFixture.cs")));
        var plan = PlanWithTargets(targets).Replace(
            "## Target seams and symbols",
            "- Map `src/Feature/PlanWideMappedFixture.cs`.\n\n## Target seams and symbols",
            StringComparison.Ordinal);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Fact]
    public void Resolve_TwoMarkedPathsWithSameName_RejectsShortCitation()
    {
        var workingDirectory = CreateTempDirectory();
        var plan = PlanWithTargets("""
            - Inspect `PlanWideSharedFixture.cs`.
            - `src/PlanWideSharedFixture.cs` (new file)
            - `tests/PlanWideSharedFixture.cs` (new file)
            """);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("target citation 'PlanWideSharedFixture.cs'", result.Diagnostic, StringComparison.Ordinal);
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
