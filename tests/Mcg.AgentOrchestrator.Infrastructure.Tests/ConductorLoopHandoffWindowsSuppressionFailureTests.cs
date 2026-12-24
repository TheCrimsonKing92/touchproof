using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class ConductorLoopHandoffWindowsSuppressionFailureTests : ConductorBatchLoopTests
{
    public ConductorLoopHandoffWindowsSuppressionFailureTests(ITestOutputHelper output)
        : base(output)
    {
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact(
        Skip = "Requires Windows process semantics.",
        SkipUnless = nameof(IsWindows))]
    public void ConductorLoopHandoffSuppressionFailureStillStartsSuccessor()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-suppression-failure");
        ConductorSupervisorProcessIdentity? successorIdentity = null;
        try
        {
            var stdoutPath = Path.Combine(root, "successor.out.log");
            var stderrPath = Path.Combine(root, "successor.err.log");
            var marker = "handoff-fail-open-marker-" + Guid.NewGuid().ToString("N");
            var scriptPath = Path.Combine(root, "write-marker.cmd");
            File.WriteAllText(scriptPath, $"@echo {marker}{Environment.NewLine}");
            var cmdPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");

            var result = ConductorLoopHandoff.LaunchDetachedWindows(
                new ConductLoopLaunchRequest("batch1", [], stdoutPath, stderrPath, root, 0),
                [cmdPath, "/d", "/c", scriptPath],
                createProcess: (flags, native) =>
                    (flags & 0x01000000) != 0 ? new(false, IntPtr.Zero, IntPtr.Zero, 0, 5) : native(flags),
                acquireConsoleSuppression: () => throw new System.ComponentModel.Win32Exception(5, "synthetic suppression failure"));

            successorIdentity = result.SuccessorIdentity;
            Assert.True(result.ProcessId > 0);
            Assert.Contains("breakawaySucceeded=false", result.LaunchDetail, StringComparison.Ordinal);
            Assert.Contains("fallback=inherit-job", result.LaunchDetail, StringComparison.Ordinal);
            Assert.Matches("residualJobMembership=(true|false)", result.LaunchDetail);
            Assert.True(WaitUntil(
                () => File.Exists(stdoutPath) && ReadAllTextShared(stdoutPath).Contains(marker, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10)),
                $"successor did not start after suppression failure. stdout={TryReadAllTextShared(stdoutPath)} stderr={TryReadAllTextShared(stderrPath)}");

            var conductEvents = File.ReadAllText(Path.Combine(root, ConductEventLogWriter.CurrentFileName));
            Assert.Contains("\"eventKind\":\"loop-handoff-console-suppression-failed\"", conductEvents, StringComparison.Ordinal);
            Assert.Contains("error=Win32Exception", conductEvents, StringComparison.Ordinal);
            Assert.Contains("nativeError=5", conductEvents, StringComparison.Ordinal);
            Assert.Contains("suppression=acquisition-failed", conductEvents, StringComparison.Ordinal);
        }
        finally
        {
            TestOwnedProcessStop.StopTreeIfSame(successorIdentity);

            TryDeleteDirectory(root);
        }
    }
}
