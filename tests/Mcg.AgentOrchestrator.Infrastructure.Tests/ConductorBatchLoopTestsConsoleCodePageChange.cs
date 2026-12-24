using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

using static ConductorDriverSharedHelpers;

[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsConsoleCodePageChange(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void ChangedOutputCodePageReachesConductStreamExactlyOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mcg-code-page-stream-{Guid.NewGuid():N}");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            var readings = new Queue<(uint Input, uint Output)>([(437, 437), (437, 437), (437, 65001), (437, 65001)]);
            var watch = new ConductorConsoleCodePageWatch(() => readings.Dequeue());
            var ticks = new List<IReadOnlyList<string>>();
            var idleCycles = 0;
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true));
            AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                measuredSweep: _ =>
                {
                    var events = watch.Observe();
                    ticks.Add(events);
                    return new TerminalGoalSweepResult([], ProgressEvents: events);
                },
                conductEventLogWriter: new ConductEventLogWriter(logPath)).Run(
                    kernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(),
                    // Keep an idle loop alive for all three observations without waiting in real time.
                    maxIterations: 3, watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true,
                    sleepFunc: _ => ++idleCycles == 3));

            Assert.Equal(3, ticks.Count);
            Assert.Empty(readings);
            Assert.Empty(ticks[0]);
            Assert.Single(ticks[1]);
            Assert.Empty(ticks[2]);
            var records = File.ReadAllLines(logPath)
                .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
                .Where(record => record.EventKind == "console-code-page-changed").ToArray();
            Assert.Equal("CONSOLE_CODE_PAGE_CHANGED detail=\"input=437->437 output=437->65001\"", Assert.Single(records).Detail);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NoConsoleAtStartupDisablesObservations()
    {
        var reads = 0;
        var watch = new ConductorConsoleCodePageWatch(() => ++reads == 1 ? null : (437u, 65001u));
        Assert.Empty(watch.Observe());
        Assert.Empty(watch.Observe());
        Assert.Equal(1, reads);
    }

    [Fact]
    public void BothAxesChangeInOneEventAndMissingReadingPreservesBaseline()
    {
        var readings = new Queue<(uint Input, uint Output)?>([(437, 437), null, (65001, 65001), (65001, 65001)]);
        var watch = new ConductorConsoleCodePageWatch(() => readings.Dequeue());
        Assert.Empty(watch.Observe());
        Assert.Equal("CONSOLE_CODE_PAGE_CHANGED detail=\"input=437->65001 output=437->65001\"", Assert.Single(watch.Observe()));
        Assert.Empty(watch.Observe());
        Assert.Empty(readings);
    }

    [Fact]
    public void Observe_BlockedReadStartsNoSecondReadAndReportsOneFreshChange()
    {
        var held = new HeldRead();
        var watch = new ConductorConsoleCodePageWatch(
            () => held.Read(call => call == 1 ? (437u, 437u) : (437u, 65001u)),
            new FrozenReadClock(), held.WaitForCompletion);

        held.Hold = true;
        try
        {
            Assert.Empty(watch.Observe());
            Assert.Equal(1, held.ExpiredWaits);
            Assert.Empty(watch.Observe());
            Assert.Equal(1, held.ExpiredWaits);
            Assert.Equal(2, held.Reads);
        }
        finally
        {
            held.ReleaseAndJoin();
        }

        Assert.Equal("CONSOLE_CODE_PAGE_CHANGED detail=\"input=437->437 output=437->65001\"", Assert.Single(watch.Observe()));
        Assert.Empty(watch.Observe());
        Assert.Equal(4, held.Reads);
    }

    [Fact]
    public void Startup_BlockedBaselineLetsNextReadingEstablishBaselineSilently()
    {
        var held = new HeldRead { Hold = true };
        ConductorConsoleCodePageWatch watch;
        try
        {
            watch = new ConductorConsoleCodePageWatch(
                () => held.Read(call => call == 2 ? (437u, 65001u) : (1252u, 65001u)),
                new FrozenReadClock(), held.WaitForCompletion);

            Assert.Equal(1, held.ExpiredWaits);
            Assert.Empty(watch.Observe());
            Assert.Equal(1, held.ExpiredWaits);
            Assert.Equal(1, held.Reads);
        }
        finally
        {
            held.ReleaseAndJoin();
        }

        Assert.Empty(watch.Observe());
        Assert.Equal("CONSOLE_CODE_PAGE_CHANGED detail=\"input=437->1252 output=65001->65001\"", Assert.Single(watch.Observe()));
        Assert.Empty(watch.Observe());
        Assert.Equal(4, held.Reads);
    }

    private sealed class FrozenReadClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    private sealed class HeldRead
    {
        private static readonly TimeSpan HangLimit = TimeSpan.FromSeconds(10);
        private readonly TaskCompletionSource<Thread> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        internal bool Hold { get; set; }
        internal int Reads => Volatile.Read(ref _reads);
        internal int ExpiredWaits { get; private set; }

        internal (uint Input, uint Output) Read(Func<int, (uint Input, uint Output)> freshReading)
        {
            var call = Interlocked.Increment(ref _reads);
            if (!Hold)
                return freshReading(call);

            _entered.TrySetResult(Thread.CurrentThread);
            Assert.True(_release.Task.Wait(HangLimit), "The blocked code-page reader was never released.");
            return (65001, 65001);
        }

        internal bool WaitForCompletion(ManualResetEventSlim completion, TimeSpan remaining)
        {
            if (!Hold)
            {
                Assert.True(completion.Wait(HangLimit), "The fresh code-page read did not complete.");
                return true;
            }

            Assert.True(_entered.Task.Wait(HangLimit), "The blocked code-page reader did not enter.");
            var worker = _entered.Task.GetAwaiter().GetResult();
            Assert.NotSame(Thread.CurrentThread, worker);
            Assert.True(worker.IsBackground);
            Assert.False(completion.IsSet);
            Assert.Equal(TimeSpan.FromMilliseconds(100), remaining);
            ExpiredWaits++;
            return false;
        }

        internal void ReleaseAndJoin()
        {
            _release.TrySetResult();
            if (_entered.Task.IsCompletedSuccessfully)
            {
                var worker = _entered.Task.GetAwaiter().GetResult();
                if (worker != Thread.CurrentThread)
                    Assert.True(worker.Join(HangLimit), "The blocked code-page reader did not exit after release.");
            }
            Hold = false;
        }
    }
}
