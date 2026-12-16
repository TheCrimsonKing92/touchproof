using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit.Sdk;

// Parallel-safe: each test owns its child process and its stdin pipe.
public sealed class SpawnedProcessIdentityTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows process identity reads.", SkipUnless = nameof(IsWindows))]
    public void Read_returns_the_started_child_identity()
    {
        var child = StartChild();
        try
        {
            using var process = Process.GetProcessById(child.Id);
            var identity = SpawnedProcessIdentity.Read(process);

            Assert.Equal(child.Id, identity.ProcessId);
            Assert.Equal("cmd.exe", Path.GetFileName(identity.ImagePath), ignoreCase: true);
        }
        finally
        {
            ProcessTreeGuiSuppressionTestsHandleListSupport.Stop(child);
        }
    }

    [Fact(Skip = "Requires Windows process identity reads.", SkipUnless = nameof(IsWindows))]
    public void Read_reports_the_exited_child_pid_and_failure_reason()
    {
        var child = StartChild();
        try
        {
            var pid = child.Id;
            using var process = Process.GetProcessById(pid);
            child.StandardInput.Close();
            Assert.True(child.WaitForExit(120_000), "The child did not exit after stdin closed.");

            var failure = Assert.ThrowsAny<XunitException>(() => SpawnedProcessIdentity.Read(process));

            Assert.Contains(pid.ToString(CultureInfo.InvariantCulture), failure.Message, StringComparison.Ordinal);
            Assert.Contains("reason=process-exited", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            ProcessTreeGuiSuppressionTestsHandleListSupport.Stop(child);
        }
    }

    private static HandleListLaunchedProcess StartChild() =>
        HandleListProcessLauncher.Start(new ProcessStartInfo("cmd.exe", "/d /q /c set /p identifier=")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        });
}
