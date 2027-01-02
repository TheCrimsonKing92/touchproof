using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.App.ReadModels;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Terminal.Gui.Views;
using Xunit;

// Parallel-safe: fixed record inputs, isolated workspace and AsyncLocal console capture.
public sealed class EpicProgramCoverageLineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static EpicProgressRollup Build(bool program = true, bool open = true, params GoalStatus[] statuses)
    {
        var epic = new PortfolioEpic("a", "Alpha", null, Now, "owner", Now, "owner", Program: program);
        var goals = statuses.Select(status => new GoalSummary(status.ToString(), status.ToString(),
            "Member", Now.ToString("O"))).ToArray();
        BacklogItem Item(string id, BacklogItemStatus status, int days) =>
            new(id, id, "", status, Now.AddDays(-days), Now, null);
        BacklogItem[] items =
        [
            Item("recent", BacklogItemStatus.Open, 2),
            Item("done", BacklogItemStatus.Done, 30),
            Item("oldest", BacklogItemStatus.Open, 5),
            Item("replaced", BacklogItemStatus.Superseded, 40)
        ];
        PortfolioEpicMember Member(PortfolioMemberKind kind, string id) => new(epic.Id, kind, id, Now, "owner");
        PortfolioEpicMember[] members =
        [
            .. goals.Select(goal => Member(PortfolioMemberKind.Goal, goal.Id)),
            Member(PortfolioMemberKind.Goal, "missing"),
            .. items.Select(item => Member(PortfolioMemberKind.BacklogItem, item.Id))
        ];
        var backlog = open ? items : items.Where(item => item.Status != BacklogItemStatus.Open).ToArray();
        return Assert.Single(EpicProgressReadModel.Build([epic], [], members, goals, backlog));
    }

    [Fact]
    public void ProgramOnlyCountsExistingNonTerminalGoals()
    {
        Assert.Null(Build(false).ProgramCoverageLine(Now));
        var row = Build(true, true, GoalStatus.Active, GoalStatus.AcceptanceFailed, GoalStatus.Parked,
            GoalStatus.Completed, GoalStatus.Cancelled, GoalStatus.Failed, GoalStatus.Superseded);
        Assert.Equal(Now.AddDays(-5), row.OldestOpenBacklogCreatedAt);
        Assert.Equal("program: live-goals=3 oldest-open=5d", row.ProgramCoverageLine(Now));
    }

    [Theory]
    [InlineData(false, false, "program: live-goals=0 oldest-open=none")]
    [InlineData(true, false, "program: live-goals=1 oldest-open=none")]
    [InlineData(false, true, "program: live-goals=0 oldest-open=5d UNCOVERED")]
    [InlineData(true, true, "program: live-goals=1 oldest-open=5d")]
    public void UncoveredRequiresOpenWorkAndNoLiveGoal(bool live, bool open, string expected)
    {
        var row = Build(true, open, live ? GoalStatus.Active : GoalStatus.Completed);
        if (!open) Assert.Null(row.OldestOpenBacklogCreatedAt);
        Assert.Equal(expected, row.ProgramCoverageLine(Now));
    }

    [Fact]
    public void AgeUsesCompletedDaysAndClampsClockSkew()
    {
        var row = Build();
        Assert.Equal("program: live-goals=0 oldest-open=2d UNCOVERED", row.ProgramCoverageLine(Now.AddHours(-49)));
        Assert.Equal("program: live-goals=0 oldest-open=0d UNCOVERED", row.ProgramCoverageLine(Now.AddDays(-7)));
    }

    [Fact]
    public async Task EpicListAddsDetailOnlyUnderProgram()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var store = new PortfolioStore(workspace.PortfolioStorePath);
            var alpha = await store.AddEpicAsync("Alpha");
            await store.UpdateEpicAsync(alpha.Id, program: true);
            var beta = await store.AddEpicAsync("Beta");
            var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Open");
            await store.AssignBacklogItemToEpicAsync(item.Id, alpha.Id);

            var output = AsyncLocalConsoleRouter.Capture(() =>
                EpicProgressCommands.ExecuteList(workspace, ["epic-list"], null));
            var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.StartsWith("Alpha (", lines[0]);
            Assert.Equal("  program: live-goals=0 oldest-open=0d UNCOVERED", lines[1]);
            var ordinary = EpicProgressReadModel.LoadEpic(workspace, beta.Id);
            Assert.Equal(new[]
            {
                $"Beta ({beta.Id[..8]}) project=unassigned goals=0 backlog=0 active=0 verified=0 parked=0 landed=0 newest=none verifying=0 failed=0 closed=0 missing=0 backlog-open=0 backlog-done=0",
                "  " + EpicPlanNextStep.Summary(ordinary.Plan!.Items),
                "  " + ordinary.Outcome.Render(),
                "  Outcome next step: " + EpicPlanNextStep.Compute(ordinary.Plan).Text
            }, lines[5..]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DialogSelectsTitleAndFieldsAfterProgramCoverage()
    {
        var ordinary = Build(false);
        ordinary = ordinary with { Epic = ordinary.Epic with { Id = "b", Title = "Beta" } };
        var model = new OwnerConsoleEpicViewModel(OwnerConsoleEpicWindow.AllTime, null, [Build(), ordinary], LoadedAt: Now);
        using var header = new Label();
        using var hint = new Label();
        using var body = new ListView();
        var rendered = OwnerConsoleEpicDialogRenderer.Format(header, hint, body, new OwnerConsoleListRenderer(),
            "", "", model, OwnerConsoleEpicLoadState.Loaded, false, null, model.Window, null, "b", 1, 0, true, false, 100);

        var selected = Assert.IsType<int>(body.SelectedItem);
        Assert.Equal("> Beta", rendered.Lines[selected]);
        Assert.Equal("b", rendered.FieldRows[selected].Identity);
    }

    [Fact]
    public void ConsoleUsesLoadedAtAfterSummaryAndPreservesOrdinaryLines()
    {
        var row = Build();
        var ordinary = Build(false);
        ordinary = ordinary with { Epic = ordinary.Epic with { Id = "b", Title = "Beta" } };
        var loaded = Now.AddHours(-1).ToOffset(TimeSpan.FromHours(3));
        var model = new OwnerConsoleEpicViewModel(OwnerConsoleEpicWindow.AllTime, null, [row, ordinary], LoadedAt: loaded);
        const string summary = "landed 0 · in flight 0 (0 verifying, 0 active) · failed 0 · backlog 2 open / 2 done";
        const string coverage = "program: live-goals=0 oldest-open=4d UNCOVERED";
        Assert.Equal(["> Alpha", summary, coverage, "", "  Beta", summary, ""],
            OwnerConsoleEpicFormatter.ListLines(model, 100, "a"));
        var narrow = OwnerConsoleEpicFormatter.ListLines(model, 40, null);
        Assert.All(narrow, line => Assert.True(line.Length <= 40, line));
        Assert.Equal(summary + " " + coverage, string.Join(" ", narrow.Skip(1).TakeWhile(line => line.Length > 0)));
        var missing = OwnerConsoleEpicFormatter.ListLines(model with { LoadedAt = null }, 100, null);
        Assert.Equal("program: live-goals=0 oldest-open=unknown UNCOVERED", missing[2]);
        Assert.Equal("program: live-goals=0 oldest-open=unknown",
            (row with { OldestOpenBacklogCreatedAt = null }).ProgramCoverageLine(null));
    }
}
