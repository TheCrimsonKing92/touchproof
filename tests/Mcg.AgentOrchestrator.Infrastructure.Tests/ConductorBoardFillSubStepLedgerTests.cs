using Mcg.AgentOrchestrator.App.Orchestration;

// The tick uses a private kernel, database and event log, with a synthetic diagnostic clock.
public sealed class ConductorBoardFillSubStepLedgerTests
{
    [Fact]
    public void PrewalkEventPreservesBoardFillCpuAndRecordsExclusiveSubStepWallTimes()
    {
        using var h = new BoardFillTestHarness();
        h.Kernel.CreateGoal("Active board-fill timing fixture");
        var ready = BoardFillReadyItemSelectorTests.Item();
        var gated = BoardFillReadyItemSelectorTests.Item('b') with { Tags = "owner-gated" };
        var clock = new LedgerClock();
        var events = new ConductEventLogWriter(h.EventsPath);
        var host = new ConductorBoardFillHost(h.Store, (_, _) => throw new InvalidOperationException("Board is full"),
            () =>
            {
                clock.Add(wall: 11, cpu: 3);
                return [ready, gated];
            },
            (_, _) => item =>
            {
                Assert.Equal(ready.Id, item.Id);
                clock.Add(wall: 17, cpu: 5);
                return new(false, false, "fixture-blocked");
            },
            () => h.Policy with { BoardFillTargetActiveGoals = 0 }, events,
            _ =>
            {
                clock.Add(wall: 13, cpu: 7);
                return new HashSet<string> { ready.Id };
            }, () => h.Clock.UtcNow, staleMainHead: () =>
            {
                clock.Add(wall: 19, cpu: 9);
                return null;
            });
        var loop = new ConductorBatchLoop(processCpuTime: () => clock.Cpu)
            .WithBoardFill(host).WithDiagnosticTimeProvider(clock);

        var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, h.Kernel,
            ConductorBatchLoopTestsStepLedger.FixtureDriver());
        var prewalk = ConductorBatchLoopTestsStepLedger.Phase(tick, "prewalk");
        Assert.Contains(",board-fill:24:1,", prewalk);
        Assert.Matches(@"board_fill_steps=board-fill-round-read:0:[1-9]\d*," +
            @"board-fill-backlog-acquisition:11:1,board-fill-epic-membership:13:1," +
            @"board-fill-readiness:17:1,board-fill-selection-filing:19:2(?:\s|$)", prewalk);

        events.Append("phase-timing", null, prewalk, h.Clock.UtcNow);
        var observations = TickStepLedgerReader.Read(h.EventsPath)
            .Where(observation => observation.Step.StartsWith("board-fill", StringComparison.Ordinal))
            .ToDictionary(observation => observation.Step, observation => observation.Milliseconds);
        Assert.Equal(6, observations.Count);
        Assert.Equal(24d, observations["board-fill"]);
        Assert.Equal(0d, observations["board-fill-round-read"]);
        Assert.Equal(11d, observations["board-fill-backlog-acquisition"]);
        Assert.Equal(13d, observations["board-fill-epic-membership"]);
        Assert.Equal(17d, observations["board-fill-readiness"]);
        Assert.Equal(19d, observations["board-fill-selection-filing"]);
    }

    private sealed class LedgerClock : TimeProvider
    {
        private long _ticks;
        internal TimeSpan Cpu { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);

        internal void Add(int wall, int cpu)
        {
            _ticks += TimeSpan.FromMilliseconds(wall).Ticks;
            Cpu += TimeSpan.FromMilliseconds(cpu);
        }
    }
}
