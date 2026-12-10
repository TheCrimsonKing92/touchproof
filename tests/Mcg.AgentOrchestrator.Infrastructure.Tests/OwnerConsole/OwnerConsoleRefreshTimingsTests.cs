using Mcg.AgentOrchestrator.App.OwnerConsole;

// Parallel-safe: each test owns its timestamp clock and collector.
public sealed class OwnerConsoleRefreshTimingsTests
{
    [Fact]
    public async Task Line_FakeByteCounter_ReportsPerLoaderReadWriteBytesWithRenderConsoleLabel()
    {
        var clock = new TimestampClock();
        ulong read = 1000, written = 500;
        var timings = new OwnerConsoleRefreshTimings(clock, new(() => (read, written)));

        timings.Time("board", () => { read += 12; written += 32; clock.Advance(3); return true; });
        read += 100; // I/O between timed intervals.
        written += 100;
        timings.Time("board", () => { read += 5; written += 9; clock.Advance(2); return true; });
        await timings.TimeAsync("render", async () =>
        {
            await Task.Yield();
            read += 19;
            written += 83;
            clock.Advance(4);
            return true;
        });

        timings.AddGoalSnapshotsLoaded(2);
        var line = timings.Line(3);
        Assert.Contains("board=2/5ms board-file-read=17B board-file-write=41B ", line);
        Assert.Contains("render=1/4ms render-file+console-read=19B render-file+console-write=83B ", line);
        Assert.Contains("goal-snapshots-loaded=5 decision-snapshots-loaded=2", line);
    }

    [Fact]
    public async Task Detail_MultipleLoaders_ReportsCumulativeTimeInFixedOrder()
    {
        var clock = new TimestampClock();
        var timings = new OwnerConsoleRefreshTimings(clock, new(() => null));
        for (var index = 0; index < 2; index++)
            Assert.Equal(5, timings.Time("gate-progress", () => { clock.Advance(5); return 5; }));
        Assert.Equal(2, await timings.TimeAsync("latest-tick", () =>
        { clock.Advance(2); return Task.FromResult(2); }));

        Assert.Equal("board=0/0ms gate-progress=2/10ms gate-motion=0/0ms latest-tick=1/2ms decisions=0/0ms lifecycle-tail=0/0ms landed-today=0/0ms activity=0/0ms board-fill-mode=0/0ms render=0/0ms",
            CallTimes(timings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Time_ThrowingAction_RecordsElapsedAndRethrowsSameException(bool asynchronous)
    {
        var clock = new TimestampClock();
        var timings = new OwnerConsoleRefreshTimings(clock, new(() => null));
        var failure = new InvalidOperationException("loader failed");
        int Fail() { clock.Advance(7); throw failure; }

        var observed = asynchronous
            ? await Assert.ThrowsAsync<InvalidOperationException>(() => timings.TimeAsync("board", () =>
                { clock.Advance(7); return Task.FromException<int>(failure); }))
            : Assert.Throws<InvalidOperationException>(() => timings.Time("board", Fail));

        Assert.Same(failure, observed);
        Assert.Equal("board=1/7ms gate-progress=0/0ms gate-motion=0/0ms latest-tick=0/0ms decisions=0/0ms lifecycle-tail=0/0ms landed-today=0/0ms activity=0/0ms board-fill-mode=0/0ms render=0/0ms",
            CallTimes(timings));
    }

    [Fact]
    public async Task TimeAsync_OverlappingCalls_AccumulatesBothDurations()
    {
        var clock = new TimestampClock();
        var timings = new OwnerConsoleRefreshTimings(clock, new(() => null));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = timings.TimeAsync("board", async () => { await release.Task; return 1; });
        var second = timings.TimeAsync("board", async () => { await release.Task; return 2; });
        clock.Advance(5);
        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30)); // Hang guard: both timed actions completed.
        Assert.StartsWith("board=2/10ms ", timings.Detail());
    }

    private static string CallTimes(OwnerConsoleRefreshTimings timings) =>
        string.Join(" ", timings.Detail().Split(' ').Where(token => token.EndsWith("ms", StringComparison.Ordinal)));

    private sealed class TimestampClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(long milliseconds) => Interlocked.Add(ref _ticks, milliseconds);
    }
}
