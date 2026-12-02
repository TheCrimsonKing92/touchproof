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
        for (var i = 0; i < 20; i++)
        {
            AddLaunchTimings();
            Sample();
        }

        const int count = 200;
        long allocated = 0;
        var before = ReadThreadCpuTicks();
        GateHostSampleRow row = default;
        for (var i = 0; i < count; i++)
        {
            AddLaunchTimings();
            var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            row = Sample();
            allocated += GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        }
        var ticksPerSample = (double)(ReadThreadCpuTicks() - before) / count;

        Assert.Equal(GateHostSampleFlags.None, row.Flags);
        Assert.True(row.CommitLimitBytes > 0);
        Assert.Equal(0u, row.Job.ProcessesCreated);
        Assert.True(row.Launch.CreateP50Ticks > 0);
        Assert.True(row.Launch.WaitP95Ticks > row.Launch.WaitP50Ticks);
        Assert.Equal(0L, allocated);
        Assert.True(ticksPerSample / TimeSpan.FromSeconds(5).Ticks < 0.001,
            $"Measured {ticksPerSample / TimeSpan.TicksPerMillisecond:F3} ms of thread CPU per sample.");

        GateHostSampleRow Sample() => observation.TakeSample(clock, native.ReadHost(), clock.GetTimestamp(),
            clock.GetUtcNow(), AcceptanceGatePhaseNames.LaneExecution, false);

        void AddLaunchTimings()
        {
            capture.Samples.Enqueue(new(30_000, 0, 20_000));
            capture.Samples.Enqueue(new(10_000, 0, 40_000));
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
