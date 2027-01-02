using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.BoardFillProgramCoverage;

// Each test owns its monitor, clock and any portfolio or event files.
public sealed class BoardFillProgramStarvationMonitorTests
{
    private const string Epic = "123456789abcdef0";
    private const string Alert = "BOARD_FILL_PROGRAM_STARVED epic=12345678 backlog=aaaaaaaa oldest-open=5d live-goals=0";
    private static readonly DateTimeOffset Now = BoardFillReadyItems.Now;
    private static readonly BacklogItem Old = BoardFillReadyItems.Item() with { CreatedAt = Now.AddDays(-5) };

    private static Snapshot Program(params BacklogItem[] items) => new Snapshot(
        new HashSet<string> { Epic }, items.ToDictionary(item => item.Id, _ => Epic),
        new Dictionary<string, string>()).WithOpenItems(items);

    [Fact]
    public void ReportsOldestOnceWithOrdinalTieBreak()
    {
        var younger = BoardFillReadyItems.Item('b') with { CreatedAt = Now.AddDays(-3) };
        var tied = BoardFillReadyItems.Item('c') with { CreatedAt = Old.CreatedAt };
        var snapshot = Program(younger, tied, Old);
        var inputs = StarvationInputs(snapshot, [younger.Id, tied.Id, Old.Id], []);
        var monitor = new BoardFillProgramStarvationMonitor();
        Assert.Equal(Alert, Assert.Single(monitor.Observe(inputs, Now)).Detail);
        Assert.Empty(monitor.Observe(inputs, Now.AddDays(1)));
    }

    [Theory]
    [InlineData(47, false)]
    [InlineData(48, false)]
    [InlineData(49, true)]
    public void StrictThreshold(int hours, bool expected)
    {
        var item = Old with { CreatedAt = Now.AddHours(-hours) };
        var inputs = StarvationInputs(Program(item), [item.Id], []);
        var lines = new BoardFillProgramStarvationMonitor().Observe(inputs, Now);
        if (expected) Assert.Equal(Alert.Replace("5d", "2d"), Assert.Single(lines).Detail);
        else Assert.Empty(lines);
    }

    [Fact]
    public void RequiresOpenReadyItemAndProgram()
    {
        var monitor = new BoardFillProgramStarvationMonitor();
        var closed = Program(Old with { Status = BacklogItemStatus.Done });
        var ordinary = Program(Old) with { Programs = new HashSet<string>() };
        Assert.Empty(monitor.Observe(StarvationInputs(closed, [Old.Id], []), Now));
        Assert.Empty(monitor.Observe(StarvationInputs(Program(Old), [], []), Now));
        Assert.Empty(monitor.Observe(StarvationInputs(ordinary, [Old.Id], []), Now));
    }

