using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its temporary Git repository.
public sealed class PlannerOutputContractNonCitationSpanTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public void DispatchLogLine_IsAcceptedAndPreserved()
    {
        const string line = "- Record a `TaskProcessRecord` with `ReservedHost`, `Task.LastDispatch.Command` and `RepositoryRoot`, logs at `<LogDirectory>/stored-dispatch.out.log`, `.err.log` and `.exit.txt`, and `ProcessIdentity`.";

        var result = ResolveTargetLine(line, "logs/stored-dispatch.exit.txt");

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(line, result.Plan, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("Planner contract note: raw citation `.exit.txt`", result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("- Read each `*.attempt.json` receipt.")]
    [Xunit.InlineData("- Scan `src/**/*.cs`.")]
    [Xunit.InlineData("- Inspect `Worker[AB].cs`.")]
    [Xunit.InlineData("- Write `commit-message-{Guid:N}.txt`.")]
    [Xunit.InlineData("- Write `.launch-lock-summary.txt`.")]
    public void NonCitationSpan_IsAcceptedAndPreserved(string line)
    {
        var result = ResolveTargetLine(line);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains(line, result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(".launch-lock-summary.txt", "logs/.launch-lock-summary.txt")]
    [Xunit.InlineData(".editorconfig", ".editorconfig")]
    [Xunit.InlineData("...exit.txt", "logs/stored-dispatch.exit.txt")]
    public void TrackedTargetBesideUntrackedSuffix_KeepsExistingResolution(string citation, string trackedPath)
    {
        var result = ResolveTargetLine($"- Inspect `{citation}` and mention `.diagnostics.txt` in the report.", trackedPath);

        Xunit.Assert.True(result.Succeeded, result.Diagnostic);
        Xunit.Assert.Contains($"- Inspect `{trackedPath}` and mention `.diagnostics.txt` in the report.",
            result.Plan, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing-manifest.md")]
    [Xunit.InlineData("...absent.txt")]
    public void MissingTargetAfterTemplate_KeepsMissingCitationDiagnostic(string citation)
    {
        var result = ResolveTargetLine($"- Compare `commit-message-{{Guid:N}}.txt` with `{citation}`.");

        Xunit.Assert.False(result.Succeeded);
        Xunit.Assert.Contains($"target citation '{citation}' does not exist and is not marked as a new file",
            result.Diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("No tracked file matches the short citation", result.Diagnostic, StringComparison.Ordinal);
    }

    private static PlannerOutputContractResult ResolveTargetLine(string line, params string[] additionalTrackedPaths)
    {
        var root = CreateTempDirectory();
        string[] trackedPaths = ["src/Present.cs", .. additionalTrackedPaths];
        foreach (var relativePath in trackedPaths)
        {
            var path = Path.Combine(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "fixture");
        }

        StagePlannerCitationFixtures(root, trackedPaths);

        var plan = PlannerContractPlanFixture().ReplaceLineEndings("\n");
        const string heading = "## Target seams and symbols";
        var bodyStart = plan.IndexOf(heading, StringComparison.Ordinal) + heading.Length;
        var bodyEnd = plan.IndexOf("\n## ", bodyStart, StringComparison.Ordinal);
        var targetBody = "\n\n- Inspect `src/Present.cs` for the concrete implementation seam.\n" + line + "\n";
        return PlannerOutputContract.Resolve(plan[..bodyStart] + targetBody + plan[bodyEnd..], string.Empty, root);
    }
}
