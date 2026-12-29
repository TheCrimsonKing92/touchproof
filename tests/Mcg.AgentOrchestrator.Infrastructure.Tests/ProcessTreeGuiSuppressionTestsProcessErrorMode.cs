using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class ProcessTreeGuiSuppressionTestsProcessErrorMode
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Xunit.Fact]
    public void Initialization_PreservesExistingFlagsAndWritesOnce()
    {
        uint mode = 0x4;
        var writes = 0;
        var initialized = 0;
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => mode, value =>
        {
            writes++;
            var before = mode;
            mode = value;
            return before;
        });

        ProcessTreeGuiSuppression.InitializeProcessErrorMode(access, ref initialized);
        ProcessTreeGuiSuppression.InitializeProcessErrorMode(access, ref initialized);

        Assert.Equal(1, writes);
        Assert.Equal(0x4u | ProcessTreeGuiSuppression.SuppressedErrorModeFlags, mode);
    }

    [Xunit.Theory(Skip = "Requires Windows error-mode inheritance.", SkipUnless = nameof(IsWindows))]
    [Xunit.InlineData("git")]
    [Xunit.InlineData("start")]
    [Xunit.InlineData("native")]
    public void Startup_ChildInheritsSuppressionOnEveryLaunchPath(string path)
    {
        // Do not initialize here: this assertion proves the assembly startup hook ran.
        AssertSuppressed(GetErrorMode());
        var root = CreateRoot();
        var previousObserver = GitCli.StartInfoObserver;
        try
        {
            GitCli.StartInfoObserver = start => ProcessTreeGuiSuppressionTestsHandleListSupport.PinEnvironment(start, root);
            var receipt = Path.Combine(root, "mode.txt");
            var start = new ProcessStartInfo(ProbeExecutable()) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--report-error-mode");
            start.ArgumentList.Add(receipt);
            ProcessTreeGuiSuppressionTestsHandleListSupport.PinEnvironment(start, root);
            if (path == "git")
            {
                var result = GitCli.RunExecutable(start.FileName, root, 60_000,
                    "--report-error-mode", receipt);
                Assert.True(result.Succeeded, result.Error);
            }
            else if (path == "native")
            {
                using var launch = OwnedProcessGroup.StartSuspended(start);
                launch.Resume();
                Assert.True(launch.WaitForOwnedExit(TimeSpan.FromSeconds(60)), "Mode probe did not exit its owned job.");
                Assert.Equal(0, launch.TryReadOwnedExitCode());
            }
            else
            {
                using var child = ProcessTreeGuiSuppression.Start(start);
                try
                {
                    Assert.True(child.WaitForExit(60_000), "Mode probe did not exit.");
                    Assert.Equal(0, child.ExitCode);
                }
                finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            }
            Assert.True(File.Exists(receipt), "Mode probe did not publish its error-mode receipt.");
            AssertSuppressed(uint.Parse(File.ReadAllText(receipt), CultureInfo.InvariantCulture));
        }
        finally
        {
            GitCli.StartInfoObserver = previousObserver;
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Theory(Skip = "Requires Windows launch policy.", SkipUnless = nameof(IsWindows))]
    [Xunit.InlineData(false, "console")]
    [Xunit.InlineData(false, "error-mode")]
    [Xunit.InlineData(false, "suppressed")]
    [Xunit.InlineData(false, "start")]
    [Xunit.InlineData(false, "git")]
    [Xunit.InlineData(false, "native")]
    [Xunit.InlineData(false, "capture")]
    [Xunit.InlineData(true, "console")]
    [Xunit.InlineData(true, "error-mode")]
    [Xunit.InlineData(true, "suppressed")]
    [Xunit.InlineData(true, "start")]
    [Xunit.InlineData(true, "git")]
    [Xunit.InlineData(true, "native")]
    [Xunit.InlineData(true, "capture")]
    public void Launches_WriteNoModeUnlessFlagsNeedOnePersistentRepair(bool clearFlags, string path)
    {
        uint mode = clearFlags ? 0x4u : 0x4u | ProcessTreeGuiSuppression.SuppressedErrorModeFlags;
        var writes = 0;
        using var diagnostics = new StringWriter();
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => mode, value =>
        {
            writes++;
            var before = mode;
            mode = value;
            return before;
        }, diagnostics.WriteLine);
        var previousObserver = GitCli.StartInfoObserver;
        var root = CreateRoot();
        try
        {
            GitCli.StartInfoObserver = start => PinEnvironment(start, root);
            for (var i = 0; i < 2; i++)
            {
                var start = ExitCommand();
                PinEnvironment(start, root);
                switch (path)
                {
                    case "console":
                        using (ProcessTreeGuiSuppression.AcquireConsoleForChildSpawn(access)) { }
                        break;
                    case "error-mode":
                        using (ProcessTreeGuiSuppression.AcquireErrorModeForChildSpawn(access)) { }
                        break;
                    case "suppressed":
                        using (ProcessTreeGuiSuppression.AcquireSuppressedChildSpawn(false, access)) { }
                        break;
                    case "start":
                        using (var child = ProcessTreeGuiSuppression.Start(start, access))
                        {
                            try { Assert.True(child.WaitForExit(60_000), "Managed counting probe did not exit."); }
                            finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                        }
                        break;
                    case "git":
                        var git = GitCli.RunExecutable("git", root, 60_000, ["--version"], access, null);
                        Assert.True(git.Succeeded, git.Error);
                        break;
                    case "native":
                    case "capture":
                        using (var launch = path == "native"
                            ? OwnedProcessGroup.StartSuspended(start, access)
                            : OwnedProcessGroup.StartSuspendedWithFileCapture(start,
                                Path.Combine(root, $"out-{i}"), Path.Combine(root, $"err-{i}"), errorModeAccess: access))
                        {
                            launch.Resume();
                            Assert.True(launch.WaitForOwnedExit(TimeSpan.FromSeconds(60)), "Native counting probe did not exit.");
                        }
                        break;
                    default: throw new ArgumentOutOfRangeException(nameof(path));
                }
                Assert.Equal(clearFlags ? 1 : 0, writes);
            }
            Assert.Equal(0x4u | ProcessTreeGuiSuppression.SuppressedErrorModeFlags, mode);
            var lines = diagnostics.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            if (clearFlags)
                Assert.StartsWith("PROCESS_ERROR_MODE_REPAIRED entry=", Assert.Single(lines));
            else
                Assert.Empty(lines);
        }
        finally
        {
            GitCli.StartInfoObserver = previousObserver;
            Directory.Delete(root, recursive: true);
        }
    }

    [Xunit.Fact(Skip = "Requires Windows launch policy.", SkipUnless = nameof(IsWindows))]
    public void RepairFailure_ReportsFailureAndStillCreatesChild()
    {
        using var diagnostics = new StringWriter();
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => 0,
            _ => throw new InvalidOperationException("injected repair failure"), diagnostics.WriteLine);
        using var child = ProcessTreeGuiSuppression.Start(ExitCommand(), access);
        try
        {
            Assert.True(child.WaitForExit(60_000), "Repair-failure probe did not exit.");
            Assert.Equal(0, child.ExitCode);
            Assert.Contains("PROCESS_ERROR_MODE_REPAIR_FAILED entry=Start", diagnostics.ToString());
        }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
    }

    [Xunit.Fact]
    public void NullDiagnostic_Repair_RecordsNoticeWithEmptyStderr() => WithEmptyRepairLog(() =>
    {
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => 0, _ => 0);

        Assert.Empty(AsyncLocalConsoleRouter.CaptureError(() =>
            ProcessTreeGuiSuppression.EnsureLaunchSuppression(LaunchLockEntryPoint.Start, access)));
        Assert.Equal($"PROCESS_ERROR_MODE_REPAIRED entry=Start before=0 after={ProcessTreeGuiSuppression.SuppressedErrorModeFlags}",
            Assert.Single(ProcessErrorModeRepairLog.GetSnapshot()));
    });

    [Xunit.Fact]
    public void NullDiagnostic_RepairFailure_RecordsNoticeWithEmptyStderr() => WithEmptyRepairLog(() =>
    {
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => 0,
            _ => throw new InvalidOperationException("injected repair failure"));

        Assert.Empty(AsyncLocalConsoleRouter.CaptureError(() =>
            ProcessTreeGuiSuppression.EnsureLaunchSuppression(LaunchLockEntryPoint.Start, access)));
        Assert.Equal("PROCESS_ERROR_MODE_REPAIR_FAILED entry=Start error=InvalidOperationException",
            Assert.Single(ProcessErrorModeRepairLog.GetSnapshot()));
    });

    [Xunit.Fact]
    public void ExplicitDiagnostic_ReceivesNoticeAndLeavesLogEmpty() => WithEmptyRepairLog(() =>
    {
        var diagnostics = new List<string>();
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => 0, _ => 0, diagnostics.Add);

        Assert.Empty(AsyncLocalConsoleRouter.CaptureError(() =>
            ProcessTreeGuiSuppression.EnsureLaunchSuppression(LaunchLockEntryPoint.Start, access)));
        Assert.StartsWith("PROCESS_ERROR_MODE_REPAIRED entry=Start", Assert.Single(diagnostics));
        Assert.Empty(ProcessErrorModeRepairLog.GetSnapshot());
    });

    [Xunit.Fact]
    public void ThrowingDiagnostic_DoesNotRecordOrThrow() => WithEmptyRepairLog(() =>
    {
        var calls = 0;
        var access = new ProcessTreeGuiSuppression.ErrorModeAccess(() => 0, _ => 0, _ =>
        {
            calls++;
            throw new InvalidOperationException("injected diagnostic failure");
        });

        Assert.Empty(AsyncLocalConsoleRouter.CaptureError(() =>
            ProcessTreeGuiSuppression.EnsureLaunchSuppression(LaunchLockEntryPoint.Start, access)));
        Assert.Equal(1, calls);
        Assert.Empty(ProcessErrorModeRepairLog.GetSnapshot());
    });

    [Xunit.Fact]
    public void RepairLog_Overflow_KeepsNewest256InOrder() => WithEmptyRepairLog(() =>
    {
        for (var index = 0; index <= 256; index++)
            ProcessErrorModeRepairLog.Record($"notice {index}");

        var snapshot = ProcessErrorModeRepairLog.GetSnapshot();
        Assert.Equal(snapshot, ProcessErrorModeRepairLog.GetSnapshot());
        ProcessErrorModeRepairLog.Clear();

        Assert.Empty(ProcessErrorModeRepairLog.GetSnapshot());
        Assert.Equal(Enumerable.Range(1, 256).Select(index => $"notice {index}"), snapshot);
    });

    [Xunit.Fact]
    public void RepairLog_ThrowingObserver_IsSwallowedAfterRetention() => WithEmptyRepairLog(() =>
    {
        ProcessErrorModeRepairLog.Record("before attachment");
        var observed = new List<(string Notice, string[] Snapshot)>();
        ProcessErrorModeRepairLog.Observer = notice =>
        {
            observed.Add((notice, ProcessErrorModeRepairLog.GetSnapshot()));
            throw new InvalidOperationException("injected observer failure");
        };
        Assert.Empty(observed);

        ProcessErrorModeRepairLog.Clear();
        ProcessErrorModeRepairLog.Record("after attachment");

        var notification = Assert.Single(observed);
        Assert.Equal("after attachment", notification.Notice);
        Assert.Equal(notification.Notice, Assert.Single(notification.Snapshot));
        Assert.Equal(notification.Notice, Assert.Single(ProcessErrorModeRepairLog.GetSnapshot()));
    });

    private static void WithEmptyRepairLog(Action test)
    {
        var previousObserver = ProcessErrorModeRepairLog.Observer;
        try
        {
            ProcessErrorModeRepairLog.Observer = null;
            ProcessErrorModeRepairLog.Clear();
            test();
        }
        finally
        {
            ProcessErrorModeRepairLog.Clear();
            ProcessErrorModeRepairLog.Observer = previousObserver;
        }
    }

    internal static string ProbeExecutable()
    {
        var assembly = typeof(ProcessTreeGuiSuppressionTestsProcessErrorMode).Assembly;
        return ProbeExecutable(Path.GetDirectoryName(assembly.Location)!,
            assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration);
    }

    internal static string ProbeExecutable(string closureDirectory, string configuration)
    {
        const string project = "Mcg.AgentOrchestrator.ConsoleIoProbe";
        const string name = project + ".exe";
        var location = FixtureProbeLocator.Locate(closureDirectory, configuration, project, name);
        Assert.True(location.Directory is not null,
            $"Console I/O probe apphost was not built. Tried: {string.Join("; ", location.TriedPaths)}");
        return Path.Combine(location.Directory!, name);
    }

    internal static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mcg-error-mode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    internal static ProcessStartInfo ExitCommand() => new("cmd.exe", "/d /c exit 0")
        { UseShellExecute = false, CreateNoWindow = true };

    internal static void PinEnvironment(ProcessStartInfo start, string root)
    {
        string[] allowed = ["SystemRoot", "SystemDrive", "WINDIR", "PATH", "PATHEXT", "COMSPEC",
            "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT(x86)"];
        start.Environment.Clear();
        foreach (var name in allowed)
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        start.Environment["HOME"] = root;
        start.Environment["USERPROFILE"] = root;
        DotnetChildProfileEnvironment.Apply(start.Environment);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        PinDotnetHost(start.Environment);
    }

    internal static void PinDotnetHost(IDictionary<string, string?> environment)
    {
        // A private test runtime may have no machine registration.
        var runtimeRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        Assert.True(File.Exists(Path.Combine(runtimeRoot, "dotnet.exe")),
            "The executing test runtime has no dotnet host: " + runtimeRoot);
        environment["DOTNET_ROOT"] = runtimeRoot;
        environment["DOTNET_ROOT_" + RuntimeInformation.ProcessArchitecture.ToString().ToUpperInvariant()] = runtimeRoot;
        environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
    }

    internal static void PinDotnetMuxer(ProcessStartInfo start)
    {
        // The muxer loads its runtime beside the executable, independently of DOTNET_ROOT.
        PinDotnetHost(start.Environment);
        start.FileName = Path.Combine(start.Environment["DOTNET_ROOT"]!, "dotnet.exe");
    }

    internal static void AssertPinnedMuxer(ProcessStartInfo start)
    {
        AssertPinnedHost(start);
        Assert.Equal(Path.Combine(start.Environment["DOTNET_ROOT"]!, "dotnet.exe"), start.FileName, ignoreCase: true);
    }

    internal static void AssertPinnedHost(ProcessStartInfo start)
    {
        var expected = new FileInfo(typeof(object).Assembly.Location).Directory!.Parent!.Parent!.Parent!.FullName;
        Assert.Equal(expected, start.Environment["DOTNET_ROOT"], ignoreCase: true);
        Assert.Equal(expected, start.Environment[$"DOTNET_ROOT_{RuntimeInformation.ProcessArchitecture}".ToUpperInvariant()], ignoreCase: true);
        Assert.Equal("0", start.Environment["DOTNET_MULTILEVEL_LOOKUP"]);
    }

    [Xunit.Fact(Skip = "Requires Windows probe apphost.", SkipUnless = nameof(IsWindows))]
    public async Task PinEnvironment_MissingAmbientDotnetRoot_LaunchesProbeWithLoadedRuntimeRoot()
    {
        var root = CreateRoot();
        var architectureKey = $"DOTNET_ROOT_{RuntimeInformation.ProcessArchitecture}".ToUpperInvariant();
        var previousRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var previousArchitectureRoot = Environment.GetEnvironmentVariable(architectureKey);
        try
        {
            var missing = Path.Combine(root, "missing");
            Environment.SetEnvironmentVariable("DOTNET_ROOT", missing);
            Environment.SetEnvironmentVariable(architectureKey, missing);
            var start = new ProcessStartInfo(ProbeExecutable())
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "--handle-list-probe", "echo", "pinned" }
            };
            PinEnvironment(start, root);
            AssertPinnedHost(start);
            using var child = ProcessTreeGuiSuppression.Start(start);
            try
            {
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                Assert.True(child.WaitForExit(60_000), "Pinned probe did not exit.");
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10));
                if (child.ExitCode != 0)
                    Assert.Fail(ProcessTreeGuiSuppressionTestsHandleListSupport.FormatProbeExit(child.ExitCode, await stderr));
                Assert.Contains("pinned", await stdout);
            }
            finally
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", previousRoot);
            Environment.SetEnvironmentVariable(architectureKey, previousArchitectureRoot);
            Directory.Delete(root, true);
        }
    }

    [Xunit.Fact(Skip = "Requires Windows dotnet host.", SkipUnless = nameof(IsWindows))]
    public void PinDotnetMuxer_MissingAmbientDotnetRoot_BuildsHarnessStartInfoWithLoadedRuntimeHost()
    {
        var root = CreateRoot();
        var architectureKey = $"DOTNET_ROOT_{RuntimeInformation.ProcessArchitecture}".ToUpperInvariant();
        var previousRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var previousArchitectureRoot = Environment.GetEnvironmentVariable(architectureKey);
        try
        {
            var missing = Path.Combine(root, "missing");
            Environment.SetEnvironmentVariable("DOTNET_ROOT", missing);
            Environment.SetEnvironmentVariable(architectureKey, missing);

            var start = ConsoleHostExperimentHarness.CreateStartInfo("probe.dll", ["--conhost-experiment"]);

            AssertPinnedMuxer(start);
            var expected = new FileInfo(typeof(object).Assembly.Location).Directory!.Parent!.Parent!.Parent!.FullName;
            Assert.Equal(Path.Combine(expected, "dotnet.exe"), start.FileName, ignoreCase: true);
            Assert.Equal(expected, start.Environment["DOTNET_ROOT"], ignoreCase: true);
            Assert.Equal(expected, start.Environment[architectureKey], ignoreCase: true);
            Assert.NotEqual(missing, start.Environment["DOTNET_ROOT"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ROOT", previousRoot);
            Environment.SetEnvironmentVariable(architectureKey, previousArchitectureRoot);
            Directory.Delete(root, true);
        }
    }

    private static void AssertSuppressed(uint mode) => Assert.Equal(
        ProcessTreeGuiSuppression.SuppressedErrorModeFlags, mode & ProcessTreeGuiSuppression.SuppressedErrorModeFlags);

    [DllImport("kernel32.dll")]
    private static extern uint GetErrorMode();
}
