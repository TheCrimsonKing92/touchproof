using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its temporary filesystem root.
public sealed class PlannerOutputContractWildcardMentionTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void OwningProjectFileWalkLine_IsAcceptedAndPreserved()
    {
        const string line = "- `FindOwningProjectFile(repositoryRoot, repositoryRelativePath)`: walk up from the file's folder to the repository root and return the first folder holding a `*.csproj`.";

        var result = ResolveTargetLine(line);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(line, result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void ValidJsonWildcardProse_IsAccepted()
    {
        const string line = "- Read each `valid-*.json` receipt file and compare its fields.";

        var result = ResolveTargetLine(line);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(line, result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void WildcardBesideMissingConcretePath_RejectsConcretePath()
    {
        const string line = "- Find each `*.csproj` and inspect `src/Missing.cs` for the implementation seam.";

        var result = ResolveTargetLine(line);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains(
            "target citation 'src/Missing.cs' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("Offending citation: 'src/Missing.cs'", result.Diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void MarkedWildcard_KeepsWildcardDiagnostic()
    {
        const string line = "- Inspect `src/*.json` (new file) for the implementation seam.";

        var result = ResolveTargetLine(line);

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains("path contains a wildcard", result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("Offending citation: 'src/*.json'", result.Diagnostic, StringComparison.Ordinal);
    }

    private static PlannerOutputContractResult ResolveTargetLine(string line)
    {
        Xunit.Assert.DoesNotContain("pattern", line, StringComparison.OrdinalIgnoreCase);
        Xunit.Assert.DoesNotContain("glob", line, StringComparison.OrdinalIgnoreCase);

        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        var targetBody = "\n\nInspect `PlannerOutputContract.Resolve` for target citation validation.\n" + line + "\n";
        var planWithTarget = plan[..bodyStart] + targetBody + plan[bodyEnd..];
        return PlannerOutputContract.Resolve(planWithTarget, string.Empty, CreateTempDirectory());
    }
}
