// Parallel-safe: the checks use in-memory Markdown, a fake repository and read-only committed fixtures.
using Mcg.AgentOrchestrator.App.Orchestration;

[LiveTreeStructural]
public sealed class AuthorBriefDraftRuntimeRecordRealismCheckTests
{
    private const string Kind = "runtime-record-realism";
    private const string FixtureOnly = """
        # Gate replay

        ## Measured premise
        Goal 4b2736f8 and note 3553c8da describe two gate attempts with failed candidate reruns.

        ## What to build
        1. Add a gate-stats replay over acceptance-gate-attempts.

        ## Acceptance criteria
        1. A test with generated gate-result fixtures confirms the replay reports a refusal.
        """;

    private const string Realism =
        "Run the replay with the committed fixture `Fixtures/live-gates.json`, captured from the live store. " +
        "Use capture command `gate-stats export --days 7`. " +
        "Include a census of every record kind in the report's default window. " +
        "The fixture includes all 2 premise cases with failed candidate reruns. " +
        "At least 2 of the 2 premise cases present reach a decision rather than a skip.";

    private const string Cost =
        "Run the replay on the captured fixture with wall time at most 5 seconds and temp bytes at most 8 MiB.";

    private static string Complete => AddCriteria(FixtureOnly, Realism, Cost);

