using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure Markdown checks and prompt rendering.
public sealed class AuthorBriefDraftCostCeilingTestCheckTests
{
    [Theory]
    [InlineData("Assert no ls-files --cached launch when the reader serves the read.")]
    [InlineData("Assert no `git fetch` launch once the cache is warm.")]
    [InlineData("Assert `git fetch` does not launch once the cache is warm.")]
    [InlineData("Assert that `git status` runs once the lock is released.")]
    [InlineData("Assert `git fetch` does not launch once CI is green.")]
    [InlineData("Assert no `git ls-files --cached` launch once `GitLsFilesReader` has cached the index.")]
    [InlineData("Assert that `git status` runs once `GitLsFilesReader` releases the lock.")]
    [InlineData("Assert `git fetch` does not launch once at least one gate is green.")]
    [InlineData("Assert no `git rev-parse --absolute-git-dir` launch under GIT_DIR.")]
    [InlineData("Assert the CLI launches `git status` under GIT_WORK_TREE.")]
    [InlineData("Assert that under GIT_DIR the CLI never launches `git fetch`.")]
    [InlineData("Assert the CLI launches `git status` within GIT_WORK_TREE.")]
    [InlineData("Assert no `git fetch` launch within GIT_DIR.")]
    [InlineData("Assert the GIT_DIR launch of `git rev-parse` sets the work tree.")]
    [InlineData("Assert no `git status` launch below GIT_WORK_TREE.")]
    [InlineData("Assert no `git fetch` launch under CI.")]
    [InlineData("Assert no `git ls-files --cached` launch under `AcceptanceGateRunner`.")]
    [InlineData("Assert no `git ls-files --cached` launch is observed under `AcceptanceGateRunner`.")]
    [InlineData("Assert the CLI launches `git status` under CI.")]
    [InlineData("Assert that under CI the CLI never launches `git fetch`.")]
    [InlineData("Assert the fixed `GitLsFilesReader` launches `git status`.")]
    [InlineData("Assert that `git status` runs.")]
    [InlineData("Assert that `git status` runs at least twice.")]
    [InlineData("Assert that `git status` runs on two records.")]
    [InlineData("Assert at least 2 git starts.")]
    [InlineData("Assert over 12 git starts.")]
    [InlineData("Assert at least 950 lines when more than one gate runs.")]
    [InlineData("Assert launches remain above 12.")]
    [InlineData("Assert git starts per gate stay at most 12.")]
    [InlineData("Assert git starts for each cohort do not exceed 12.")]
    [InlineData("Add a test that pins a ceiling on records per git start.")]
    [InlineData("Raise the retry budget for ConductorBatchLoop.cs to 3.")]
    [InlineData("Delete `MergeTrainFixtureCostTests`, which pins 40 git starts.")]
    [InlineData("Remove the test that asserts 40 git starts.")]
    [InlineData("Retire the test pinning 40 git starts.")]
    [InlineData("Document the helper, which pins 40 git starts.")]
    [InlineData("Assert drain lines past the tick-end budget with liveGates=0.")]
    [InlineData("Assert more than twelve prepared repositories.")]
    [InlineData("Assert at most 12 records.")]
    [InlineData("Run the replay on the captured fixture with wall time at most 5 seconds and temp bytes at most 8 MiB. Developer owns; Acceptance executes. TEST-VERIFIABLE.")]
    [InlineData("Never add a test that asserts at most 12 launches.")]
    [InlineData("The previous test used to assert at most 12 launches.")]
    [InlineData("Read the existing size ceiling row.")]
    [InlineData("A committed test asserts that `AcceptanceGateRunner` launches `git ls-files --cached` only when the cache misses.")]
    [InlineData("Assert the CLI launches `git status`.")]
    [InlineData("Assert no launch of `GitLsFilesReader` when the cache is warm.")]
    [InlineData("Assert that `git status` does not run.")]
    [InlineData("Assert that the CLI launches `git status` when liveGates=0.")]
    [InlineData("The tests in `tests/Mcg.AgentOrchestrator.Infrastructure.Tests/ConductorContinuitySupervisorTickStallTests.cs` assert that a successor emitting live-gate drain lines past the tick-end budget is not cancelled, that drain lines with liveGates=0 leave the original deadline in force, and that a successor whose live-gate drain lines stop is cancelled with the tick-stall record one budget after the last such line. Developer owns; Acceptance executes. TEST-VERIFIABLE.")]
    public void ObserverOrUnrelatedRequestPasses(string request)
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("## Acceptance criteria\n1. " + request);
        Assert.True(check.Passed, check.Detail);
    }

    [Theory]
    [InlineData("Assert at most 12 git starts.")]
    [InlineData("Add `MergeTrainCohortWorkflowFixtureCostTests`, which asserts at most 12 git starts.")]
    [InlineData("Write a test, which pins prepared repositories to at most 4.")]
    [InlineData("Remove the duplicate fixture setup and assert at most 4 prepared repositories.")]
    [InlineData("Remove the old test and verify at most 4 prepared repositories.")]
    [InlineData("Delete the old assertion and commit a test, which pins 12 git starts.")]
    [InlineData("Remove the old test and add a test that pins 4 git starts.")]
    [InlineData("Retire the test pinning 40 git starts in favour of a test asserting at most 12 git starts.")]
    [InlineData("Remove the old test, add a test asserting at most 12 git starts.")]
    [InlineData("Assert git starts for the merge-train cohort stay at most 12.")]
    [InlineData("Assert git starts in AcceptanceCohortWorkflowTestsMergeTrain do not exceed 12.")]
    [InlineData("Add MergeTrainCohortWorkflowFixtureCostTests, which pins an upper bound on prepared repositories and git starts for AcceptanceCohortWorkflowTestsMergeTrain.")]
    [InlineData("Add a test that pins an upper bound on prepared repositories.")]
    [InlineData("Add a test that pins a ceiling on cold git starts.")]
    [InlineData("Assert exactly 12 cold git starts.")]
    [InlineData("Assert git starts must not exceed 12.")]
    [InlineData("Assert git starts are at most 12.")]
    [InlineData("Assert git starts must remain at most 12.")]
    [InlineData("Assert launches should stay below 12.")]
    [InlineData("Assert 12 additional cold git starts.")]
    [InlineData("Assert at most 4 new fixture repositories are prepared.")]
    [InlineData("Assert launches stay below 12.")]
    [InlineData("Add a test that fails when git starts exceed 12.")]
    [InlineData("Assert git starts do not exceed 12.")]
    [InlineData("Assert launches remain under 12.")]
    [InlineData("Assert launches stay under MAX_LAUNCHES.")]
    [InlineData("Assert the file size stays below `MaxSourceBytes`.")]
    [InlineData("Assert git starts equal MAX_GIT_STARTS.")]
    [InlineData("Assert the line count stays under MAX_LINES.")]
    [InlineData("Assert under MAX_RUNS cold git starts.")]
    [InlineData("Assert that `git status` runs once per cohort.")]
    [InlineData("Assert that `git status` runs once after startup.")]
    [InlineData("Assert that `git ls-files --cached` runs once at startup.")]
    [InlineData("Assert `git fetch` launches once before the merge.")]
    [InlineData("Assert that `git status` runs once.")]
    [InlineData("Assert `git fetch` launches at most once.")]
    [InlineData("Assert `git ls-files --cached` launches at most once per cohort.")]
    [InlineData("Assert `git fetch` launches exactly once.")]
    [InlineData("Assert that `git status` runs exactly once after startup.")]
    [InlineData("Assert at most 12 cold git starts.")]
    [InlineData("Assert at most 4 fixture repositories are prepared.")]
    [InlineData("Assert at most 12 git starts over the merge-train cohort.")]
    [InlineData("Assert not more than 12 git starts.")]
    [InlineData("Assert at most 12 git starts when more than one gate runs.")]
    [InlineData("Assert at most 950 lines over the whole file.")]
    [InlineData("Assert the merge train creates at most 4 repositories.")]
    [InlineData("Assert MergeTrainCohortWorkflowTests prepares at most 3 fixtures.")]
    [InlineData("Assert the runner provisions at most 3 test fixtures.")]
    [InlineData("Add a test for exactly zero launches.")]
    [InlineData("Assert no more than twelve prepared repositories.")]
    [InlineData("Assert that `git status` runs twice.")]
    [InlineData("Assert that git status runs at most MAX_RUNS times.")]
    [InlineData("Pin the file size to `MaxBytes`.")]
    [InlineData("Assert the line count <= MAX_LINES.")]
    [InlineData("Add a test that enforces a duration budget.")]
    [InlineData("Add MergeTrainFixtureCostTests asserting at most 12 git starts, down from the 40 the merge train currently uses.")]
    [InlineData("Assert that `git status` does not run and that total launches <= LaunchBudget.")]
    [InlineData("Assert at most RunnerBudget launches.")]
    [InlineData("Assert MAX_RUNS launches.")]
    [InlineData("Assert at most 950 lines.")]
    [InlineData("Assert the CLI launches `git status` at most once.")]
    public void RejectsCostCriterion(string request)
    {
        var check = AuthorBriefDraftCostCeilingTestCheck.Run("## Acceptance criteria\n7. " + request);
        Assert.False(check.Passed);
        Assert.Contains("criterion 7", check.Detail);
    }

    [Theory]
    [InlineData("Raise the existing size ceiling row.")]
    [InlineData("Raise the ceiling for ConductorBatchLoop.cs to 950 lines.")]
    [InlineData("Raise the line ceiling for ConductorBatchLoop.cs to 950.")]
    [InlineData("Raise ConductorBatchLoop.cs's ratchet to 950 lines.")]
    [InlineData("Relax the ceiling to 950 bytes.")]
    [InlineData("Raise the size ratchet for `ConductorBatchLoop.cs` to 950.")]
    [InlineData("Edit the file size ceiling for `ConductorBatchLoop.cs`.")]
    [InlineData("Change the `SourceSizeRatchet` entry for `ConductorBatchLoop.cs`.")]
    [InlineData("Bump `ConductorBatchLoop.cs` in the ratchet to `MaxLines`.")]
    [InlineData("Raise the size ceiling for `ConductorBatchLoop.cs` to 950 lines.")]
    [InlineData("Raise the `SourceSizeRatchet` row for `ConductorBatchLoop.cs` to 950.")]
    [InlineData("Bump `ConductorBatchLoop.cs` in the ratchet to 950 lines.")]
    [InlineData("Bump `ConductorBatchLoop.cs` in the ratchet from 900 to 950 lines.")]
    [InlineData("Raise the existing size ceiling row for ConductorBatchLoop.cs, which already exceeds it.")]
    public void BuildItemRaisingSizeCeilingFailsUnlessFenced(string edit)
    {
        const string draft = "## What to build\n4. ";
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
