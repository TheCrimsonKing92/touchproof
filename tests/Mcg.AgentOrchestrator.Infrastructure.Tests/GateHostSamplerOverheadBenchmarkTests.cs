using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSamplerOverheadBenchmarkTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows native host and thread accounting.", SkipUnless = nameof(IsWindows))]
    public void NativeSamplingUsesUnderOneTenthPercentOfOneCoreAndAllocatesNothing()
    {
        var name = $"Local\\mcg-sample-bench-{Guid.NewGuid():N}";
        using var job = OwnedProcessGroup.WindowsJob.CreateKillOnCloseJob(allowBreakaway: false, name: name);
        using var capture = LaunchLockTelemetry.BeginCapture();
        var clock = TimeProvider.System;
        var native = new GateHostSampler.WindowsNativeReader();
        var sampler = new GateHostSampler(clock, native);
        using var observation = sampler.BeginObservation(Guid.NewGuid().ToString("N"), capture, clock.GetTimestamp(), name);
        var measurement = MeasureSampling(() => observation.TakeSample(clock, native.ReadHost(), clock.GetTimestamp(),
            clock.GetUtcNow(), AcceptanceGatePhaseNames.LaneExecution, false), () => AddLaunchTimings(capture));
        var bounds = CheckBounds(measurement);
        Assert.False(bounds.AllocationExceeded, $"Allocated {measurement.AllocatedBytes} bytes.");
        Assert.False(bounds.CpuExceeded,
            $"Measured {measurement.ThreadCpuTicksPerSample / TimeSpan.TicksPerMillisecond:F3} ms of thread CPU per sample.");
    }

    [Fact]
    public void HostReadingAssertionsHoldForFixedNativeReadings()
    {
        var row = TakeFixedSample();
        Assert.Equal(GateHostSampleFlags.None, row.Flags);
        Assert.True(row.CommitLimitBytes > 0);
        Assert.Equal(0u, row.Job.ProcessesCreated);
        Assert.True(row.Launch.CreateP50Ticks > 0);
        Assert.True(row.Launch.WaitP95Ticks > row.Launch.WaitP50Ticks);
    }

    private static GateHostSampleRow TakeFixedSample()
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        var clock = new FixedReaderClock();
        var sampler = new GateHostSampler(clock, clock);
        using var observation = sampler.BeginObservation("benchmark", capture, clock.GetTimestamp(), null);
        AddLaunchTimings(capture);
        return observation.TakeSample(clock, clock.ReadHost(), clock.GetTimestamp(),
            clock.GetUtcNow(), AcceptanceGatePhaseNames.LaneExecution, false);
    }

    [Fact(Skip = "Requires Windows native host and thread accounting.", SkipUnless = nameof(IsWindows))]
    public void BoundCheckReportsAllocationWhenSamplingAllocates()
    {
        var row = TakeFixedSample();
        object? sink = null;
        var measurement = MeasureSampling(() =>
        {
            sink = new byte[64];
            return row;
        });
        GC.KeepAlive(sink);
        Assert.True(CheckBounds(measurement).AllocationExceeded);
    }

    [Fact(Skip = "Requires Windows native host and thread accounting.", SkipUnless = nameof(IsWindows))]
    public void BoundCheckReportsCpuOverrunWhenSamplingSpins()
    {
        var row = TakeFixedSample();
        var measurement = MeasureSampling(() =>
        {
            var start = ReadThreadCpuTicks();
            while (ReadThreadCpuTicks() - start < 2 * CpuLimitTicks)
            {
                Thread.SpinWait(100);
            }
            return row;
        });
        Assert.True(CheckBounds(measurement).CpuExceeded);
    }

    // 0.001 of one core over the five-second sampling interval.
    private const ulong CpuLimitTicks = 5 * TimeSpan.TicksPerMillisecond;

    private readonly record struct OverheadMeasurement(long AllocatedBytes, double ThreadCpuTicksPerSample);

    private static (bool AllocationExceeded, bool CpuExceeded) CheckBounds(OverheadMeasurement measurement) =>
        (measurement.AllocatedBytes != 0, measurement.ThreadCpuTicksPerSample >= CpuLimitTicks);

    private static OverheadMeasurement MeasureSampling(Func<GateHostSampleRow> sample, Action? beforeEach = null)
    {
        for (var i = 0; i < 20; i++)
        {
            beforeEach?.Invoke();
            sample();
        }

        const int count = 200;
        long allocated = 0;
        var before = ReadThreadCpuTicks();
        for (var i = 0; i < count; i++)
        {
            beforeEach?.Invoke();
            var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            sample();
            allocated += GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        }
        var ticksPerSample = (double)(ReadThreadCpuTicks() - before) / count;

        return new(allocated, ticksPerSample);
    }

    private static void AddLaunchTimings(LaunchLockTelemetry.Capture capture)
    {
        capture.Samples.Enqueue(new(30_000, 0, 20_000));
        capture.Samples.Enqueue(new(10_000, 0, 40_000));
    }

    private sealed class FixedReaderClock : TimeProvider, GateHostSampler.INativeReader
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(timestamp);

        public GateHostSampler.HostReading ReadHost()
        {
            timestamp += 5 * TimeSpan.TicksPerSecond;
            return new((ulong)timestamp, true, 150, 1000, (ulong)timestamp / 50_000, 0, timestamp, timestamp);
        }

        public GateHostSampler.IJobReader OpenJob(string? name) => new FixedJobReader();
    }

    private sealed class FixedJobReader : GateHostSampler.IJobReader
    {
        public GateHostSampler.JobReading Read() => new(0u, 0, 0, 0, true, 0, 0, 0, 0);

        public void Dispose()
        {
        }
    }

    private static ulong ReadThreadCpuTicks()
    {
        Assert.True(GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user));
        return kernel + user;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out ulong created, out ulong exited,
        out ulong kernel, out ulong user);
}
