using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each test owns its kernel, store, clock and filing seams.
public sealed class ConductorBoardFillHeldAtTargetTests : IDisposable
{
    private readonly BoardFillFilingTestFixture _fixture = new();
    private readonly ConductorBoardFillHost _host;
    private int _boardReads;
    private int _headReads;

    public ConductorBoardFillHeldAtTargetTests()
    {
        var drafts = _fixture.Drafts;
        var target = _fixture.Policy.BoardFillTargetActiveGoals;
        for (var i = 0; i < target; i++) drafts.Kernel.CreateGoal("Active fixture " + i);
        _fixture.Board = new(target, new HashSet<string>());
        var second = BoardFillReadyItems.Item('b');
        _host = new(drafts.Store, (_, _) => throw new InvalidOperationException("No drafting expected."),
            () => [drafts.Item, second], (_, _) => BoardFillAssessmentTestFixture.Ready, () => _fixture.Policy,
            new(drafts.EventPath, utcNow: () => drafts.Clock.UtcNow), _fixture.EpicMembership, () => drafts.Clock.UtcNow,
            filing: new(_fixture.Intake, () => { _boardReads++; return _fixture.Board; },
                () => { _headReads++; return _fixture.Head; }, (_, _) => null));
    }

    private void HoldBoth()
    {
        Assert.Equal("target-reached", _host.AttemptFiling(_fixture.Assessed().Id).Reason);
        var first = _fixture.Drafts.Item;
        _fixture.Drafts.Item = BoardFillReadyItems.Item('b');
        var second = _fixture.Assessed();
        _fixture.Drafts.Item = first;
        Assert.Equal("target-reached", _host.AttemptFiling(second.Id).Reason);
        Assert.Empty(_fixture.Intake.Requests);
    }

    private void Tick()
    {
        var drafts = _fixture.Drafts;
        drafts.Clock.UtcNow = drafts.Clock.UtcNow.AddMinutes(1);
        _host.ServiceTick(drafts.Kernel);
    }

    [Fact]
    public void Held_drafts_at_full_board_add_no_rows_requests_or_reads_over_fifty_ticks()
    {
        HoldBoth();
        var reads = (_boardReads, _headReads);
        Assert.Equal((2, 2), reads);
        for (var i = 0; i < 50; i++)
        {
            Tick();
            Assert.Null(_host.CurrentFiling);
        }

        Assert.Equal(reads, (_boardReads, _headReads));
        Assert.Empty(_fixture.Intake.Requests);
        var rounds = _fixture.Drafts.Store.ReadAll();
        Assert.Equal(2, rounds.Count);
        Assert.All(rounds, round => Assert.Equal("target-reached", Assert.Single(round.Filings!).Reason));
    }

    [Fact]
    public async Task Opening_one_slot_files_exactly_one_held_draft()
    {
        HoldBoth();
        Tick();
        Assert.Null(_host.CurrentFiling);
        var kernel = _fixture.Drafts.Kernel;
        kernel.CancelGoal(kernel.Goals.First().Id, "Open one slot");
        _fixture.Board = new(_fixture.Policy.BoardFillTargetActiveGoals - 1, new HashSet<string>());
        Tick();
        await PanelTestHarness.Signal(_host.CurrentFiling!, "held draft filed");
        Tick();
        Assert.Null(_host.CurrentFiling);
        var request = Assert.Single(_fixture.Intake.Requests);
        var other = Assert.Single(_fixture.Drafts.Store.ReadAll(), row => row.Id != request.DraftId);
        Assert.Equal("target-reached", Assert.Single(other.Filings!).Reason);
    }

    [Fact]
    public async Task Changed_backlog_stamp_admits_one_new_attempt_at_full_board()
    {
        var draft = _fixture.Assessed();
        Assert.Equal("target-reached", _host.AttemptFiling(draft.Id).Reason);
        Tick();
        Assert.Null(_host.CurrentFiling);
        var item = _fixture.Drafts.Item;
        _fixture.Drafts.Item = item with { UpdatedAt = item.UpdatedAt.AddMinutes(1) };
        Tick();
        await PanelTestHarness.Signal(_host.CurrentFiling!, "changed stamp refusal");
        Tick();
        Assert.Null(_host.CurrentFiling);
        Assert.Collection(Assert.Single(_fixture.Drafts.Store.ReadAll()).Filings!,
            first => Assert.Equal("target-reached", first.Reason),
            retry => Assert.Equal("not-fileable:backlog-changed", retry.Reason));
        Assert.Empty(_fixture.Intake.Requests);
    }

    [Fact]
    public async Task Main_head_unavailable_refusal_still_retries_after_one_minute_at_full_board()
    {
        _fixture.Head = null;
        var draft = _fixture.Assessed();
        Assert.Equal("main-head-unavailable", _host.AttemptFiling(draft.Id).Reason);
        _host.ServiceTick(_fixture.Drafts.Kernel);
        Assert.Null(_host.CurrentFiling);
        Tick();
        await PanelTestHarness.Signal(_host.CurrentFiling!, "main head retry");
        Assert.Equal(2, _headReads);
        Assert.Collection(Assert.Single(_fixture.Drafts.Store.ReadAll()).Filings!,
            first => Assert.Equal("main-head-unavailable", first.Reason),
            retry => Assert.Equal("main-head-unavailable", retry.Reason));
        Assert.Empty(_fixture.Intake.Requests);
    }

    public void Dispose()
    {
        _host.Stop();
        _fixture.Dispose();
    }
}
