using System.Diagnostics;
using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;
using static DotnetBuildEnvironmentManagerTests;

[Xunit.Collection("DotnetBuildSlotsHostOnly")]
[Xunit.Trait("Isolation", "DotnetBuildSlotsHostOnly")]
public sealed class DotnetBuildEnvironmentManagerTestsLocalHostOnlyLockAttribution : DotnetBuildEnvironmentManagerRootedTestBase
{
    public static bool RestartManagerAvailable =>
        DotnetBuildEnvironmentManagerTestsLockAttributionLandingFixtures.RestartManagerAvailable;

    [Xunit.Trait("Category", "LocalHostOnly")]
    [Xunit.Fact(
        DisplayName = "LockAttribution_restart_manager_names_file_holder",
        Skip = "Requires Windows Restart Manager.",
        SkipUnless = nameof(RestartManagerAvailable))]
    public void LockAttributionRestartManagerNamesFileHolder()
    {
        using var currentProcess = Process.GetCurrentProcess();
        var currentProcessPath = currentProcess.MainModule?.FileName;
        Assert.True(File.Exists(currentProcessPath), $"Current test host path does not exist: {currentProcessPath}");
        var root = Path.Combine(Path.GetTempPath(), "mcg-rm-attribution-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        var lockedPath = Path.Combine(root, "held.bin");
        File.WriteAllText(lockedPath, "held");

        try
        {
            using var heldFile = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var attribution = LockAttribution.Attribute(
                lockedPath,
                null,
                "artifact-prep",
                "prepare-artifacts");

            if (attribution.Source != "restart-manager")
            {
                CheckNativeFileHolderAvailability(lockedPath);
            }

            Assert.Equal("restart-manager", attribution.Source);

            var holder = Assert.Single(attribution.Holders.Where(holder => holder.ProcessId == currentProcess.Id));
            var expectedStartTime = new DateTimeOffset(currentProcess.StartTime.ToUniversalTime(), TimeSpan.Zero);
            var expectedProcessName = FileVersionInfo.GetVersionInfo(currentProcessPath!).FileDescription;
            if (string.IsNullOrWhiteSpace(expectedProcessName))
            {
                expectedProcessName = currentProcess.ProcessName;
            }

            Assert.Equal(expectedProcessName, holder.ProcessName);
            Assert.True(holder.ProcessStartTime.HasValue);
            Assert.True(
                (holder.ProcessStartTime.Value - expectedStartTime).Duration() < TimeSpan.FromSeconds(2),
                $"Expected RM start time near {expectedStartTime:O}, got {holder.ProcessStartTime:O}.");
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private static void CheckNativeFileHolderAvailability(string lockedPath)
    {
        // Probe the same file while the original handle is still open.
        var startResult = RmStartSessionForTests(out var session, 0, Guid.NewGuid().ToString("N"));
        Assert.True(startResult == 0, $"The Restart Manager file-holder probe could not start a session ({startResult}).");
        try
        {
            var registerResult = RmRegisterResources(session, 1, [lockedPath], 0, IntPtr.Zero, 0, IntPtr.Zero);
            Assert.True(registerResult == 0, $"The Restart Manager file-holder probe could not register the held file ({registerResult}).");

            uint count = 0;
            var listResult = RmGetList(session, out var needed, ref count, IntPtr.Zero, out _);
            const int errorAccessDenied = 5;
            Assert.SkipWhen(listResult == errorAccessDenied && needed == 0,
                "Windows Restart Manager denied access to the held test file's application list (status 5).");
            Assert.SkipWhen(listResult == 0 && needed == 0,
                "Windows Restart Manager reported no applications for the held test file.");
            const int errorMoreData = 234;
            Assert.True(listResult == errorMoreData && needed > 0,
                $"The Restart Manager file-holder probe returned status {listResult} and application count {needed}.");
        }
        finally
        {
            _ = RmEndSessionForTests(session);
        }
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint session, uint fileCount, string[] files, uint applicationCount, IntPtr applications,
        uint serviceCount, IntPtr services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint session, out uint needed, ref uint count, IntPtr applications, out uint rebootReasons);
}
