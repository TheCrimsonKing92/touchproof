using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure Markdown checks and prompt rendering.
public sealed class AuthorBriefDraftCostCeilingTestCheckTests
{
    [Theory]
    [InlineData("Assert no ls-files --cached launch when the reader serves the read.")]
    [InlineData("Assert that `git status` runs.")]
    [InlineData("Assert that `git status` runs at least twice.")]
    [InlineData("Assert that `git status` runs on two records.")]
    [InlineData("Assert at least 2 git starts.")]
    [InlineData("Assert at most 12 records.")]
    [InlineData("Run the replay on the captured fixture with wall time at most 5 seconds and temp bytes at most 8 MiB. Developer owns; Acceptance executes. TEST-VERIFIABLE.")]
    [InlineData("Never add a test that asserts at most 12 launches.")]
    [InlineData("The previous test used to assert at most 12 launches.")]
    [InlineData("Read the existing size ceiling row.")]
    public void ObserverOrUnrelatedRequestPasses(string request)
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("## Acceptance criteria\n1. " + request);
        Assert.True(check.Passed, check.Detail);
    }

    [Theory]
    [InlineData("Assert at most 12 git starts.")]
    [InlineData("Add a test for exactly zero launches.")]
    [InlineData("Assert no more than twelve prepared repositories.")]
    [InlineData("Assert that `git status` runs twice.")]
    [InlineData("Assert that git status runs at most MAX_RUNS times.")]
    [InlineData("Pin the file size to `MaxBytes`.")]
    [InlineData("Assert the line count <= MAX_LINES.")]
    [InlineData("Add a test that enforces a duration budget.")]
    public void RejectsCostCriterion(string request)
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("## Acceptance criteria\n7. " + request);
        Assert.False(check.Passed);
        Assert.Contains("criterion 7", check.Detail);
    }

    [Fact]
    public void BuildItemRaisingSizeCeilingFailsUnlessFenced()
    {
        const string draft = "## What to build\n4. ";
        const string edit = "Raise the existing size ceiling row.";
        var check = AuthorBriefDraftCostCeilingTestCheck.Run(draft + edit);
        Assert.False(check.Passed);
        Assert.Contains("build item 4", check.Detail);
        Assert.True(AuthorBriefDraftCostCeilingTestCheck.Run(draft + "Example:\n  ~~~md\n" + edit + "\n  ~~~").Passed);
        Assert.True(AuthorBriefDraftCostCeilingTestCheck.Run(draft + "Example:\n```\n" + edit).Passed);
    }

    [Fact]
    public void ReportsEachItemOnceInOrderAndUsesExistingMetric()
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("""
            ## What to build
            4. Edit the existing size ceiling row. Raise the ceiling row.
            ## Acceptance criteria
            2. Add coverage:
               1. Assert at most 12 git starts.
            ## Outcome metric
            metric: none
            """);
        Assert.False(check.Passed);
        Assert.Contains("build item 4, criterion 2.", check.Detail);
        Assert.Contains("outcome metric already measures the result from recorded data", check.Detail);
    }

    [Fact]
    public void WithoutMetricListsClosedSetAndReason()
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("## Acceptance criteria\n1. Assert zero launches.\n~~~\n## Outcome metric\n~~~");
        Assert.False(check.Passed);
        foreach (var metric in CostGoalOutcomeMetric.MetricNames)
            Assert.Contains(metric, check.Detail);
        Assert.Contains("metric: none; reason:", check.Detail);
    }

    [Fact]
    public void RenderIncludesCeilingRuleOnceAndRetainsMeasurementRule()
    {
        var item = new BacklogItem("item", "Draft title", "Draft body", BacklogItemStatus.Open,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var prompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha);
        const string rule = "Never add a committed test, assertion or constant that pins a count, budget, upper bound or ceiling on launches, git starts, prepared fixtures or repositories, file sizes, line counts or durations. Never raise or edit an existing ceiling row. The outcome metric measures cost. A launch observer may assert that a specific command does or does not run without a total-count constraint.";
        Assert.Single(prompt.ReplaceLineEndings("\n").Split('\n'), line => line == rule);
        Assert.Contains("Unless the backlog item is tagged measure, never draft work that only adds timers, counters or census output", prompt);
        Assert.Empty(GoalReadinessPreflight.FindHighRiskSignals(rule));
    }
}