    [Theory]
    [InlineData("Add a gate-stats replay over acceptance-gate-attempts.")]
    [InlineData("In `src/X.cs`, add a replay over acceptance-gate-attempts.")]
    [InlineData("In src/X.cs, add a replay over acceptance-gate-attempts.")]
    public void Run_FixtureOnlyGateReplay_FailsUntilRealismAndCostAreDeclared(string buildItem)
    {
        var draft = FixtureOnly.Replace("Add a gate-stats replay over acceptance-gate-attempts.", buildItem);
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft);
        Assert.Equal(Kind, result.Name);
        Assert.False(result.Passed);
        Assert.Contains("acceptance-gate-attempts", result.Detail, StringComparison.Ordinal);
        Assert.Contains("realism", result.Detail, StringComparison.Ordinal);
        Assert.Contains("cost-bound", result.Detail, StringComparison.Ordinal);
        var complete = AuthorBriefDraftRuntimeRecordRealismCheck.Run(AddCriteria(draft, Realism, Cost));
        Assert.True(complete.Passed);
        Assert.Contains("acceptance-gate-attempts", complete.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("The three live records (aaaa1111, bbbb2222, cccc3333) need resampling.",
        "Verify that the named live records are re-scored with the corrected class baseline.")]
    [InlineData("The motivating records are the stored inputs. Live records: `outcomes/a.json`, `outcomes/b.json`.",
        "Verify that `outcomes/a.json` and `outcomes/b.json` are re-scored with the corrected class baseline.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Re-score bbbb2222 and aaaa1111 with the corrected class baseline.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run `scorer --baseline corrected`; re-score the named live records with the corrected class baseline.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in mode \"corrected; bounded\"; re-score the named live records with the corrected class baseline.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer's 'corrected; bounded' mode; re-score the named live records with the corrected class baseline.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in 'bounded modes'; re-score the named live records with the corrected class baseline; list outcomes in 'the report'.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in 'bounded modes'; re-score the named live records with the corrected class baseline; list outcomes in '--report'.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in 'bounded modes' (corrected) once; re-score the named live records; list outcomes in '--report'.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in 'bounded modes' (corrected) once; re-score the named live records; list outcomes in './report.json'.")]
    [InlineData("The live records (aaaa1111, bbbb2222) need re-scoring.",
        "Run the scorer in ‘bounded modes’; re-score the named live records with the corrected class baseline; list outcomes in ‘the report’.")]
    public void Run_NamedLiveRecords_FailsUntilCriteriaRequireTheirChange(string premise, string change)
    {
        var draft = Complete.Replace("Goal 4b2736f8", $"{premise}\nGoal 4b2736f8", StringComparison.Ordinal);
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft);
        Assert.False(result.Passed);
        Assert.Contains("named-records", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("cost-bound", result.Detail, StringComparison.Ordinal);

        Assert.False(AuthorBriefDraftRuntimeRecordRealismCheck.Run(
            draft + "\n4. Verify that the named live records remain unchanged.").Passed);
        Assert.True(AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft + "\n4. " + change).Passed);
    }

    [Theory]
    [InlineData("For the named live records, update the report to list their existing scores.")]
    [InlineData("Update the report for aaaa1111 and bbbb2222 with their existing scores.")]
    [InlineData("Update the named live records report with their existing scores.")]
    [InlineData("Verify that the named live records change the report's ordering.")]
    [InlineData("Update the report to explain how to re-score the named live records.")]
    [InlineData("Verify that the report explains how the named live records are re-scored.")]
    [InlineData("Update the report to include the example `run the scorer; re-score the named live records.`")]
    [InlineData("Update the report to include the example ``run `scorer`. Re-score the named live records.``")]
    [InlineData("Update the report to include the example \"run the scorer; re-score the named live records.\"")]
    [InlineData("Update the report to include the example “Run the scorer. Re-score the named live records.”")]
    [InlineData("Update the report to include the example ‘run the scorer; re-score the named live records.’")]
    [InlineData("Update the report to include the example 'run the scorer's backfill; re-score the named live records.'")]
    [InlineData("Update the report to include the example ‘run the scorers’ backfill; re-score the named live records.’")]
    [InlineData("Update the report to include the example 'run the scorers' backfill; re-score the named live records.'")]
    [InlineData("Update the report to include the example 'run the scorers' (corrected) backfill; re-score the named live records.'")]
    public void Run_ChangingReportForNamedRecords_Fails(string criterion)
    {
        var draft = FixtureOnly.Replace("Goal 4b2736f8", "The live records (aaaa1111, bbbb2222) need re-scoring. Goal 4b2736f8");
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(AddCriteria(draft, Realism, Cost, criterion));
        Assert.False(result.Passed);
        Assert.Contains("named-records", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("cost-bound", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Lint_ApplicableDrafts_AgreeWithBlockingResultAndRegisteredCheck()
    {
        CheckSurfaces(FixtureOnly, expected: false);
        CheckSurfaces(Complete, expected: true);

        static void CheckSurfaces(string markdown, bool expected)
        {
            var direct = AuthorBriefDraftRuntimeRecordRealismCheck.Run(markdown);
            var checks = AuthorBriefDraftChecks.Run(markdown, CliAuthorDraftCommandTests.Fixture.MainSha,
                new CliAuthorDraftCommandTests.FakeRepository());
            var registered = Assert.Single(checks, check => check.Name == Kind);
            Assert.Equal(direct, registered);
            Assert.Equal(expected, registered.Passed);

            var findings = BriefLint.Lint(markdown).Where(finding => finding.Kind == Kind);
            if (expected)
            {
                Assert.Empty(findings);
                return;
            }

            var finding = Assert.Single(findings);
            Assert.Equal(BriefLintSeverity.BlocksDispatch, finding.Severity);
            Assert.Equal(direct.Detail, finding.Message);
        }
    }

    [Theory]
    [InlineData("Change retention for acceptance-gate-attempts.")]
    [InlineData("Add a replay over a generated input.")]
    [InlineData("Document the existing report over acceptance-gate-attempts.")]
    [InlineData("Add a report over generated fixtures. The legacy replay used acceptance-gate-attempts.")]
    [InlineData("Add a report over generated fixtures; the legacy replay used acceptance-gate-attempts.")]
    [InlineData("Add a report over generated fixtures (the legacy replay used acceptance-gate-attempts).")]
    [InlineData("Add a report over generated fixtures (the legacy replay had used acceptance-gate-attempts).")]
    [InlineData("Add a report over generated fixtures (the legacy replay had already used acceptance-gate-attempts).")]
    public void Run_HistoricalRootOrNonReportBuildItem_Passes(string buildItem)
    {
        var draft = FixtureOnly.Replace("## What to build", "The previous report used acceptance-gate-attempts.\n\n## What to build")
            .Replace("Add a gate-stats replay over acceptance-gate-attempts.", buildItem);
        Assert.True(AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft).Passed);
        Assert.DoesNotContain(AuthorBriefDraftChecks.Run(draft, CliAuthorDraftCommandTests.Fixture.MainSha,
            new CliAuthorDraftCommandTests.FakeRepository()), check => check.Name == Kind);
    }

    [Theory]
    [InlineData("Add a report. It reads goal-events. The legacy replay used acceptance-gate-attempts.")]
    [InlineData("Add a report; it reads goal-events; the legacy replay used acceptance-gate-attempts.")]
    [InlineData("Add a report over generated fixtures; add a census over goal-events; the legacy replay used acceptance-gate-attempts.")]
    [InlineData("Add a report (reads goal-events) (the prior replay read acceptance-gate-attempts).")]
    [InlineData("Add a report (reads goal-events) (the former candidate scorer loaded acceptance-gate-attempts).")]
    [InlineData("Add a report (reads goal-events) (the former candidate scorer had loaded acceptance-gate-attempts).")]
    [InlineData("Add a report (reads goal-events) (the former candidate scorer had already loaded acceptance-gate-attempts).")]
    public void Run_FollowupBuildStatement_OnlyAttributesTheNewOperationSource(string buildItem)
    {
        var draft = FixtureOnly.Replace("Add a gate-stats replay over acceptance-gate-attempts.", buildItem);
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft);
        Assert.False(result.Passed);
        Assert.Contains("goal-events", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("acceptance-gate-attempts", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("capture command `gate-stats export --days 7`", "capture command")]
    [InlineData("every record kind", "one record kind")]
    [InlineData("default window", "last day")]
    [InlineData("At least 2 of the 2", "At least 1 of the 2")]
    public void Run_IncompleteRealismDeclaration_Fails(string original, string replacement)
    {
        var draft = Complete.Replace(original, replacement, StringComparison.Ordinal);
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft);
        Assert.False(result.Passed);
        Assert.Contains("realism", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wall time at most 5 seconds", "wall time at least 5 seconds")]
    [InlineData("temp bytes at most 8 MiB", "temp bytes at most 8")]
    [InlineData("the captured fixture", "fixture `Fixtures/other.json`")]
    public void Run_CostRequiresTwoUpperBoundsOnTheCapturedFixture(string original, string replacement)
    {
        var draft = Complete.Replace(original, replacement, StringComparison.Ordinal);
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft);
        Assert.False(result.Passed);
        Assert.Contains("cost-bound", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_RealismAndCostInOneCriterion_Fails()
    {
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(AddCriteria(FixtureOnly, $"{Realism} {Cost}"));
        Assert.False(result.Passed);
        Assert.Contains("cost-bound", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("> ", "", "")]
    [InlineData("", "~~~markdown\n", "\n~~~")]
    [InlineData("", "\n## Examples\n", "")]
    public void Run_IllustrativeCommitments_DoNotCount(string prefix, string open, string close)
    {
        var draft = $"{FixtureOnly}\n\n{open}{prefix}2. {Realism}\n{prefix}3. {Cost}{close}";
        Assert.False(AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft).Passed);
    }

    [Fact]
    public void Run_NumberedCriterionWithIndentedContinuation_Passes()
    {
        var draft = Complete.Replace("Use capture command", "\r\n   Use capture command", StringComparison.Ordinal);
        Assert.True(AuthorBriefDraftRuntimeRecordRealismCheck.Run(draft).Passed);
    }

    [Theory]
    [InlineData("operator-intents")]
    [InlineData("conduct-events")]
    [InlineData("goal-events")]
    [InlineData("acceptance-gate-attempts")]
    public void Run_MultipleBuildItems_RequireCoverageForEach(string secondRoot)
    {
        var draft = FixtureOnly.Replace("## Acceptance criteria",
            $"2. Add a daily census over {secondRoot}.\n\n## Acceptance criteria", StringComparison.Ordinal);
        var failed = AuthorBriefDraftRuntimeRecordRealismCheck.Run(
            AddCriteria(draft, $"For build item 1, {Realism}", $"For build item 1, {Cost}"));
        Assert.False(failed.Passed);
        Assert.Contains(secondRoot, failed.Detail, StringComparison.Ordinal);
        Assert.Contains("realism for build item 2", failed.Detail, StringComparison.Ordinal);
        Assert.Contains("cost-bound for build item 2", failed.Detail, StringComparison.Ordinal);

        Assert.True(AuthorBriefDraftRuntimeRecordRealismCheck.Run(
            AddCriteria(draft, $"For both operations, {Realism}", $"For both operations, {Cost}")).Passed);
    }

    [Fact]
    public void Run_MultipleOperationsInOneItem_RequireCoverageForEach()
    {
        var draft = FixtureOnly.Replace("a gate-stats replay over acceptance-gate-attempts.",
            "a weekly report over acceptance-gate-attempts and a daily census over goal-events.",
            StringComparison.Ordinal);
        var partial = AddCriteria(draft, $"For the weekly report, {Realism}", $"For the weekly report, {Cost}");
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(partial);
        Assert.False(result.Passed);
        Assert.Contains("goal-events", result.Detail, StringComparison.Ordinal);

        Assert.True(AuthorBriefDraftRuntimeRecordRealismCheck.Run(
            AddCriteria(draft, $"For both operations, {Realism}", $"For both operations, {Cost}")).Passed);
    }

    [Theory]
    [InlineData("5491c951", "acceptance-gate-attempts", false)]
    [InlineData("86aae00a", "cost-goal-outcomes", true)]
    [InlineData("3548eeb7", null, false)]
    [InlineData("94413821", null, false)]
    [InlineData("c4e8b118", null, false)]
    [InlineData("5c5955dc", null, false)]
    [InlineData("9ce6756a", null, false)]
    public void Run_CapturedBrief_MatchesExpectedVerdict(string goal, string? blockedRoot, bool missingNamedRecords)
    {
        var path = Assert.Single(Corpus(), file => Path.GetFileName(file).StartsWith(goal, StringComparison.Ordinal));
        var result = AuthorBriefDraftRuntimeRecordRealismCheck.Run(File.ReadAllText(path));
        Assert.Equal(blockedRoot is null, result.Passed);
        if (blockedRoot is not null)
            Assert.Contains(blockedRoot, result.Detail, StringComparison.Ordinal);
        Assert.Equal(missingNamedRecords, result.Detail.Contains("named-records", StringComparison.Ordinal));
    }

    [Fact]
    public void CapturedCorpus_ContainsSevenGoalBriefs() => Assert.Equal(7, Corpus().Count());

    private static IEnumerable<string> Corpus() =>
        Directory.EnumerateFiles(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(),
                "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Fixtures", "RuntimeRecordRealism"), "*.md")
            .Where(path => Path.GetFileName(path) != "README.md");

    private static string AddCriteria(string draft, params string[] criteria) =>
        draft + "\n" + string.Join('\n', criteria.Select((text, index) => $"{index + 2}. {text}"));
}
