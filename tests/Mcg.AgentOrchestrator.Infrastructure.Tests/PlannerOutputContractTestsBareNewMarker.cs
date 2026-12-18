using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses its own temporary filesystem root from the support fixture.
public sealed class PlannerOutputContractTestsBareNewMarker : WorkerDispatchTestSupport
{
    [Xunit.Theory]
    [Xunit.InlineData("- `src/Missing.cs` (new)")]
    [Xunit.InlineData("- `src/Missing.cs` ( new )")]
    [Xunit.InlineData("- Catalog: `src/Mcg.AgentOrchestrator.Core/Application/DeclaredTestProjectCatalog.cs` (new), with focused coverage.")]
    public void BareNewMarkerPermitsMissingTargets(string targetLine)
    {
        var workingDirectory = CreateTempDirectory();
        var plan = PlanWithTargetLine(targetLine);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- `src/Missing.cs` needs focused contract coverage.")]
    [Xunit.InlineData("- `src/Missing.cs` (newer)")]
    [Xunit.InlineData("- `src/Missing.cs` (new version)")]
    public void NearBareMarkersDoNotExcuseMissingTargets(string targetLine)
    {
        var workingDirectory = CreateTempDirectory();
        var plan = PlanWithTargetLine(targetLine);

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("target citation 'src/Missing.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("(new)", result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void UnmarkedRejectionQuotesAcceptedMarkerExemplar()
    {
        var workingDirectory = CreateTempDirectory();
        var plan = PlanWithTargetLine("- `src/Missing.cs` needs focused contract coverage.");

        var result = PlannerOutputContract.Resolve(plan, string.Empty, workingDirectory);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains($"\"{NewFileCitationMarkerRule.ExemplarLine}\"", result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("(new)", result.Diagnostic, StringComparison.Ordinal);
    }

    private static string PlanWithTargetLine(string line)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        // Short markers still need a substantive section body; keep their suffix unchanged.
        var sectionLine = line.Length < 40 ? "Target seam: " + line : line;
        return plan[..bodyStart] + "\n\n" + sectionLine + "\n" + plan[bodyEnd..];
    }
}
