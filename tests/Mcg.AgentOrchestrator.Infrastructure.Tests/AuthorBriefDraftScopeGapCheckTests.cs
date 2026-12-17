using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: immutable fixture text and per-test in-memory repositories.
public sealed class AuthorBriefDraftScopeGapCheckTests
{
    private const string MainHead = "fixed-main";
    private const string Exemplar = "src/Feature/Exemplar.cs";
    private const string NewPath = "src/Feature/Added.cs";
    private const string Directory = "src/Feature";
    private const string Premise = "Observed in `docs/role-capability-matrix.md:1`.";
    private const string ExemplarPremise = $"Observed in `{Exemplar}:1`.";
    private const string MissingPremise = "Observed in `missing/premise.cs:1`.";
    private const string DefaultBuild = "Implement the requested slice.";
    private const string DefaultScope = "Drafting only.";
    private const string ExemplarBuild = $"Model the reader on `{Exemplar}`.";
    private const string NewPathBuild = $"Create a new file `{NewPath}`.";

    [Theory]
    [InlineData(ExemplarBuild, Premise, DefaultScope, new[] { Exemplar })]
    [InlineData(DefaultBuild, ExemplarPremise, DefaultScope, new string[] { })]
    [InlineData(ExemplarBuild, Premise, $"- `{Exemplar}`", new string[] { })]
    [InlineData(ExemplarBuild, Premise, $"- `{Directory}`", new string[] { })]
    [InlineData(NewPathBuild, Premise, $"- `{NewPath}` (new file)", new string[] { })]
    [InlineData(ExemplarBuild + "\n" + NewPathBuild, Premise, DefaultScope, new[] { Exemplar, NewPath })]
    [InlineData(DefaultBuild, MissingPremise, DefaultScope, new string[] { })]
    public void Scope_coverage_matches_brief_gap_check_out_of_scope_paths(string build, string premise, string scope,
        string[] expectedPaths)
    {
        var markdown = Draft(build, premise, scope);
        var gaps = BriefGapCheck.Run(markdown, MainHead, new GapRepository());
        var outOfScopePaths = gaps.Where(gap => gap.Kind == BriefGapKind.OutOfScopePath)
            .Select(gap => gap.Subject).ToArray();
        Assert.Equal(expectedPaths, outOfScopePaths);
        if (premise == MissingPremise)
            Assert.Equal(BriefGapKind.UnresolvedCitation, Assert.Single(gaps).Kind);

        var check = Assert.Single(Evaluate(markdown).Checks, check => check.Name == "scope-coverage");
        Assert.Equal(outOfScopePaths.Length == 0, check.Passed);
        if (check.Passed) return;

        Assert.Equal(outOfScopePaths, check.Detail.Split('`').Where((_, index) => index % 2 == 1).ToArray());
        Assert.Contains("Move exemplar-only references to Measured premise", check.Detail);
        Assert.Contains("add paths to Scope", check.Detail);
        Assert.Contains("cover them with a Scope entry marked new", check.Detail);
    }

    [Theory]
    [InlineData($"Update `{NewPath}`.", $"- `{NewPath}`", NewPath)]
    [InlineData(DefaultBuild, "- `src/Missing/`", "src/Missing")]
    public void Scope_coverage_fails_for_missing_path_not_marked_new(string build, string scope, string missingPath)
    {
        var check = Assert.Single(Evaluate(Draft(build, scope: scope)).Checks, check => check.Name == "scope-coverage");

        Assert.False(check.Passed);
        Assert.Equal(new[] { missingPath }, check.Detail.Split('`').Where((_, index) => index % 2 == 1).ToArray());
        Assert.Contains("Correct each path", check.Detail);
        Assert.Contains("mark it new", check.Detail);
    }

    [Theory]
    [InlineData(NewPathBuild, $"- `{NewPath}`")]
    [InlineData($"Update `{NewPath}`.", $"- `{NewPath}` (new file)")]
    public void Scope_coverage_passes_once_missing_path_is_marked_new(string build, string scope)
    {
        var unmarkedDraft = Draft($"Update `{NewPath}`.", scope: $"- `{NewPath}`");
        var unmarkedCheck = Assert.Single(Evaluate(unmarkedDraft).Checks, check => check.Name == "scope-coverage");
        Assert.False(unmarkedCheck.Passed);

        var markdown = Draft(build, scope: scope);
        Assert.DoesNotContain(BriefGapCheck.Run(markdown, MainHead, new GapRepository()),
            gap => gap.Kind == BriefGapKind.MissingPath);

        var check = Assert.Single(Evaluate(markdown).Checks, check => check.Name == "scope-coverage");
        Assert.True(check.Passed);
        Assert.Equal("No out-of-scope path gaps found.", check.Detail);
    }

