using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each case owns its workspace, portfolio and event log.
public sealed class BoardFillProgramCoverageTests : CliCommandTestBase
{
    private protected override bool UsesGit => false;
    private readonly string root = CreateTempDirectory();

    [Fact]
    public async Task Select_UncoveredProgramBeatsHigherPriorityUntilUnmarked()
    {
        var path = Path.Combine(root, "portfolio.db");
        var store = new PortfolioStore(path);
        var covered = await store.AddEpicAsync("Covered");
        var uncovered = await store.AddEpicAsync("Uncovered");
        var other = await store.AddEpicAsync("Other");
        await store.UpdateEpicAsync(covered.Id, program: true);
        await store.UpdateEpicAsync(uncovered.Id, program: true);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(new GoalId(new string('f', 32)), "Active work");
        await store.AssignGoalToEpicAsync(goal.Id.Value, covered.Id);
        var high = BoardFillReadyItems.Item() with { Priority = BacklogPriorityLevels.High };
        var low = BoardFillReadyItems.Item('b') with { Priority = BacklogPriorityLevels.Low };
        await store.AssignBacklogItemToEpicAsync(high.Id, other.Id);
        await store.AssignBacklogItemToEpicAsync(low.Id, uncovered.Id);
        var ordered = BoardFillReadyItemSelector.OrderReady(
            [(low, BoardFillAssessmentTestFixture.Ready(low)), (high, BoardFillAssessmentTestFixture.Ready(high))],
            null, new HashSet<string> { low.Id, high.Id }, null, null, null).ToArray();
        Assert.Equal(high, ordered[0]);
        var choice = BoardFillProgramCoverage.Select(ordered, [goal], BoardFillProgramCoverage.Read(path));
        Assert.Equal(low, choice.Item);
        Assert.Equal("coverage", choice.Why);

        await store.UpdateEpicAsync(uncovered.Id, program: false);
        var fallback = BoardFillProgramCoverage.Select(ordered, [goal], BoardFillProgramCoverage.Read(path));
        Assert.Equal(high, fallback.Item);
        Assert.Equal("priority", fallback.Why);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Select_NoUncoveredReadyProgramMatchesExistingSelector(bool marked)
    {
        var path = Path.Combine(root, "portfolio.db");
        var store = new PortfolioStore(path);
        var covered = await store.AddEpicAsync("Covered");
        var idle = await store.AddEpicAsync("Idle");
        var goal = new AgentOrchestratorKernel().CreateGoal(new GoalId(new string('f', 32)), "Live");
        await store.AssignGoalToEpicAsync(goal.Id.Value, covered.Id);
        await store.UpdateEpicAsync(covered.Id, program: marked);
        await store.UpdateEpicAsync(idle.Id, program: marked);
        var first = BoardFillReadyItems.Item() with { Priority = BacklogPriorityLevels.High };
        var second = BoardFillReadyItems.Item('b') with { Priority = BacklogPriorityLevels.Low };
        var blocked = BoardFillReadyItems.Item('c');
        await store.AssignBacklogItemToEpicAsync(second.Id, covered.Id);
        await store.AssignBacklogItemToEpicAsync(blocked.Id, idle.Id);
        (BacklogItem Item, BacklogReadiness Ready)[] candidates =
        [
            (second, BoardFillAssessmentTestFixture.Ready(second)),
            (blocked, new(false, false, "blocked")),
            (first, BoardFillAssessmentTestFixture.Ready(first))
        ];
        var expected = BoardFillReadyItemSelector.SelectReady(candidates, null, null, null, null, null);
        var ordered = BoardFillReadyItemSelector.OrderReady(candidates, null, null, null, null, null).ToArray();
        var choice = BoardFillProgramCoverage.Select(ordered, [goal], BoardFillProgramCoverage.Read(path));
        Assert.Equal(first, expected);
        Assert.Equal(expected, choice.Item);
        Assert.Equal("priority", choice.Why);
    }

    [Theory]
    [InlineData(true, "coverage")]
    [InlineData(false, "priority")]
    public async Task ServiceTick_PersistsAndReportsChoice(bool marked, string why)
    {
        using var h = new BoardFillAssessmentTestFixture();
        var path = Path.Combine(h.Root, "portfolio.db");
        var store = new PortfolioStore(path);
        var epic = await store.AddEpicAsync("Work");
        await store.AssignBacklogItemToEpicAsync(h.Item.Id, epic.Id);
        await store.UpdateEpicAsync(epic.Id, program: marked);
        var host = new ConductorBoardFillHost(h.Store, (_, _) => h.Draft(), () => [h.Item],
            (_, _) => BoardFillAssessmentTestFixture.Ready,
            () => ConductorAutonomyPolicy.Permissive with { BoardFillMaxDraftsPerDay = 1 },
            new(h.EventPath, utcNow: () => h.Clock.UtcNow), _ => new HashSet<string> { h.Item.Id },
            () => h.Clock.UtcNow, new BoardFillAssessmentTestFixture.Verifier(
                (_, _, _) => Task.FromResult(BoardFillAssessmentTestFixture.Verified)),
            programCoverage: () => BoardFillProgramCoverage.Read(path));
        try
        {
            host.ServiceTick(h.Kernel);
            await PanelTestHarness.Signal(host.CurrentRound!, "draft and verification finished");
            host.ServiceTick(h.Kernel);
            var round = Assert.Single(h.Store.ReadAll());
            Assert.Equal(epic.Id, round.SelectedForEpicId);
            Assert.Equal(why, round.SelectionReason);
            using var entry = BoardFillTestHarness.Event(Assert.Single(BoardFillTestHarness.LifecycleEvents(h.EventPath)));
            Assert.Contains($"draft={h.DraftPath} epic={epic.Id[..8]} why={why} verified=",
                entry.RootElement.GetProperty("detail").GetString());
        }
        finally
        {
            host.Stop();
        }
    }

    [Fact]
    public async Task EpicDescribe_UpgradesLegacyEpicAndTogglesOnlyProgram()
    {
        var workspace = CreateRefinedWorkspace(root);
        var path = workspace.PortfolioStorePath;
        var store = new PortfolioStore(path);
        var epic = await store.AddEpicAsync("Existing", description: "Original scope");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE epics DROP COLUMN program;
                UPDATE store_schema_versions SET version = 3 WHERE store_name = 'portfolio';
                """;
            command.ExecuteNonQuery();
        }
        var upgraded = new PortfolioStore(path);
        Assert.False(Assert.Single(await upgraded.ListEpicsAsync()).Program);
        var kernel = new AgentOrchestratorKernel();
        foreach (var value in new[] { "on", "off" })
        {
            ExecuteCliAndCapture(["epic-describe", epic.Id, "--program", value], kernel, workspace);
            var saved = Assert.Single(await upgraded.ListEpicsAsync());
            Assert.Equal(value == "on", saved.Program);
            Assert.Equal("Original scope", saved.Description);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try { Directory.Delete(root, recursive: true); }
        finally { await base.DisposeAsync(); }
    }
}
