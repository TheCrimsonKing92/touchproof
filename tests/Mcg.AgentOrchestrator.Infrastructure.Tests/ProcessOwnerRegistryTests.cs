using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Collection(TestCollections.JobAccounting)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class ProcessOwnerRegistryTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Theory]
    [InlineData("Worker")]
    [InlineData("Evidence")]
    [InlineData("Repair")]
    [InlineData("Gate")]
    public void RegistrationOwnsAndClosesTheDuplicate(string name)
    {
        var kind = Enum.Parse<ProcessOwnerKind>(name);
        using var registry = new ProcessOwnerRegistry();
        using var handle = new SafeFileHandle((nint)123, ownsHandle: false);
        var id = registry.Register(kind, handle, dispatchPid: 42);
        var entry = Assert.Single(registry.Snapshot());
        Assert.Equal(id, entry.Id);
        Assert.Equal(kind, entry.Owner);
        Assert.Same(handle, entry.Handle);
        Assert.Equal(42, entry.DispatchPid);

        registry.Drop(id);

        Assert.Empty(registry.Snapshot());
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void NamedGateIsRegisteredOnceAndSuppliesItsFinalCountersAfterDrop()
    {
        using var registry = new ProcessOwnerRegistry();
        registry.RegisterNamed(ProcessOwnerKind.Gate, "named-gate", existing: false);
        registry.RegisterNamed(ProcessOwnerKind.Gate, "named-gate", existing: true);
        var entry = Assert.Single(registry.Snapshot());
        Assert.Equal(ProcessOwnerKind.Gate, entry.Owner);
        Assert.Equal("named-gate", entry.JobName);
        Assert.False(entry.Existing);
        Assert.Null(entry.Handle);

        var final = new ProcessOwnerJobCounters(5000, 8, 6, 4, 0);
        registry.CompleteNamed("named-gate", final);

        Assert.Empty(registry.Snapshot());
        var completed = new List<ProcessOwnerRegistration>();
        registry.Observe(completed.Add);
        Assert.Equal(final, Assert.Single(completed).Final);
        completed.Clear();
        registry.Observe(completed.Add);
        Assert.Empty(completed);
    }

    [Theory(Skip = "Requires Windows named job objects.", SkipUnless = nameof(IsWindows))]
    [InlineData("Evidence", HostAttributionSample.Evidence)]
    [InlineData("Repair", HostAttributionSample.Repair)]
    [InlineData("Worker", HostAttributionSample.WorkerBuildTest)]
    public void SurvivingChildKeepsCpuAndMemoryAttributionAcrossGenerations(string ownerName, string sampleOwner)
    {
        var owner = Enum.Parse<ProcessOwnerKind>(ownerName);
        var prefix = $"Local\\mcg-owner-restart-{Guid.NewGuid():N}";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-ready");
        using var work = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-work");
        using var measured = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-measured");
        using var release = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-release");
        var deadline = TimeSpan.FromMinutes(1);
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", $$"""
            $ErrorActionPreference = 'Stop'
            $ready = [Threading.EventWaitHandle]::OpenExisting('{{prefix}}-ready')
            $work = [Threading.EventWaitHandle]::OpenExisting('{{prefix}}-work')
            $measured = [Threading.EventWaitHandle]::OpenExisting('{{prefix}}-measured')
            $release = [Threading.EventWaitHandle]::OpenExisting('{{prefix}}-release')
            [void]$ready.Set()
            if (-not $work.WaitOne(120000)) { exit 1 }
            $process = [Diagnostics.Process]::GetCurrentProcess()
            $before = $process.TotalProcessorTime
            do {
                for ($i = 0; $i -lt 1000; $i++) { [void][Math]::Sqrt($i) }
                if ($release.WaitOne(0)) { exit 3 }
            } until (($process.TotalProcessorTime - $before).TotalMilliseconds -ge 100)
            [void]$measured.Set()
            if (-not $release.WaitOne(120000)) { exit 2 }
            """ })
            info.ArgumentList.Add(arg);

        try
        {
            var identity = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            int pid;
            SafeFileHandle firstHandle;
            using (var first = new ProcessOwnerRegistry())
            {
                Assert.True(first.TryInstall());
                using var scope = ProcessOwnerScope.Begin(owner, owner == ProcessOwnerKind.Worker ? identity : null);
                using var group = owner == ProcessOwnerKind.Worker ? OwnedProcessGroup.CreateContained() : null;
                using var child = group is null
                    ? ProcessOwnerAccountingJob.StartSuppressed(info, owner, identity)
                    : group.StartRedirected(info);
                pid = child.Id;
                firstHandle = Assert.IsType<SafeFileHandle>(Assert.Single(first.Snapshot()).Handle);
                Assert.True(ready.WaitOne(deadline), "The child did not signal readiness.");
                if (group is not null)
                    Assert.True(group.TryDetachWithoutKill(pid));
            }

            Assert.True(firstHandle.IsClosed);
            using var next = new ProcessOwnerRegistry();
            Assert.True(next.TryInstall());
            ProcessOwnerAccountingJob.ObserveExisting(owner, identity, pid);
            var recovered = Assert.Single(next.Snapshot());
            Assert.Equal(owner, recovered.Owner);
            Assert.True(recovered.Existing);

            var clock = new HostAttributionTestClock();
            using var reader = new HostAttributionReader();
            var sampler = new HostAttributionSampler(clock, next, reader);
            Assert.Null(sampler.TakeSample());
            work.Set();
            Assert.True(measured.WaitOne(deadline), "The child did not finish the measured CPU work.");
            clock.Advance(HostAttributionSampler.SamplePeriod);

            var sample = Assert.IsType<HostAttributionSample>(sampler.TakeSample());
            Assert.True(sample.Owners[sampleOwner].BusyMillicores is > 0);
            Assert.True(sample.Owners[sampleOwner].CommittedBytes is > 0);
        }
        finally
        {
            work.Set();
            release.Set();
        }
    }
}
