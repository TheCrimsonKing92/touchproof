using System.ComponentModel;
using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: the fixture owns its child and signals it through a private stdin pipe.
public sealed class ProcessLivenessProbeTests
{
    private static readonly DateTimeOffset StartTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ChildIsLiveUntilExitAndRequiresAnExactStartTime()
    {
        var start = new ProcessStartInfo(WorkerShell.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in WorkerShell.BaseArguments())
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add("[void][Console]::In.ReadLine()");

        Process? spawned = null;
        using var capture = TestChildProcessCapture.Start(start, start: info => spawned = Process.Start(info));
        var child = Assert.IsType<Process>(spawned);
        var pid = child.Id;
        var startedAt = new DateTimeOffset(child.StartTime);
        Assert.Equal(ProcessLiveness.Live, ProcessLivenessProbe.Probe(pid));
        Assert.Equal(ProcessLiveness.Live, ProcessLivenessProbe.Probe(pid, startedAt.ToOffset(TimeSpan.FromHours(3))));
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Probe(pid, startedAt.AddTicks(1)));

        child.StandardInput.Close();
        Assert.Equal(0, capture.Complete().ExitCode);
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Probe(pid));
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Probe(pid, startedAt));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(0)]
    [InlineData(-1)]
    public void AbsentOrInvalidPidIsExited(int pid) =>
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Probe(pid));

    [Fact]
    public void WindowsSystemProcessIsLiveWithoutStartTime()
    {
        if (OperatingSystem.IsWindows())
            Assert.Equal(ProcessLiveness.Live, ProcessLivenessProbe.Probe(4));
    }

    [Fact]
    public void AccessDeniedPreservesExistenceAndChecksRequiredIdentity()
    {
        static bool ReadDenied() => throw new Win32Exception(5);

        Assert.Equal(ProcessLiveness.Live, ProcessLivenessProbe.Classify(null, ReadDenied,
            () => throw new InvalidOperationException("No start time was requested.")));
        Assert.Equal(ProcessLiveness.Live, ProcessLivenessProbe.Classify(StartTime, ReadDenied, () => StartTime));
        Assert.Equal(ProcessLiveness.Exited,
            ProcessLivenessProbe.Classify(StartTime, ReadDenied, () => StartTime.AddTicks(1)));
        Assert.Equal(ProcessLiveness.Unknown,
            ProcessLivenessProbe.Classify(StartTime, ReadDenied, () => throw new Win32Exception(5)));
    }

    [Fact]
    public void ProbeDistinguishesDisappearanceFromUnreadableStartTime()
    {
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Classify(StartTime,
            () => true, () => throw new NotSupportedException()));
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Classify(StartTime,
            () => throw new InvalidOperationException(), () => throw new NotSupportedException()));
        Assert.Equal(ProcessLiveness.Exited, ProcessLivenessProbe.Classify(StartTime,
            () => false, () => throw new InvalidOperationException()));
        Assert.Equal(ProcessLiveness.Unknown, ProcessLivenessProbe.Classify(StartTime,
            () => false, () => throw new NotSupportedException()));
    }

    [Fact]
    public void UnexpectedExitReadFailurePropagates()
    {
        var failure = new Win32Exception(6);
        Assert.Same(failure, Assert.Throws<Win32Exception>(() =>
            ProcessLivenessProbe.Classify(null, () => throw failure, () => StartTime)));
    }
}