    [Fact]
    public void LiveGoalRecoversOnceAndTerminalGoalAllowsAnotherEpisode()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(new GoalId(new string('f', 32)), "Program work");
        var snapshot = Program(Old) with { GoalEpics = new Dictionary<string, string> { [goal.Id.Value] = Epic } };
        var monitor = new BoardFillProgramStarvationMonitor();
        var covered = StarvationInputs(snapshot, [Old.Id], [goal]);
        Assert.Empty(monitor.Observe(covered, Now));
        var first = Assert.Single(monitor.Observe(StarvationInputs(snapshot, [Old.Id], []), Now));
        Assert.Equal(Alert, first.Detail);
        Assert.Equal("BOARD_FILL_PROGRAM_COVERED epic=12345678", Assert.Single(monitor.Observe(covered, Now)).Detail);
        Assert.Empty(monitor.Observe(covered, Now));
        kernel.CancelGoal(goal.Id, "Finished");
        var second = Assert.Single(monitor.Observe(StarvationInputs(snapshot, [Old.Id], kernel.Goals.ToArray()), Now));
        Assert.Equal(Alert, second.Detail);
        Assert.NotEqual(first.EventId, second.EventId);
    }

    [Fact]
    public void UnknownAgeAndYoungerReplacementPreserveEpisodeUntilEmpty()
    {
        var monitor = new BoardFillProgramStarvationMonitor();
        var unknown = BoardFillReadyItems.Item('b') with { CreatedAt = default };
        var inputs = StarvationInputs(Program(Old, unknown), [Old.Id, unknown.Id], []);
        Assert.Empty(monitor.Observe(inputs, Now));
        var old = StarvationInputs(Program(Old), [Old.Id], []);
        Assert.Single(monitor.Observe(old, Now));
        Assert.Empty(monitor.Observe(inputs, Now));
        Assert.Empty(monitor.Observe(StarvationInputs(Program(BoardFillReadyItems.Item()), [Old.Id], []), Now));
        Assert.Empty(monitor.Observe(old, Now));
        var empty = StarvationInputs(Program(), [], []);
        Assert.Equal("BOARD_FILL_PROGRAM_COVERED epic=12345678", Assert.Single(monitor.Observe(empty, Now)).Detail);
        Assert.Empty(monitor.Observe(empty, Now));
    }

    private static async Task<string> CreateProgram(string path, string itemId)
    {
        var store = new PortfolioStore(path);
        var epic = await store.AddEpicAsync("Program");
        await store.UpdateEpicAsync(epic.Id, program: true);
        await store.AssignBacklogItemToEpicAsync(itemId, epic.Id);
        return epic.Id;
    }

    [Fact]
    public async Task PortfolioUsesOpenItemCreationAndMissingFilePreservesEpisode()
    {
        using var h = new BoardFillAssessmentTestFixture();
        var path = Path.Combine(h.Root, "portfolio.db");
        var epic = await CreateProgram(path, Old.Id);
        var snapshot = Read(path)!.WithOpenItems([Old, BoardFillReadyItems.Item('b')]);
        Assert.Equal(Old.CreatedAt, snapshot.OpenItemCreatedAt[Old.Id]);
        Assert.Equal(Now, snapshot.OpenItemCreatedAt[new string('b', 32)]);
        var inputs = StarvationInputs(snapshot, [Old.Id], []);
        Assert.Equal(Old.CreatedAt, Assert.Single(inputs!).OldestCreatedAt);
        var monitor = new BoardFillProgramStarvationMonitor();
        Assert.Equal(Alert.Replace("12345678", epic[..8]), Assert.Single(monitor.Observe(inputs, Now)).Detail);
        var missing = StarvationInputs(Read(Path.Combine(h.Root, "absent.db")), [Old.Id], []);
        Assert.Null(missing);
        Assert.Empty(monitor.Observe(missing, Now));
        Assert.Empty(monitor.Observe(inputs, Now));
    }

    [Theory]
    [InlineData("board-fill-draft", Alert, "decision")]
    [InlineData("board-fill-draft", "BOARD_FILL_PROGRAM_COVERED epic=12345678", "outcome")]
    [InlineData("board-fill-draft", "BOARD_FILL_PROGRAM_STARVED_EXTRA", null)]
    [InlineData("board-fill-draft", "BOARD_FILL_PROGRAM_COVERED_EXTRA", null)]
    [InlineData("other", Alert, null)]
    public void ClassifiesExactTokens(string kind, string detail, string? expected) =>
        Assert.Equal(expected, ConductEventOperatorClassifier.Classify(kind, detail));

    [Fact]
    public async Task FullBoardAppendsOnceBeforeAdmission()
    {
        using var h = new BoardFillAssessmentTestFixture();
        var path = Path.Combine(h.Root, "portfolio.db");
        var epic = await CreateProgram(path, Old.Id);
        var policy = ConductorAutonomyPolicy.Permissive with { BoardFillTargetActiveGoals = 1 };
        h.Kernel.CreateGoal("Unrelated active work");
        var host = new ConductorBoardFillHost(h.Store, (_, _) => throw new InvalidOperationException("Board full"),
            () => [Old], (_, _) => BoardFillAssessmentTestFixture.Ready, () => policy,
            new(h.EventPath, utcNow: () => h.Clock.UtcNow), _ => new HashSet<string> { Old.Id },
            () => h.Clock.UtcNow, programCoverage: () => Read(path));
        try
        {
            host.ServiceTick(h.Kernel);
            host.ServiceTick(h.Kernel);
            Assert.Empty(h.Store.ReadAll());
            using var entry = BoardFillTestHarness.Event(Assert.Single(BoardFillTestHarness.LifecycleEvents(h.EventPath)));
            Assert.Equal("board-fill-draft", entry.RootElement.GetProperty("eventKind").GetString());
            Assert.Equal(Alert.Replace("12345678", epic[..8]), entry.RootElement.GetProperty("detail").GetString());
        }
        finally
        {
            host.Stop();
        }
    }
}
