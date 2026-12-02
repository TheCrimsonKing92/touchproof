using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class GateHostSamplerJobAccountingTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires a Windows job object.", SkipUnless = nameof(IsWindows))]
    public async Task FinalNativeSampleMatchesIndependentBasicAccountingQuery()
    {
        // The named job is private to this test, and the launch capture is scoped to its execution context.
        var name = $"Local\\mcg-sample-test-{Guid.NewGuid():N}";
        using var job = OwnedProcessGroup.WindowsJob.CreateKillOnCloseJob(allowBreakaway: false, name: name);
        using var capture = LaunchLockTelemetry.BeginCapture();
        var clock = TimeProvider.System;
        var native = new GateHostSampler.WindowsNativeReader();
        var sampler = new GateHostSampler(clock, native);
        using var observation = sampler.BeginObservation(Guid.NewGuid().ToString("N"), capture, clock.GetTimestamp(), name);
        Assert.Equal(0u, observation.InitialProcessCount);

        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var first = HandleListProcessLauncher.Start(info, job: job);
        using var second = HandleListProcessLauncher.Start(info, job: job);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var exitsAndDrains = Task.WhenAll(first.WaitForExitAsync(deadline.Token), second.WaitForExitAsync(deadline.Token),
            first.StandardOutput.ReadToEndAsync(deadline.Token), first.StandardError.ReadToEndAsync(deadline.Token),
            second.StandardOutput.ReadToEndAsync(deadline.Token), second.StandardError.ReadToEndAsync(deadline.Token));
        try { await exitsAndDrains; }
        catch (OperationCanceledException) { Assert.Fail("The two job children did not exit and close their output pipes."); }
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);

        // Wait for the job's accounting to settle after the process exit handles signal.
        var direct = ReadBasic(job);
        while (direct.Active != 0 && !deadline.IsCancellationRequested)
        {
            await Task.Yield();
            direct = ReadBasic(job);
        }
        Assert.Equal(0u, direct.Active);
        Assert.True(direct.Total >= 2, $"Expected accounting for both launched children. The job reported {direct.Total}.");
        var final = observation.TakeSample(clock, native.ReadHost(), clock.GetTimestamp(), clock.GetUtcNow(), null, false);
        Assert.False(final.Flags.HasFlag(GateHostSampleFlags.JobUnavailable));
        Assert.False(final.Flags.HasFlag(GateHostSampleFlags.JobMemoryUnavailable));
        Assert.Equal(direct.Total, final.Job.ProcessesCreated);
        Assert.Equal(direct.Active, final.Job.ActiveProcesses);
        Assert.Equal(direct.User, final.Job.UserTimeTicks);
        Assert.Equal(direct.Kernel, final.Job.KernelTimeTicks);
    }

    private static BasicAccounting ReadBasic(SafeFileHandle job)
    {
        Assert.True(QueryInformationJobObject(job, 1, out var basic, (uint)Marshal.SizeOf<BasicAccounting>(), IntPtr.Zero),
            $"Direct Windows job query failed with error {Marshal.GetLastWin32Error()}.");
        return basic;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccounting
    {
        public ulong User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, Active, Terminated;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out BasicAccounting basic,
        uint length, IntPtr returned);
}