    [Fact]
    public void Scope_coverage_reports_both_out_of_scope_and_missing_paths()
    {
        var markdown = Draft(ExemplarBuild, scope: $"- `{NewPath}`\n- `src/Missing/`");
        var check = Assert.Single(Evaluate(markdown).Checks, check => check.Name == "scope-coverage");

        Assert.False(check.Passed);
        Assert.Contains($"Paths outside every Scope entry: `{Exemplar}`.", check.Detail);
        Assert.Contains($"Paths missing at {MainHead} and not marked new: `{NewPath}`, `src/Missing`.", check.Detail);
    }

    [Fact]
    public void Repository_lookup_failure_is_reported_by_scope_coverage()
    {
        var markdown = Draft(DefaultBuild).Replace(
            "The receipt records the result.", $"The receipt records the result for `{Exemplar}`.", StringComparison.Ordinal);

        var checks = AuthorBriefDraftChecks.Run(markdown, MainHead, new DraftRepository(unavailablePath: Exemplar));

        var failed = Assert.Single(checks, check => !check.Passed);
        Assert.Equal("scope-coverage", failed.Name);
        Assert.Equal($"Validation could not be completed at {MainHead}: repository unavailable for {Exemplar}", failed.Detail);
    }

    [Fact]
    public void Revision_loop_feeds_scope_coverage_detail_and_retains_moved_exemplar_draft()
    {
        var first = Evaluate(Draft(ExemplarBuild));
        var failed = Assert.Single(first.Checks, check => !check.Passed);
        Assert.Equal("scope-coverage", failed.Name);
        Assert.Contains(Exemplar, failed.Detail);
        var revised = Draft(DefaultBuild, ExemplarPremise);
        var prompts = new List<string>();
        var rounds = new List<AuthorBriefDraftRoundRecord>();

        var retained = AuthorBriefDraftRevisionLoop.Run("Draft a brief.", first, prompt =>
        {
            prompts.Add(prompt);
            return new(0, JsonSerializer.Serialize(new { kind = "draft", markdown = revised }), "");
        }, Evaluate, () => { }, rounds, CancellationToken.None);

        Assert.Contains($"Failed scope-coverage: {failed.Detail}", Assert.Single(prompts));
        Assert.Equal(revised, retained.Markdown);
        Assert.True(Assert.Single(retained.Checks, check => check.Name == "scope-coverage").Passed);
        Assert.All(retained.Checks, check => Assert.True(check.Passed, check.Detail));
        var round = Assert.Single(rounds);
        Assert.True(round.ChecksRun);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(round.FailedChecks));
    }

    private static string Draft(string build, string premise = Premise, string scope = DefaultScope) =>
        CliAuthorDraftCommandTests.ValidMarkdown.ReplaceLineEndings("\n")
            .Replace(DefaultBuild, build, StringComparison.Ordinal)
            .Replace(Premise, premise, StringComparison.Ordinal)
            .Replace(DefaultScope, scope, StringComparison.Ordinal);

    private static AuthorBriefDraftEvaluation Evaluate(string markdown) =>
        new(markdown, AuthorBriefDraftChecks.Run(markdown, MainHead, new DraftRepository()), []);

    private static int? LineCount(string path) => path switch
    {
        "docs/role-capability-matrix.md" => 100,
        Exemplar => 10,
        _ => null
    };

    private sealed class DraftRepository(string? unavailablePath = null) : IAuthorBriefDraftRepository
    {
        public string ResolveMainHead() => throw new InvalidOperationException("Snapshot must be supplied.");

        public int? TrackedLineCount(string sha, string path)
        {
            Assert.Equal(MainHead, sha);
            if (path == unavailablePath)
                throw new InvalidOperationException($"repository unavailable for {path}");

            return LineCount(path);
        }

        public bool IsTrackedDirectory(string sha, string path)
        {
            Assert.Equal(MainHead, sha);
            return path == Directory;
        }
    }

    private sealed class GapRepository : IBriefGapRepository
    {
        public string ResolveBaseRevision() => MainHead;

        public BriefPathKind GetPathKind(string revision, string path) => path switch
        {
            "docs/role-capability-matrix.md" or Exemplar => BriefPathKind.File,
            Directory => BriefPathKind.Directory,
            _ => BriefPathKind.Missing
        };

        public int? TrackedLineCount(string revision, string path) => LineCount(path);
    }
}
