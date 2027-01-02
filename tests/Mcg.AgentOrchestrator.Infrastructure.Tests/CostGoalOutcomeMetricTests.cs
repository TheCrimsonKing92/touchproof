using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: pure parsing or an owned workspace/database; model and git are fake.
public sealed class CostGoalOutcomeMetricTests
{
    private const string ValidLine = "metric: selection-milliseconds; direction: decrease; target: 20%; window: 5 gates";
    private const string NoneLine = "metric: none; reason: tick step cost is not a gate measure";

    [Theory]
    [InlineData("", "no well-formed ## Outcome metric line")]
    [InlineData("## Outcome metric\nmetric: unknown; direction: decrease; target: 20%; window: 5 gates", "unknown metric 'unknown'")]
    [InlineData("## Outcome metric\nmetric: process-launches; direction: decrease; window: 5 gates", "has no target")]
    [InlineData("## Outcome metric\nmetric: process-launches; direction: decrease; target: ; window: 5 gates", "has no target")]
    public void Check_MissingOrInvalidDeclaration_NamesDefect(string markdown, string detail)
    {
        var check = CostGoalOutcomeMetric.Check(markdown, true);
        Assert.Equal("cost-goal-outcome-metric", check.Name);
        Assert.False(check.Passed);
        Assert.Contains(detail, check.Detail);
        Assert.Contains("direction: decrease|increase", check.Detail);
        Assert.Contains("When no listed metric measures what the goal changes, use `metric: none; reason: <text>` as the only metric line.", check.Detail);
    }

    [Fact]
    public void NoneReasonPreservesSemicolonProse()
    {
        const string reason = "measurement slice;  the cut is filed from its ranking; note: target: later";
        const string line = "metric: none; reason: " + reason;
        Assert.Empty(CostGoalOutcomeMetric.Parse("## Outcome metric\n" + line).Defects);
        Assert.Equal(reason, CostGoalOutcomeMetric.NoneDeclaration(line).Reason);
    }

    [Theory]
    [InlineData(NoneLine + "; trailing text")]
    [InlineData(NoneLine)]
    [InlineData("\r\nNo listed measure applies.\r\n- `REASON : tick cost: no gate measure ; METRIC : none`")]
    public void Parse_SoleReasonedNoneDeclaration_HasNoMetricsOrDefects(string section)
    {
        var (metrics, defects) = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + section);

