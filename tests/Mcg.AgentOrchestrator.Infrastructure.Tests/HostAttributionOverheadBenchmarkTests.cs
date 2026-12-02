using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class HostAttributionOverheadBenchmarkTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows jobs, process, and thread counters.", SkipUnless = nameof(IsWindows))]
    public void TwentyLiveGroupsUseUnderOneTenthPercentOfOneCore()
    {
        using var registry = new ProcessOwnerRegistry();
        using var native = new HostAttributionReader();
        var clock = new HostAttributionTestClock();
        var sampler = new HostAttributionSampler(clock, registry, native);
        var groups = new List<OwnedProcessGroup>();
        var children = new List<HandleListLaunchedProcess>();
        var path = Path.Combine(Path.GetTempPath(), "host-attribution-benchmark-" + Guid.NewGuid().ToString("N"),
            "attribution-samples.jsonl");
        var store = new HostAttributionStore(path);
        try
        {
            foreach (var _ in Enumerable.Range(0, 20))
            {
                var group = OwnedProcessGroup.CreateContained();
                groups.Add(group);
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (var argument in new[] { "/d", "/q", "/c", "set /p READY=" })
                    start.ArgumentList.Add(argument);
                var child = group.StartRedirected(start);
                children.Add(child);
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
                Assert.False(child.HasExited);
                Assert.True(group.TryDuplicateAccountingHandle(out var handle));
                registry.Register(ProcessOwnerKind.Evidence, handle);
            }
            Assert.Equal(20, registry.Snapshot().Length);
            Assert.Null(sampler.TakeSample());
            for (var i = 0; i < 20; i++)
                TakeSample();

            const int count = 200;
            var before = ReadThreadCpuTicks();
            HostAttributionSample? row = null;
            for (var i = 0; i < count; i++)
                row = TakeSample();

            var ticksPerSample = (double)(ReadThreadCpuTicks() - before) / count;
            Assert.True(ticksPerSample / HostAttributionSampler.SamplePeriod.Ticks < 0.001,
                $"Measured {ticksPerSample / TimeSpan.TicksPerMillisecond:F3} ms of thread CPU per sample.");
            Assert.True(row!.Host.CommittedBytes > 0);
            Assert.NotNull(row.Host.ReadBytes);
            Assert.NotNull(row.Host.WriteBytes);
            Assert.True(row.Owners["evidence"].CommittedBytes > 0);
        }
        finally
        {
            foreach (var group in groups)
                group.Kill();
            foreach (var child in children)
                child.Dispose();
            var directory = Path.GetDirectoryName(path)!;
            if (Directory.Exists(directory))
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
        }

        HostAttributionSample TakeSample()
        {
            clock.Advance(HostAttributionSampler.SamplePeriod);
            var sample = sampler.TakeSample()!;
            store.Append(sample);
            return sample;
        }
    }

    private static ulong ReadThreadCpuTicks()
    {
        Assert.True(GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user));
        return kernel + user;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(nint thread, out ulong created, out ulong exited, out ulong kernel, out ulong user);
}
