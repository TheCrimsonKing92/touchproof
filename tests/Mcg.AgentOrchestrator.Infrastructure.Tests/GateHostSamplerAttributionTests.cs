using System.Text.Json;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSamplerAttributionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("gate-host-sampler-");

    [Fact]
    public void AccountantAttributesEachIntervalAcrossPhasesCancellationAndRestart()
    {
        const string first = "aabbccddeeff00112233445566778899";
        const string second = "00112233445566778899aabbccddeeff";
        var (clock, native, lines, sampler) = CreateSampler();
        using var probe = QuietHostHealthProbe();
        var expectedPath = GateHostSampleLedger.ResolveStorePath(_root.FullName);
        using var cancellation = new CancellationTokenSource();

        clock.Advance(10);
        Assert.Null(clock.ActiveTimer);
        Assert.Empty(lines);
        using (GateHostSampler.PushSampler(sampler))
        using (var gate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { }, cancellation.Token))
        {
            gate.BindHostHealthLedger(_root.FullName, first);
            gate.TransitionTo(AcceptanceGatePhaseNames.GatePlan);
            clock.Advance(5);
            gate.TransitionTo(AcceptanceGatePhaseNames.LaneExecution);
            clock.Advance(5);
            cancellation.Cancel();
            clock.Advance(5);
            Assert.Empty(lines);
            Assert.NotNull(clock.ActiveTimer);
        }

        Assert.Null(clock.ActiveTimer);
        Assert.Equal(1, native.JobsOpened);
        Assert.Equal(1, native.JobsDisposed);
        Assert.Equal(5, native.HostReads); // Baseline, three periods, and completion.
        Assert.All(lines, entry => Assert.Equal(expectedPath, entry.Path));
        Assert.Equal(new[] { (first, "01", 15, false), (first, "04", 20, false), (first, "04", 25, true) },
            Samples(lines));
        using (var summary = JsonDocument.Parse(lines[^1].Line))
            Assert.Equal("cancelled", summary.RootElement.GetProperty("outcome").GetString());

        var stale = Assert.IsType<ManualClock.Timer>(clock.LastTimer);
        clock.Advance(10);
        stale.Fire();
        Assert.Equal(5, native.HostReads);
        var restarted = new GateHostSampler(clock, native, (path, batch) =>
            lines.AddRange(batch.Select(line => (path, line))));
        using (GateHostSampler.PushSampler(restarted))
        using (var gate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { }))
        {
            gate.BindHostHealthLedger(_root.FullName, second);
            gate.TransitionTo(AcceptanceGatePhaseNames.Finalize);
            stale.Fire();
            clock.Advance(4);
            Assert.Equal(6, native.HostReads);
            clock.Advance(1);
        }

        Assert.Null(clock.ActiveTimer);
        Assert.Equal(2, native.JobsOpened);
        Assert.Equal(2, native.JobsDisposed);
        Assert.Equal(8, native.HostReads);
        Assert.Equal((second, "09", 40, false), Samples(lines)[^1]);
        Assert.Equal(4, Samples(lines).Length);
    }

    [Fact]
    public void StaggeredGatesShareOneTimerAndKeepTheirOwnSampleDeadlines()
    {
        const string first = "11111111111111111111111111111111";
        const string second = "22222222222222222222222222222222";
        var (clock, native, lines, sampler) = CreateSampler();
        using var probe = QuietHostHealthProbe();
        using var scope = GateHostSampler.PushSampler(sampler);
        using (var outer = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { }))
        {
            outer.BindHostHealthLedger(_root.FullName, first);
            outer.TransitionTo(AcceptanceGatePhaseNames.GatePlan);
            clock.Advance(2);
            using (var inner = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { }))
            {
                inner.BindHostHealthLedger(_root.FullName, second);
                inner.TransitionTo(AcceptanceGatePhaseNames.LaneExecution);
                clock.Advance(5);
                Assert.Equal(1, clock.TimersCreated);
            }
            Assert.NotNull(clock.ActiveTimer);
            outer.Pause();
            clock.Advance(3);
        }

        Assert.Null(clock.ActiveTimer);
        Assert.Equal(2, native.JobsOpened);
        Assert.Equal(2, native.JobsDisposed);
        Assert.Equal(new[] { (first, "01", 5, false), (second, "04", 7, false), (first, "00", 10, false) },
            Samples(lines).OrderBy(row => row.Second).ToArray());
    }

    [Fact]
    public void ThreeOverlappingGatesStayWithinSharedHostReadBudgetOverSixtySimulatedSeconds()
    {
        const int samplePeriodSeconds = 5;
        const int durationSeconds = 60;
        const int tickCount = durationSeconds / samplePeriodSeconds;
        const int baselineHostReadsPerGate = 1;
        const int finalHostReadsPerGate = 1;
        const int baselineJobReadsPerGate = 1;
        const int finalJobReadsPerGate = 1;
        const int lifecycleSampleRowsPerGate = 0;
        const string first = "33333333333333333333333333333333";
        const string second = "44444444444444444444444444444444";
        const string third = "55555555555555555555555555555555";
        string[] attemptKeys = [first, second, third];
        var gateCount = attemptKeys.Length;
        var (clock, native, lines, sampler) = CreateSampler();
        using var probe = QuietHostHealthProbe();
        using var scope = GateHostSampler.PushSampler(sampler);

        {
            using var firstGate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { });
            firstGate.BindHostHealthLedger(_root.FullName, first);
            using var secondGate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { });
            secondGate.BindHostHealthLedger(_root.FullName, second);
            using var thirdGate = AcceptanceGatePhaseAccountant.Start(clock, null, _ => { });
            thirdGate.BindHostHealthLedger(_root.FullName, third);

            for (var tick = 0; tick < tickCount; tick++)
                clock.Advance(samplePeriodSeconds);

            firstGate.MarkCompleted(passed: true);
            secondGate.MarkCompleted(passed: true);
            thirdGate.MarkCompleted(passed: true);
        }

        Assert.Equal(tickCount + gateCount * (baselineHostReadsPerGate + finalHostReadsPerGate), native.HostReads);
        Assert.Equal(gateCount * (tickCount + baselineJobReadsPerGate + finalJobReadsPerGate), native.JobReads);
        Assert.Equal(gateCount, native.JobsOpened);
        Assert.Equal(gateCount, native.JobsDisposed);
        Assert.Equal(1, clock.TimersCreated);
        Assert.Null(clock.ActiveTimer);

        const int sampleRowsPerGate = tickCount + lifecycleSampleRowsPerGate;
        var samples = Samples(lines);
        Assert.Equal(gateCount * sampleRowsPerGate, samples.Length);
        var expectedSeconds = Enumerable.Range(1, tickCount).Select(tick => tick * samplePeriodSeconds).ToArray();
        var summaries = new List<(string Attempt, int SampleCount)>();
        foreach (var (_, line) in lines)
        {
            using var parsed = JsonDocument.Parse(line);
            var row = parsed.RootElement;
            if (row.GetProperty("kind").GetString() == "summary")
                summaries.Add((row.GetProperty("attemptKey").GetString()!, row.GetProperty("sampleCount").GetInt32()));
        }

        Assert.Equal(gateCount, summaries.Count);
        foreach (var attemptKey in attemptKeys)
        {
            var gateSamples = samples.Where(row => row.Attempt == attemptKey).ToArray();
            Assert.Equal(sampleRowsPerGate, gateSamples.Length);
            Assert.Equal(expectedSeconds, gateSamples.Select(row => row.Second));
            Assert.Equal(sampleRowsPerGate, Assert.Single(summaries, row => row.Attempt == attemptKey).SampleCount);
        }
    }

    [Fact]
    public void FailedLedgerAppendStillPublishesGateOutcomeAndDisposesTimer()
    {
        var clock = new ManualClock();
        var native = new FakeNative();
        var writes = 0;
        var sampler = new GateHostSampler(clock, native, (_, _) =>
        {
            writes++;
            throw new IOException("simulated ledger failure");
        });
        using var scope = GateHostSampler.PushSampler(sampler);
        using var probe = QuietHostHealthProbe();
        var progress = new List<AcceptanceGateProgress>();
        using (var gate = AcceptanceGatePhaseAccountant.Start(clock, null, progress.Add))
        {
            gate.BindHostHealthLedger(_root.FullName, null);
            clock.Advance(30);
            gate.MarkCompleted(passed: true);
        }

        Assert.Equal(2, writes);
        Assert.Equal("completed", Assert.Single(progress).PhaseBreakdown?.Outcome);
        Assert.Null(clock.ActiveTimer);
        Assert.Equal(1, native.JobsDisposed);
    }

    public void Dispose() => _root.Delete(recursive: true);

    private static IDisposable QuietHostHealthProbe() => GateHostHealthProbe.PushProbe(() =>
        new(GateLoadSample.Unavailable("test"), GateLoadSample.Unavailable("test")));

    private static (ManualClock Clock, FakeNative Native, List<(string Path, string Line)> Lines,
        GateHostSampler Sampler) CreateSampler()
    {
        var clock = new ManualClock();
        var native = new FakeNative();
        var lines = new List<(string Path, string Line)>();
        var sampler = new GateHostSampler(clock, native, (path, batch) =>
            lines.AddRange(batch.Select(line => (path, line))));
        return (clock, native, lines, sampler);
    }

    private static (string Attempt, string Phase, int Second, bool Cancelled)[] Samples(
        List<(string Path, string Line)> lines)
    {
        var samples = new List<(string, string, int, bool)>();
        foreach (var (_, line) in lines)
        {
            using var parsed = JsonDocument.Parse(line);
            var row = parsed.RootElement;
            if (row.GetProperty("kind").GetString() == "sample")
            {
                var flags = (GateHostSampleFlags)int.Parse(row.GetProperty("flags").GetString()!);
                samples.Add((row.GetProperty("attemptKey").GetString()!, row.GetProperty("phase").GetString()!,
                    (int)(row.GetProperty("observedAt").GetDateTimeOffset() - DateTimeOffset.UnixEpoch).TotalSeconds,
                    flags.HasFlag(GateHostSampleFlags.Cancelled)));
            }
        }
        return samples.ToArray();
    }

    private sealed class FakeNative : GateHostSampler.INativeReader
    {
        public int JobsOpened { get; private set; }
        public int JobsDisposed { get; private set; }
        public int HostReads { get; private set; }
        public int JobReads { get; private set; }

        public GateHostSampler.HostReading ReadHost() => new((ulong)++HostReads, true, 10, 20);

        public GateHostSampler.IJobReader OpenJob(string? name)
        {
            Assert.Null(name);
            JobsOpened++;
            return new Job(this);
        }

        private sealed class Job(FakeNative owner) : GateHostSampler.IJobReader
        {
            public GateHostSampler.JobReading Read()
            {
                owner.JobReads++;
                return new(1, 1, 2, 3, true, 4, 5, 6, 7);
            }

            public void Dispose() => owner.JobsDisposed++;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_now);
        internal Timer? ActiveTimer { get; private set; }
        internal Timer? LastTimer { get; private set; }
        internal int TimersCreated { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.True(ExecutionContext.IsFlowSuppressed());
            Assert.Null(ActiveTimer);
            TimersCreated++;
            ActiveTimer = LastTimer = new Timer(this, callback, state);
            ActiveTimer.Change(dueTime, period);
            return ActiveTimer;
        }

        internal void Advance(int seconds)
        {
            var target = _now + TimeSpan.FromSeconds(seconds).Ticks;
            while (ActiveTimer is { Due: { } due } timer && due <= target)
            {
                _now = due;
                timer.Due = null;
                timer.Fire();
            }
            _now = target;
        }

        internal sealed class Timer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            internal long? Due { get; set; }
            internal void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime.Ticks;
                return true;
            }

            public void Dispose() => owner.ActiveTimer = null;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