        Assert.Empty(defects);
        Assert.Empty(metrics);
    }

    [Theory]
    [InlineData(NoneLine + "; RoLe : Developer", "has unexpected fields")]
    [InlineData("metric: none", "has no reason")]
    [InlineData("metric: none; reason: \t", "has a blank reason")]
    [InlineData(NoneLine + "; target: 1", "has unexpected fields")]
    [InlineData(NoneLine + "; reason: duplicate", "has unexpected fields")]
    [InlineData(NoneLine + "; metric: none", "has unexpected fields")]
    [InlineData(NoneLine + "\n" + ValidLine, "must be the only metric line")]
    [InlineData(ValidLine + "\n" + NoneLine, "must be the only metric line")]
    [InlineData(NoneLine + "\n" + NoneLine, "must be the only metric line")]
    [InlineData(NoneLine + "\nmetric: unlisted", "must be the only metric line")]
    public void Parse_InvalidNoneDeclaration_NamesDefect(string section, string detail)
    {
        var (_, defects) = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + section);

        Assert.Contains(defects, defect => defect.Contains($"metric 'none' {detail}", StringComparison.Ordinal));
    }

    [Fact]
    public void Render_NoListedMetricApplies_InstructsAuthorToDeclareNone()
    {
        var item = new BacklogItem("item", "Reduce tick step cost", "Reduce work per tick", BacklogItemStatus.Open,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
        var prompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha);
        var instruction = Assert.Single(prompt.ReplaceLineEndings("\n").Split('\n'),
            line => line.Contains("`metric: none; reason: <why no closed-set metric measures this>`", StringComparison.Ordinal));

        Assert.Contains("no listed metric measures what the goal changes, declare", instruction);
        Assert.Contains("as the only metric line under `## Outcome metric`", instruction);
        Assert.Contains("Never pick the nearest listed metric.", instruction);
        Assert.Contains("A correctness-only goal carries no cost metric line.", instruction);
        Assert.Contains(string.Join(", ", CostGoalOutcomeMetric.MetricNames), instruction);
    }

    [Theory]
    [InlineData("selection-milliseconds", "gates")]
    [InlineData("tick-step-milliseconds:board-fill", "ticks")]
    [InlineData("worker-turns-per-session", "sessions")]
    public void Check_ValidMetricRequiresProtocolAndNamesItsWindowUnit(string name, string unit)
    {
        var markdown = $"## Outcome metric\nmetric: {name}; direction: decrease; target: 20%; window: 5 {unit}";
        var parsed = CostGoalOutcomeMetric.Parse(markdown);
        var sentence = CostGoalOutcomeProtocol.Sentence;

        Assert.Empty(parsed.Defects);
        Assert.Equal(new OutcomeMetricLine(name, "decrease", "20%", 5), Assert.Single(parsed.Metrics));
        Assert.Contains(unit, sentence, StringComparison.Ordinal);
        Assert.Contains("using the median (the mean for full-gate-rate)", sentence, StringComparison.Ordinal);

        var missing = CostGoalOutcomeMetric.Check(markdown, true);
        Assert.False(missing.Passed);
        Assert.Contains($"\"{sentence}\"", missing.Detail, StringComparison.Ordinal);
        Assert.True(CostGoalOutcomeMetric.Check(markdown + "\n" + sentence, true).Passed);
    }

    [Fact]
    public void Check_ProtocolMustMatchInUnfencedOutcomeSection()
    {
        var markdown = "## Outcome metric\r\n" + ValidLine + "\r\n";
        var sentence = CostGoalOutcomeProtocol.Sentence;

        Assert.False(CostGoalOutcomeMetric.Check(markdown + "```text\r\n" + sentence + "\r\n```", true).Passed);
        Assert.False(CostGoalOutcomeMetric.Check(markdown + "## Scope\r\n" + sentence, true).Passed);
        Assert.False(CostGoalOutcomeMetric.Check(markdown + sentence.ToUpperInvariant(), true).Passed);
        Assert.True(CostGoalOutcomeMetric.Check(markdown + "- " + sentence, true).Passed);
    }

    [Fact]
    public void Check_NonePassesWithoutProtocol()
    {
        Assert.True(CostGoalOutcomeMetric.Check("## Outcome metric\n" + NoneLine, true).Passed);
    }

    [Fact]
    public void Prompts_CostBrief_ShareProtocolAndExcludeMetricFromCriteria()
    {
        var item = new BacklogItem("item", "Reduce gate cost", "Reduce time spent selecting tests",
            BacklogItemStatus.Open, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, Tags: "cost");
        var sentence = CostGoalOutcomeProtocol.Sentence;
        var authorPrompt = AuthorBriefDraftPrompt.Render(item, ConductorLessonSelection.Empty,
            CliAuthorDraftCommandTests.Fixture.MainSha);
        var objective = "Expected effect: reduce gate cost\n## Outcome metric\n" + ValidLine + "\n" + sentence;
        var refinerPrompt = SpecRefinerPlanner.BuildPrompt(objective);

        Assert.Contains($"\"{sentence}\" unchanged below the metric line", authorPrompt, StringComparison.Ordinal);
        Assert.Contains($"When the OBJECTIVE's `## Outcome metric` section contains \"{sentence}\", " +
            "treat the metric as a post-landing measurement outside the acceptance criteria, " +
            "derive no completion claim from it, and raise no clarification about how it is evaluated.",
            refinerPrompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("selection-milliseconds")]
    [InlineData("executed-class-count")]
    [InlineData("gate-test-cpu-seconds")]
    [InlineData("full-gate-rate")]
    [InlineData("process-launches")]
    [InlineData("replay-selected-classes")]
    [InlineData("replay-missed-failures")]
    [InlineData("worker-turns-per-session")]
    [InlineData("worker-input-volume-per-session")]
    public void Check_ClosedMetricName_ParsesAndPasses(string name)
    {
        var markdown = "## Outcome metric\n" + ValidLine.Replace("selection-milliseconds", name) + "\n" +
            CostGoalOutcomeProtocol.Sentence;
        Assert.True(CostGoalOutcomeMetric.Check(markdown, true).Passed);
        var parsed = CostGoalOutcomeMetric.Parse(markdown);
        Assert.Empty(parsed.Defects);
        Assert.Equal(new OutcomeMetricLine(name, "decrease", "20%", 5), Assert.Single(parsed.Metrics));
    }

    [Theory]
    [InlineData("owned-root-reap")]
    [InlineData("board-fill")]
    [InlineData("kernel-merge")]
    [InlineData("attempt-census")]
    public void Filing_TickStepAcceptsNamedStepAndTickWindow(string step)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var name = $"tick-step-milliseconds:{step}";
        var markdown = $"Expected effect: reduce tick cost\n## Outcome metric\n" +
            $"metric: {name}; direction: decrease; target: 20%; window: 30 ticks";

        Assert.True(CostGoalOutcomeMetric.Check(markdown + "\n" + CostGoalOutcomeProtocol.Sentence, true).Passed);
        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", markdown, null, fixture.Workspace, null);

        Assert.NotNull(filing);
        Assert.Equal(new OutcomeMetricLine(name, "decrease", "20%", 30), Assert.Single(filing.Baselines).Line);
    }

    [Theory]
    [InlineData("tick-step-milliseconds:no-such-step", "30 ticks", "", "unknown tick step 'no-such-step'")]
    [InlineData("tick-step-milliseconds:Owned-Root-Reap", "30 ticks", "", "unknown tick step 'Owned-Root-Reap'")]
    [InlineData("tick-step-milliseconds:remainder", "30 ticks", "", "unknown tick step 'remainder'")]
    [InlineData("tick-step-milliseconds:<step>", "30 ticks", "", "unknown tick step '<step>'")]
    [InlineData("selection-milliseconds", "5 gates", "tick-step-milliseconds:owned-root-reap", "cannot be a guard")]
    [InlineData("selection-milliseconds", "5 gates", "tick-step-milliseconds:<step>", "cannot be a guard")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "30 ticks", "tick-step-milliseconds:board-fill", "cannot carry a guard")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "30 ticks", "executed-class-count", "cannot carry a guard")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "30 ticks", "replay-missed-failures", "cannot carry a guard")]
    public void Filing_TickStepDefectFailsDraftCheckAndCapture(string name, string window, string guard, string defect)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        var markdown = $"Expected effect: reduce tick cost\n## Outcome metric\n" +
            $"metric: {name}; direction: decrease; target: 20%; window: {window}";
        if (guard.Length > 0) markdown += $"; guard: {guard}; must-not-increase";

        var check = CostGoalOutcomeMetric.Check(markdown, true);

        Assert.False(check.Passed);
        Assert.Contains(defect, check.Detail);
        if (guard.Length == 0)
        {
            var allowed = ConductorTickStepLedger.PrewalkNames.Concat(ConductorTickStepLedger.SweepNames)
                .Concat(ConductorTickStepLedger.KernelReloadNames).Concat(ConductorTickStepLedger.AdmissionNames);
            Assert.Contains($"Allowed steps: {string.Join(", ", allowed)}", check.Detail);
        }
        var error = Assert.Throws<InvalidOperationException>(() =>
            CostGoalOutcomeMetric.CaptureAtFiling("goal-file", markdown, null, fixture.Workspace, null));
        Assert.Contains(check.Detail, error.Message);
        Assert.Contains(CostGoalOutcomeMetric.OverrideFlag, error.Message);

        const string reason = "reviewed metric exception";
        var filing = CostGoalOutcomeMetric.CaptureAtFiling("goal-file", markdown, null, fixture.Workspace, reason);

        Assert.Null(filing);
        var auditLine = Assert.Single(File.ReadAllLines(fixture.Workspace.ConductEventsLogPath));
        var audit = JsonSerializer.Deserialize<ConductEventRecord>(auditLine, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(audit);
        Assert.Equal("cost-goal-outcome-metric-override", audit.EventKind);
        Assert.Equal($"reason={reason}; failedChecks={check.Name}; detail={check.Detail}; backlogItem=none; source=goal-file",
            audit.Detail);
    }

    [Theory]
    [InlineData("tick-step-milliseconds:owned-root-reap", "30")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "30 gates")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "1 tick")]
    [InlineData("tick-step-milliseconds:owned-root-reap", "0 ticks")]
    [InlineData("selection-milliseconds", "30 ticks")]
    public void Check_TickWindowsRequireTheTickStepFamilyAndPositiveTicks(string name, string window)
    {
        var markdown = $"## Outcome metric\nmetric: {name}; direction: decrease; target: 20%; window: {window}";
        var check = CostGoalOutcomeMetric.Check(markdown, true);

        Assert.False(check.Passed);
        Assert.Contains($"invalid window '{window}'", check.Detail);
    }

    [Theory]
    [InlineData("worker-input-tokens-per-session")]
    [InlineData("worker-turns")]
    [InlineData("Worker-Turns-Per-Session")]
    public void Check_UnlistedWorkerMetric_RejectsAndListsAllowedNames(string name)
    {
        var markdown = "## Outcome metric\n" + ValidLine.Replace("selection-milliseconds", name);
        var check = CostGoalOutcomeMetric.Check(markdown, true);

        Assert.False(check.Passed);
        Assert.Contains($"unknown metric '{name}'", check.Detail);
        Assert.Contains("worker-turns-per-session, worker-input-volume-per-session", check.Detail);
    }

    [Theory]
    [InlineData("direction: sideways", "direction")]
    [InlineData("target: twenty", "target")]
    [InlineData("window: 0 gates", "window")]
    [InlineData("window: -2 gates", "window")]
    [InlineData("window: 1.5 gates", "window")]
    [InlineData("window: 999999999999 gates", "window")]
    public void Check_MalformedValue_RejectsDeclaration(string replacement, string field)
    {
        var original = field switch
        {
            "direction" => "direction: decrease", "target" => "target: 20%", _ => "window: 5 gates"
        };
        var check = CostGoalOutcomeMetric.Check("## Outcome metric\n" + ValidLine.Replace(original, replacement), true);
        Assert.False(check.Passed);
        Assert.Contains(field, check.Detail);
    }

    [Theory]
    [InlineData("; target: 1")]
    [InlineData("; typo: ignored")]
    public void Check_DuplicateOrExtraField_Fails(string suffix)
    {
        var check = CostGoalOutcomeMetric.Check("## Outcome metric\n" + ValidLine + suffix, true);
        Assert.False(check.Passed);
        Assert.Contains("malformed or unexpected fields", check.Detail);
    }

    [Theory]
    [InlineData("must-not-increase")]
    [InlineData("must-not-decrease")]
    public void Parse_GuardAtEndOfMetricLine_PreservesNameAndRule(string rule)
    {
        var (metrics, defects) = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + ValidLine +
            $"; guard: replay-missed-failures; {rule}");

        Assert.Empty(defects);
        Assert.Equal(new OutcomeMetricGuard("replay-missed-failures", rule), Assert.Single(metrics).Guard);
    }

    [Fact]
    public void Parse_EscapedFailureCount_IsListedAndAcceptedAsANonIncreasingGuard()
    {
        var (metrics, defects) = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + ValidLine +
            "; guard: escaped-failure-count; must-not-increase");

        Assert.Empty(defects);
        Assert.Equal(new OutcomeMetricGuard("escaped-failure-count", "must-not-increase"),
            Assert.Single(metrics).Guard);
        Assert.Contains("escaped-failure-count", CostGoalOutcomeMetric.MetricNames);
    }

    [Theory]
    [InlineData("metric: escaped-failure-count; direction: decrease; target: 0; window: 5 gates",
        "metric 'escaped-failure-count' can only be a guard")]
    [InlineData(ValidLine + "; guard: escaped-failure-count; must-not-decrease",
        "guard 'escaped-failure-count' requires must-not-increase")]
    [InlineData(ValidLine + "; guard: escaped-failures-count; must-not-increase",
        "metric 'selection-milliseconds' has an unknown guard metric 'escaped-failures-count'")]
    public void Parse_InvalidEscapedFailureCountDeclaration_NamesDefect(string line, string defect)
    {
        var (metrics, defects) = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + line);

        Assert.Empty(metrics);
        Assert.Equal(defect, Assert.Single(defects));
    }

    [Fact]
    public void Filing_EscapedFailureCountGuard_StartsAtZeroWithOneSample()
    {
        var filedAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var unguarded = new OutcomeMetricLine("selection-milliseconds", "decrease", "20%", 3);
        var ledgerGuard = unguarded with { Guard = new("escaped-failure-count", "must-not-increase") };
        var gateGuard = unguarded with { Guard = new("full-gate-rate", "must-not-increase") };
        var baselines = CostGoalOutcomeMetric.BaselinesAt([ledgerGuard, unguarded, gateGuard],
        [
            CostGoalOutcomeBaselineTests.Gate("first", filedAt.AddHours(-3), 90, reason: "Full"),
            CostGoalOutcomeBaselineTests.Gate("second", filedAt.AddHours(-2), 100),
            CostGoalOutcomeBaselineTests.Gate("third", filedAt.AddHours(-1), 110)
        ], filedAt);

        Assert.Collection(baselines,
            baseline => Assert.Equal(new OutcomeMetricBaseline(ledgerGuard, 100, 3, null, new(0, 1)), baseline),
            baseline => Assert.Equal(new OutcomeMetricBaseline(unguarded, 100, 3, null), baseline),
            baseline => Assert.Equal(new OutcomeMetricBaseline(gateGuard, 100, 3, null, new(1d / 3, 3)), baseline));
    }

    [Theory]
    [InlineData("; guard: unrecorded; must-not-increase", "unknown guard metric")]
    [InlineData("; guard: full-gate-rate", "invalid guard rule")]
    [InlineData("; guard: full-gate-rate; decrease", "invalid guard rule")]
    [InlineData("; guard: full-gate-rate; must-not-increase; guard: full-gate-rate; must-not-decrease",
        "malformed or unexpected fields")]
    public void Parse_MalformedGuard_RejectsTheLine(string suffix, string defect)
    {
        var parsed = CostGoalOutcomeMetric.Parse("## Outcome metric\n" + ValidLine + suffix);

        Assert.Empty(parsed.Metrics);
        Assert.Contains(parsed.Defects, message => message.Contains(defect, StringComparison.Ordinal));
    }

    [Fact]
    public void Check_OneBadLineAmongValidLines_Fails()
    {
        var check = CostGoalOutcomeMetric.Check("## Outcome metric\n" + ValidLine + "\n" +
            ValidLine.Replace("selection-milliseconds", "unrecorded"), true);
        Assert.False(check.Passed);
        Assert.Contains("unknown metric 'unrecorded'", check.Detail);
    }

    [Theory]
    [InlineData("Expected effect: fewer gates", true)]
    [InlineData("Intro\r\nExpected effect: fewer gates", true)]
    [InlineData(" Expected effect: fewer gates", false)]
    [InlineData("**Expected effect**: fewer gates", false)]
    [InlineData("## Expected effect", false)]
    [InlineData("expected effect: fewer gates", false)]
    [InlineData("An ordinary brief", false)]
    public void Check_TextSignal_UsesLiteralLinePrefix(string markdown, bool cost)
    {
        Assert.Equal(cost, CostGoalOutcomeMetric.IsCostBrief(markdown, false));
        Assert.Equal(!cost, CostGoalOutcomeMetric.Check(markdown, false).Passed);
    }

    [Theory]
    [InlineData("", "79801150abcdef", true)]
    [InlineData("", "12345678abcdef", false)]
    [InlineData("cost", null, true)]
    [InlineData("other,CoSt\tmore", null, true)]
    [InlineData("costly pre-cost", null, false)]
    [InlineData("", null, false)]
    public void Classification_BacklogSignals_UseDirectEpicAndCompleteTag(
        string tags, string? epicId, bool cost)
    {
        var instant = DateTimeOffset.Parse("2026-11-17T00:00:00Z");
        var item = new BacklogItem("item", "title", "body", BacklogItemStatus.Open, instant, instant, null, Tags: tags);
        var flag = CostGoalOutcomeMetric.IsCostBacklogItem(item, epicId);
        Assert.Equal(cost, flag);
        Assert.Equal(!cost, CostGoalOutcomeMetric.Check("Ordinary brief", flag).Passed);
    }

    [Fact]
    public void Check_FencedOrOtherSectionExample_DoesNotCount()
    {
        foreach (var markdown in new[]
        {
            "## Outcome metric\n```text\n" + ValidLine + "\n```",
            "## Outcome metric\n## Scope\n" + ValidLine,
            "```md\n## Outcome metric\n" + ValidLine + "\n```"
        })
            Assert.False(CostGoalOutcomeMetric.Check(markdown, true).Passed);
    }

    [Fact]
    public void Parse_ListAndBacktickDeclarationWithCrLf_ReturnsTypedValues()
    {
        var parsed = CostGoalOutcomeMetric.Parse("## OUTCOME METRIC\r\n- `metric: process-launches; direction: increase; target: +1.5; window: 1 gate`\r\n## Scope\r\n");
        Assert.Empty(parsed.Defects);
        Assert.Equal(new OutcomeMetricLine("process-launches", "increase", "+1.5", 1), Assert.Single(parsed.Metrics));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AuthorPaths_CostTagOrEpicWithoutMetric_KeepStoresUnchanged(bool revision, bool costEpic)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        byte[]? portfolioBefore = null;
        if (costEpic)
        {
            const string epicId = "79801150abcdef0123456789abcdef01";
            var portfolio = new PortfolioStore(fixture.Workspace.PortfolioStorePath);
            var epic = await portfolio.AddEpicAsync("Cost goals");
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = fixture.Workspace.PortfolioStorePath, Pooling = false
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE epics SET id = $id WHERE id = $original";
                command.Parameters.AddWithValue("$id", epicId);
                command.Parameters.AddWithValue("$original", epic.Id);
                Assert.Equal(1, command.ExecuteNonQuery());
                // Make accidental setup observable even with a current schema version.
                // Membership reads do not require this optional lookup index.
                command.CommandText = "DROP INDEX idx_epics_title";
                command.ExecuteNonQuery();
            }
            await portfolio.AssignBacklogItemToEpicAsync(fixture.Item.Id, epicId);
            Assert.Equal(epicId, (await PortfolioStore.OpenReadOnly(fixture.Workspace.PortfolioStorePath)
                .GetBacklogMembershipAsync(fixture.Item.Id))!.EpicId);
            portfolioBefore = File.ReadAllBytes(fixture.Workspace.PortfolioStorePath);
        }
        else
            await fixture.Store.UpdateAsync(fixture.Item.Id, new BacklogItemUpdate(Tags: "cost"));
        var databaseBefore = File.ReadAllBytes(fixture.Workspace.BacklogStorePath);
        var sourceItem = AuthorBriefDraftBacklog.Read(fixture.Workspace.BacklogStorePath, fixture.Item.Id);
        if (costEpic) Assert.False(BoardFillReadyItemSelector.HasTag(sourceItem, "cost"));
        else Assert.Equal("cost", sourceItem.Tags);
        WorkerProcessRunResult Draft() => new(0, JsonSerializer.Serialize(new
        {
            kind = "draft", markdown = CliAuthorDraftCommandTests.ValidMarkdown
        }), "");
        IReadOnlyList<AuthorBriefDraftCheck> checks;
        if (revision)
        {
            var revise = ConductorBoardFillHost.CreateRevisionSeam(fixture.Workspace,
                (_, _) => Task.FromResult(Draft()), fixture.Repository);
            var result = await revise(new(fixture.Item.Id, CliAuthorDraftCommandTests.Fixture.MainSha,
                "Correct the draft."), CancellationToken.None);
            checks = result.Checks;
        }
        else
        {
            var outcome = AuthorBriefDraftService.Run(fixture.Item.Id, fixture.Workspace,
                new((_, _) => Task.FromResult(Draft()), fixture.Repository), fixture.Output, fixture.Error);
            Assert.Equal(1, outcome.ExitCode);
            checks = outcome.Checks;
        }
        var check = Assert.Single(checks, check => check.Name == CostGoalOutcomeMetric.CheckName);
        Assert.False(check.Passed);
        Assert.Contains("no well-formed ## Outcome metric line", check.Detail);
        Assert.All(checks.Where(check => check.Name != CostGoalOutcomeMetric.CheckName), check => Assert.True(check.Passed, check.Detail));
        Assert.Equal(databaseBefore, File.ReadAllBytes(fixture.Workspace.BacklogStorePath));
        if (portfolioBefore is not null)
            Assert.Equal(portfolioBefore, File.ReadAllBytes(fixture.Workspace.PortfolioStorePath));
    }
}
