using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test uses its own temporary filesystem root from the support fixture.
public sealed class PlannerOutputContractTestsLabelMarker : WorkerDispatchTestSupport
{
    [Xunit.Theory]
    [Xunit.InlineData("- New: `src/Missing.cs::Widget`")]
    [Xunit.InlineData("- new file: `src/Missing.cs`")]
    [Xunit.InlineData("- NEW FILE: `src/Missing.cs`")]
    [Xunit.InlineData("- **`src/Missing.cs`** (new file): needs coverage.")]
    [Xunit.InlineData("- **New:** `src/Missing.cs`")]
    [Xunit.InlineData("- **New**: `src/Missing.cs`")]
    [Xunit.InlineData("- __New:__ `src/Missing.cs`")]
    [Xunit.InlineData("- _New file_: `src/Missing.cs`")]
    [Xunit.InlineData("- _New file:_ `src/Missing.cs`")]
    [Xunit.InlineData("- *`src/Missing.cs`* (new)")]
    [Xunit.InlineData("- _`src/Missing.cs`_ (new file)")]
    [Xunit.InlineData("- ***`src/Missing.cs`***(new file)")]
    [Xunit.InlineData("- ___`src/Missing.cs`___ (new file)")]
    [Xunit.InlineData("- `src/Missing.cs` *_* (new file)")]
    public void AcceptsMarkedMissingPath(string line)
    {
        var result = PlannerOutputContract.Resolve(PlanWithTargetLine(line), string.Empty, CreateTempDirectory());

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- `src/Missing.cs` needs coverage")]
    [Xunit.InlineData("- Newer: `src/Missing.cs`")]
    [Xunit.InlineData("- Renew: `src/Missing.cs`")]
    [Xunit.InlineData("- **`src/Missing.cs`** (newer)")]
    [Xunit.InlineData("- existing_new: `src/Missing.cs`")]
    [Xunit.InlineData("- `src/Missing.cs`**** (new file)")]
    public void RejectsUnmarkedMissingPath(string line)
    {
        var result = PlannerOutputContract.Resolve(PlanWithTargetLine(line), string.Empty, CreateTempDirectory());

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("target citation 'src/Missing.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RepairAndPlannerDirectiveDescribeLabelsAndEmphasis()
    {
        var directive = AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)[0];

        Xunit.Assert.Contains("New: or New file:", NewFileCitationMarkerRule.AcceptedMarkersSentence, StringComparison.Ordinal);
        Xunit.Assert.Contains("New: or New file:", directive, StringComparison.Ordinal);
        Xunit.Assert.Contains("emphasis-wrapped path followed by (new file)", directive, StringComparison.Ordinal);
    }

    private static string PlanWithTargetLine(string line)
    {
        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        const string targetContext = "The planner validates the cited path against the repository.";
        return plan[..bodyStart] + "\n\n" + targetContext + "\n" + line + "\n" + plan[bodyEnd..];
    }
}
