using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its checkout and supplies its own tracked index.
public sealed class PlannerOutputContractRejectedPlanCorpusTests : WorkerDispatchTestSupport
{
    private const string TestPath = "tests/ChangedPathsTests.cs";
    private const string Nested = "src/Mcg.AgentOrchestrator.App/Orchestration/AppContract.cs";
    private const string Research = "Changed paths are `Other.cs` and `" + Nested + "`.";
    private const string Unmarked = "Unmarked new-file citations before the first required section:";
    private const string Exemplar = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrxOutcomeRoutingTests.cs";

    // Reproduces a real rejected plan from 2026-12-30 (6f4ddf4f).
    [Xunit.Fact]
    public void Goal6f4ddf4fFixturePathStringsQuotedFromCitedTestAreAccepted()
    {
        var root = CreateTempDirectory();
        Write(root, TestPath, $"class Cases {{ string[] paths = [\"Other.cs\", \"{Nested}\"]; }}");
        Xunit.Assert.True(Validate(root, out var diagnostic, Research + $" See `{TestPath}`."), diagnostic);
        Xunit.Assert.False(Validate(root, out var missing, Research));
        Xunit.Assert.Contains(Unmarked, missing, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData("tests/ChangedPathsTests.cs", "\"SomeOther.cs\"")]
    [Xunit.InlineData("tests/ChangedPathsTests.cs", "\"Other.cs\" + suffix")]
    [Xunit.InlineData("tests/ChangedPathsTests.cs", "/* \"Other.cs\" */ 0")]
    [Xunit.InlineData("tests/ChangedPathsTests.cs", "$\"Other.cs\"")]
    [Xunit.InlineData("src/ChangedPathsTests.cs", "\"Other.cs\"")]
    public void Goal6f4ddf4fRequiresExactLiteralFromCitedTest(string file, string expression)
    {
        var root = CreateTempDirectory();
        Write(root, file, $"class Cases {{ object value = {expression}; }}");
        Xunit.Assert.False(Validate(root, out var diagnostic, $"See `{file}` for `Other.cs`."));
        Xunit.Assert.Contains(Unmarked + " 'Other.cs'", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void Goal6f4ddf4fSkipsOversizedTestsAndParentSegments()
    {
        var root = CreateTempDirectory();
        const string source = "class Cases { string value = \"Other.cs\"; }";
        Write(root, TestPath, source + new string(' ', 1024 * 1024));
        Xunit.Assert.False(Validate(root, out var oversized, $"See `{TestPath}` for `Other.cs`."));
        Xunit.Assert.Contains(Unmarked, oversized, StringComparison.Ordinal);

        Write(root, TestPath, source);
        Directory.CreateDirectory(Path.Combine(root, "tests", "nested"));
        Xunit.Assert.False(Validate(root, out var traversal, "See `tests/nested/../ChangedPathsTests.cs` for `Other.cs`."));
        Xunit.Assert.Contains("Other.cs", traversal, StringComparison.Ordinal);
    }

    // Reproduces a real rejected plan from 2026-12-30 (3261190a round 2).
    [Xunit.Theory]
    [Xunit.InlineData("New file `if/throw` wording")]
    [Xunit.InlineData("Consider `if/throw` (new file) wording")]
    [Xunit.InlineData("Consider `if/throw` wording")]
    public void Goal3261190aSlashJoinedProseIsAccepted(string prefix)
    {
        Xunit.Assert.True(Validate(CreateTempDirectory(), out var diagnostic, prefix), diagnostic);
    }

    [Xunit.Fact]
    public void Goal3261190aUnmarkedMissingExtensionPathInSamePositionIsRejected()
    {
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, "Consider `if/throw.cs` wording"));
        Xunit.Assert.Contains(Unmarked + " 'if/throw.cs'", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void Goal3261190aExistingDirectoryRequiresMarkerForExtensionlessCandidacy()
    {
        var root = CreateTempDirectory();
        Directory.CreateDirectory(Path.Combine(root, "if"));
        Xunit.Assert.True(Validate(root, out var diagnostic, "Consider `if/throw` wording"), diagnostic);
        Xunit.Assert.False(Validate(root, out var marked, "Consider `if/throw` (new file) wording"));
        Xunit.Assert.Contains("New-file markers before the first required section are ignored: 'if/throw'", marked, StringComparison.Ordinal);
    }

    // Reproduces a real rejected plan from 2026-12-30 (6537f419).
    [Xunit.Fact]
    public void Goal6537f419NewFilesDescriptionSpansAreAccepted()
    {
        var root = CreateTempDirectory();
        Write(root, Exemplar, "// Parallel-safe:");
        const string bullet = "- `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/TrxDurationOutcomeRoutingTests.cs` (new file) " +
            "defines `TrxDurationOutcomeRoutingTests` with `// Parallel-safe:` following `TrxOutcomeRoutingTests.cs`.";
        Xunit.Assert.True(Validate(root, out var diagnostic, body: bullet, index: Exemplar + "\0"), diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("`missing/file`")]
    [Xunit.InlineData("`Missing.cs`")]
    public void RejectsUnmarkedMissingPathShapedNewFilesSpan(string body)
    {
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, body: body));
        Xunit.Assert.Contains("new files", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RejectsNewFilesBodyWithoutPathShapedSpan()
    {
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, body: "Define `SomeClass`."));
        Xunit.Assert.Contains("new files", diagnostic, StringComparison.Ordinal);
    }

    // Reproduces a real rejected plan from 2026-12-30 (d1dd6ca1).
    [Xunit.Theory]
    [Xunit.InlineData("prior-task-summaries.md")]
    [Xunit.InlineData("prior-goal-evidence.md")]
    [Xunit.InlineData("linked-backlog-record.md")]
    [Xunit.InlineData("prior-task-evidence.md")]
    public void Goald1dd6ca1WorkerContextFileNamesAreAccepted(string name)
    {
        Xunit.Assert.True(Validate(CreateTempDirectory(), out var diagnostic, $"Inspect `{name}` for findings."), diagnostic);
    }

    // Reproduces the rejected research citation from 2026-12-31 (5182bd61).
    [Xunit.Fact]
    public void Goal5182bd61WorkerContextDirectoryCitationsAreAccepted()
    {
        var root = CreateTempDirectory();
        Xunit.Assert.True(Validate(root, out var prefixDiagnostic,
            prefix: "Inspect `.orchestrator-context/.../prior-goal-evidence.md` for findings."), prefixDiagnostic);
        Xunit.Assert.True(Validate(root, out var targetDiagnostic,
            target: ".orchestrator-context/5182bd61/authoritative/typed/context/digest.md"), targetDiagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("./.ORCHESTRATOR-CONTEXT/digest.md", true)]
    [Xunit.InlineData("./.ORCHESTRATOR-CONTEXT/digest.md", false)]
    [Xunit.InlineData(@".\.orchestrator-context\...\prior-goal-evidence.md", true)]
    [Xunit.InlineData(@".\.orchestrator-context\...\prior-goal-evidence.md", false)]
    public void Goal5182bd61ContextDirectoryCitationFormsAreAccepted(string path, bool inPrefix)
    {
        var root = CreateTempDirectory();
        var accepted = inPrefix
            ? Validate(root, out var diagnostic, prefix: $"Inspect `{path}`.")
            : Validate(root, out diagnostic, target: path);
        Xunit.Assert.True(accepted, diagnostic);
    }

    [Xunit.Theory]
    [Xunit.InlineData("docs/.../prior-goal-evidence.md", true)]
    [Xunit.InlineData("docs/.../prior-goal-evidence.md", false)]
    [Xunit.InlineData(".orchestrator-context/.../unknown.md", true)]
    [Xunit.InlineData(".orchestrator-context/.../unknown.md", false)]
    public void Goal5182bd61ContextFileOutsideOrUnknownInsideContextDirectoryIsRejected(string path, bool inPrefix)
    {
        var root = CreateTempDirectory();
        var accepted = inPrefix
            ? Validate(root, out var diagnostic, prefix: $"Inspect `{path}`.")
            : Validate(root, out diagnostic, target: path);
        Xunit.Assert.False(accepted);
        Xunit.Assert.Contains(inPrefix ? Unmarked : "does not exist and is not marked as a new file",
            diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains(path, diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RejectsUnmarkedMissingTargetSeamsPath()
    {
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, target: "src/Missing.cs"));
        Xunit.Assert.Contains("does not exist and is not marked as a new file", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void PlannerDirectiveStatesPathShapedNewFilesMarkerRule()
    {
        Xunit.Assert.Contains("Mark only missing backticked paths (slash or extension) at first use with (new file).",
            AgentOutputDirectives.WorkerResultTemplateLinesForRole(AgentRole.Planner)[0], StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void Goald97655d7ObservedNewFilesLineWithProseCitationsIsAccepted()
    {
        var root = CreateTempDirectory();
        const string harness = "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RetainedFailedFocusedEvidenceReaderTests.cs";
        Write(root, harness, "// Parallel-safe:");
        const string line = "- `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/FailedPreReviewRegateRequestTests.cs` (new file): class `FailedPreReviewRegateRequestTests`, no Isolation trait, so it falls in the Remainder partition. It has its own private harness modelled on `RetainedFailedFocusedEvidenceReaderTests.cs::Harness`, with fixtures for the retained red receipt, a passing trx written under `<root>/operator-evidence/`, no evidence, and a changed candidate. It spawns no git process: the head resolver is a lambda fed to `OperatorIntentCoordinator.BuildFailedPreReviewRegate`.";
        Xunit.Assert.True(Validate(root, out var diagnostic, body: "\n" + line, index: harness + "\0"), diagnostic);
    }

    [Xunit.Fact]
    public void Goald97655d7MarkedSlashEndingNewFileCitationIsRejectedAndNamed()
    {
        const string body = "- `tests/Generated/` (new file)\n- `src/Other/` (new file)";
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, body: body));
        Xunit.Assert.Contains("new files", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("List each created path in backticks with (new file)", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("`tests/Generated/` is not an exact repository file path", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("inspected heading", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("inspected section-body excerpt", diagnostic, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void UnmarkedSlashEndingNewFilesSpanIsStillRejected()
    {
        const string body = "See `tests/Generated/` for output.";
        Xunit.Assert.False(Validate(CreateTempDirectory(), out var diagnostic, body: body));
        Xunit.Assert.Contains("new files", diagnostic, StringComparison.Ordinal);
        Xunit.Assert.Contains("`tests/Generated/` is not an exact repository file path", diagnostic, StringComparison.Ordinal);
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static bool Validate(string root, out string diagnostic, string prefix = "", string body = "No files are created.",
        string target = "./seed.txt", string index = "")
    {
        Write(root, "seed.txt", "Seed");
        var plan = PlannerContractPlanFixture()
            .Replace("No files are created.", body, StringComparison.Ordinal)
            .Replace("`./seed.txt`", $"`{target}`", StringComparison.Ordinal);
        if (prefix.Length > 0)
            plan = $"## Prior goal evidence\n{prefix}\n\n" + plan;

        return PlannerOutputContract.TryValidatePlan(plan, root, out _, out diagnostic,
            ["Check the paths."], readTrackedIndex: () => new GitCli.GitResult(0, index, string.Empty));
    }
}
