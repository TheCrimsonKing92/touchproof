using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AssemblyTempRootCleanupHolderDiagnosticsTests
{
    [Fact]
    public async Task FailedRemovalNamesMatchingProcessAndPreservesCleanupFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-holder-root");
        var command = $"powershell -Command Get-Content '{root}'";
        var snapshot = Snapshot(
            Process(424242, 31337, "powershell.exe", command),
            Process(535353, 31338, "unrelated-sentinel.exe", "unrelated-holder-sentinel"));

        var message = await FailedCleanup(root, () => snapshot);

        Assert.StartsWith($"Assembly temp-root cleanup failed for '{root}'", message);
        Assert.Contains("hresult=0x80070020, attempts=6", message);
        Assert.Contains($"at '{Path.Combine(root, "held")}'", message);
        Assert.Contains("pid=424242 parent=31337 image=powershell.exe cmd=" + command, message);
        Assert.DoesNotContain("535353", message);
        Assert.DoesNotContain("unrelated-holder-sentinel", message);
    }

    [Fact]
    public async Task FailedRemovalReportsSnapshotExceptionWithoutReplacingOriginalFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-holder-root");
        var message = await FailedCleanup(root, () => throw new IOException("snapshot denied\r\nsecond line"));

        Assert.StartsWith($"Assembly temp-root cleanup failed for '{root}'", message);
        Assert.Contains("in use", message);
        Assert.Contains("process snapshot unavailable: IOException: snapshot denied  second line", message);
    }

    [Fact]
    public async Task FailedRemovalExplicitlyReportsNoMatchingProcesses()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-holder-root");
        var message = await FailedCleanup(root, () => ProcessCommandLineSnapshot.Empty);

        Assert.Contains($"no live process command line or executable path contains '{root}'", message);
    }

    [Fact]
    public async Task FailedRemovalListsAllMatchesIncludingExecutablePathsAndPartialSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), "cleanup-holder-root");
        var records = new[]
        {
            Process(Environment.ProcessId, 10, "current.exe", root),
            Process(424242, 11, "path-holder.exe", "path-only") with
            {
                ExecutablePath = Path.Combine(root, "worker.exe").ToUpperInvariant().Replace('\\', '/')
            },
            Process(535353, 12, "exited.exe", root) with { Status = ProcessInspectionStatus.Exited }
        };
        var snapshot = new ProcessCommandLineSnapshot(records.ToDictionary(process => process.ProcessId),
            new ProcessInspectionFailure(ProcessInspectionStatus.AccessDenied, 5, "inspect-process"));

        var message = await FailedCleanup(root, () => snapshot);

        Assert.Contains($"pid={Environment.ProcessId} parent=10 image=current.exe cmd={root}", message);
        Assert.Contains("pid=424242 parent=11 image=path-holder.exe cmd=path-only", message);
        Assert.DoesNotContain("image=exited.exe", message);
        Assert.Contains("process snapshot incomplete: status=AccessDenied, operation=inspect-process, native_error=5", message);
    }

    private static async Task<string> FailedCleanup(
        string root, Func<ProcessCommandLineSnapshot> snapshot)
    {
        using var stderr = new StringWriter();
        var fixture = new AssemblyTempRootCleanupFixture(
            () => TempRootDeleteOutcome.Failure(root, "IOException", Path.Combine(root, "held"),
                0, "in use", unchecked((int)0x80070020), 6),
            stderr, snapshot);
        await fixture.DisposeAsync();
        var line = Assert.Single(stderr.ToString().Split('\n'),
            line => line.StartsWith(AssemblyCleanupFailureDiagnostic.Prefix, StringComparison.Ordinal));
        return AssemblyCleanupFailureDiagnosticTests.ReadField(line, "message");
    }

    private static ProcessInspectionRecord Process(int pid, int parentPid, string image, string command) =>
        new(pid, parentPid, image, null, null, command, ProcessInspectionStatus.Available);

    private static ProcessCommandLineSnapshot Snapshot(params ProcessInspectionRecord[] records) =>
        new(records.ToDictionary(process => process.ProcessId));
}
