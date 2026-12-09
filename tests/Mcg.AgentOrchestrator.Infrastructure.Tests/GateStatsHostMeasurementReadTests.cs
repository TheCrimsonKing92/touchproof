using System.Diagnostics;
using System.Globalization;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Infrastructure;

// Fixtures own their files. The single child uses the isolated process-spawning collection and the launcher's monitor.
[Xunit.Collection("IsolatedProcessSpawning")]
public sealed class GateStatsHostMeasurementReadTests
{
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact]
    public void Launches_ShowsClassWaitAndOneWholeAttemptRowEvenWithDetailFilters()
    {
        using var fixture = new AttemptFiles();
        var current = fixture.Write("current", 3,
            Summary(42, "12", "4", "8"),
            ClassLine("Current", " wait_ms_total=12 wait_max_ms=8"),
            ClassLine("Mixed", " wait_ms_total=0 wait_max_ms=NaN"),
            "LAUNCH_LOCK_BY_SITE pid=42 class=Current site=Example.Run git=- launches=3",
            Summary(43, "30", "3", "20"),
            ClassLine("Current", " wait_ms_total=30 wait_max_ms=20", pid: 43),
            ClassLine("Zero", " wait_ms_total=0 wait_max_ms=0", pid: 43));
        var legacy = fixture.Write("legacy", 2, Summary(42, "5", "2", "3"), ClassLine("Legacy"), ClassLine("Mixed"));
        var absent = fixture.Write("absent", 1, ClassLine("Missing"));
        var partial = fixture.Write("partial", 4, Summary(42, "2", "", "0"), Summary(43, "3", "2", "0"));
        var report = fixture.Run("launches");

        Assert.EndsWith("\tcreate_ms_total=2.000\twait_ms_total=42.000\twait_max_ms=20.000", Row(report, "class=Current"));
        Assert.EndsWith("\twait_ms_total=unknown\twait_max_ms=unknown", Row(report, "class=Legacy"));
        Assert.EndsWith("\twait_ms_total=unknown\twait_max_ms=unknown", Row(report, "class=Mixed"));
        Assert.EndsWith("\twait_ms_total=0.000\twait_max_ms=0.000", Row(report, "class=Zero"));
        Assert.Contains("Whole-attempt launch-lock wait (p95 is max across processes)", report);
        Assert.Equal(4, report.Count(line => line.StartsWith("attempt=", StringComparison.Ordinal)));
        Assert.EndsWith("\twait_ms_total=42.000\twait_p95_ms=4.000\twait_max_ms=20.000", Row(report, current));
        Assert.EndsWith("\twait_ms_total=5.000\twait_p95_ms=2.000\twait_max_ms=3.000", Row(report, legacy));
        Assert.EndsWith("\twait_ms_total=unknown\twait_p95_ms=unknown\twait_max_ms=unknown", Row(report, absent));
        Assert.EndsWith("\twait_ms_total=5.000\twait_p95_ms=unknown\twait_max_ms=0.000", Row(report, partial));

        var filtered = fixture.Run("launches", "--by-site", "--class", "Current", "--last", "2");
        Assert.Contains("site=Example.Run\tgit=-\tlaunches=3", filtered);
        Assert.Equal(2, filtered.Count(line => line.StartsWith("attempt=", StringComparison.Ordinal)));
        Assert.Equal(Row(report, current), Row(filtered, current));
        Assert.Equal(Row(report, partial), Row(filtered, partial));
        Assert.EndsWith("\twait_ms_total=0.000\twait_max_ms=unknown", Row(fixture.Run("launches", "--last", "2"), "class=Mixed"));
    }

    [Fact]
    public void Launches_UnreadableLaneMakesAttemptWaitUnknownAndKeepsReadableDetail()
    {
        using var fixture = new AttemptFiles();
        var attempt = fixture.Write("current", 1, Summary(42, "0", "0", "0"),
            ClassLine("Readable", " wait_ms_total=0 wait_max_ms=0"));
        fixture.WriteLane("current", 1, "locked", out var lockedPath, Summary(43, "7", "2", "5"));
        using var holder = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<IOException>(() => File.ReadAllLines(lockedPath));

        var report = fixture.Run("launches");

        Assert.EndsWith("\twait_ms_total=0.000\twait_max_ms=0.000", Row(report, "class=Readable"));
        Assert.EndsWith("\twait_ms_total=unknown\twait_p95_ms=unknown\twait_max_ms=unknown", Row(report, attempt));
        Assert.Contains("attempts=1\tskipped=1", report);
    }

    [Fact]
    public void Launches_ReadableLaneWithoutSummaryMakesAttemptWaitUnknown()
    {
        using var fixture = new AttemptFiles();
        var attempt = fixture.Write("current", 1, Summary(42, "0", "0", "0"));
        Assert.EndsWith("\twait_ms_total=0.000\twait_p95_ms=0.000\twait_max_ms=0.000",
            Row(fixture.Run("launches"), attempt));
        fixture.WriteLane("current", 1, "class-only", out _,
            ClassLine("Readable", " wait_ms_total=7 wait_max_ms=5", pid: 43));

        var report = fixture.Run("launches");

        Assert.EndsWith("\twait_ms_total=7.000\twait_max_ms=5.000", Row(report, "class=Readable"));
        Assert.EndsWith("\twait_ms_total=unknown\twait_p95_ms=unknown\twait_max_ms=unknown", Row(report, attempt));
        Assert.Contains("attempts=1\tskipped=0", report);
    }

    [Fact]
    public void Cpu_ShowsKernelComponentAndPreservesTotalForNewAndLegacyClasses()
    {
        using var fixture = new AttemptFiles();
        fixture.Write("current", 2,
            CpuLine("Current", " child_kernel_ms=3.250"),
            CpuLine("Current", " child_kernel_ms=1.000", pid: 43),
            CpuLine("Mixed", " child_kernel_ms=1.000"),
            CpuLine("Zero", " child_kernel_ms=0"),
            CpuLine("Malformed", " child_kernel_ms=NaN"));
        fixture.Write("legacy", 1, CpuLine("Legacy"), CpuLine("Mixed"));
        var report = fixture.Run("cpu");

        Assert.EndsWith("\tchild_cpu_ms=20.000\tinproc_active_share_ms=4.000\tchild_kernel_ms=4.250", Row(report, "class=Current"));
        Assert.EndsWith("\tchild_cpu_ms=10.000\tinproc_active_share_ms=2.000\tchild_kernel_ms=unknown", Row(report, "class=Legacy"));
        Assert.EndsWith("\tchild_cpu_ms=20.000\tinproc_active_share_ms=4.000\tchild_kernel_ms=unknown", Row(report, "class=Mixed"));
        Assert.EndsWith("\tchild_kernel_ms=0.000", Row(report, "class=Zero"));
        Assert.EndsWith("\tchild_kernel_ms=unknown", Row(report, "class=Malformed"));
        Assert.Contains("attempts=2\tskipped=0", report);
    }

    [Fact]
    public void Cpu_DuplicateKernelFieldsMakeKernelUnknownAndKeepLegacyTotals()
    {
        using var fixture = new AttemptFiles();
        fixture.Write("current", 1,
            CpuLine("Mixed", " child_kernel_ms=3 child_kernel_ms=4"),
            CpuLine("Mixed", " child_kernel_ms=0", pid: 43));

        var report = fixture.Run("cpu");

        Assert.EndsWith("\tchild_cpu_ms=20.000\tinproc_active_share_ms=4.000\tchild_kernel_ms=unknown", Row(report, "class=Mixed"));
        Assert.Contains("attempts=1\tskipped=0", report);
    }

    [Fact(Skip = "Requires Windows launch-lock telemetry.", SkipUnless = nameof(IsWindows))]
    public async Task ContendedChild_ReportsTheEstablishedWaitForItsClass()
    {
        var attribution = LaunchLockTelemetry.Attribution;
        var className = Assert.IsType<string>(Xunit.TestContext.Current.TestClass?.TestClassName);
        var before = attribution.Snapshot().SingleOrDefault(row => row.Key == className);
        var processInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        processInfo.Environment.Clear();
        processInfo.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestingLock = false;
        var launcher = new Thread(() =>
        {
            try
            {
                using var child = new HandleListLaunchedProcess { StartInfo = processInfo };
                Assert.True(child.Start(windowObserver: _ => Volatile.Write(ref requestingLock, true)));
                try
                {
                    child.StandardInput.Close();
                    child.BeginOutputReadLine();
                    child.BeginErrorReadLine();
                    child.WaitForExitAsync().WaitAsync(HangTimeout).GetAwaiter().GetResult();
                    Assert.Equal(0, child.ExitCode);
                }
                finally
                {
                    if (!child.HasExited) child.Kill();
                }
            }
            catch (Exception error)
            {
                completed.SetException(error);
                return;
            }
            completed.SetResult();
        }) { IsBackground = true };

        long heldTicks = 0;
        lock (HandleListProcessLauncher.InheritanceLock)
        {
            launcher.Start();
            // The observer runs immediately before the monitor acquisition on this dedicated thread.
            var blocked = SpinWait.SpinUntil(() => completed.Task.IsCompleted ||
                (Volatile.Read(ref requestingLock) && (launcher.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0),
                HangTimeout) && !completed.Task.IsCompleted;
            if (blocked)
            {
                var blockedAt = Stopwatch.GetTimestamp();
                SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(blockedAt) >= TimeSpan.FromMilliseconds(300));
                heldTicks = Stopwatch.GetTimestamp() - blockedAt;
            }
        }
        await completed.Task.WaitAsync(HangTimeout);
        Assert.True(heldTicks > 0, "Launch thread did not block on the inheritance lock after the observer signaled.");

        var after = Assert.Single(attribution.Snapshot(), row => row.Key == className);
        Assert.Equal((before?.Launches ?? 0) + 1, after.Launches);
        var line = Assert.Single(LaunchLockTelemetry.FormatByClass([after], Environment.ProcessId));
        Assert.Contains($" class={LaunchLockTelemetry.FormatKey(className)} ", line, StringComparison.Ordinal);
        var previousTotal = before is null ? 0 : ReadWaitTotal(
            Assert.Single(LaunchLockTelemetry.FormatByClass([before], Environment.ProcessId)));
        var minimumMs = decimal.Floor(heldTicks * 1_000_000m / Stopwatch.Frequency) / 1000;
        Assert.True(ReadWaitTotal(line) - previousTotal >= minimumMs,
            $"Expected at least {minimumMs} ms of additional class wait. Receipt: {line}");
    }

    private static decimal ReadWaitTotal(string line)
    {
        const string key = "wait_ms_total=";
        var token = Assert.Single(line.Split(' '), field => field.StartsWith(key, StringComparison.Ordinal));
        return decimal.Parse(token.AsSpan(key.Length), CultureInfo.InvariantCulture);
    }

    private static string ClassLine(string name, string wait = "", int pid = 42) =>
        $"LAUNCH_LOCK_BY_CLASS pid={pid} class={name} launches=3 create_ms_total=1.000 by_entry=GitCli:1{wait}";

    private static string CpuLine(string name, string kernel = "", int pid = 42) =>
        $"LAUNCH_LOCK_CPU_BY_CLASS pid={pid} class={name} child_cpu_ms=10 inproc_cpu_ms_apportioned=2{kernel}";

    private static string Summary(int pid, string total, string p95, string max) =>
        $"LAUNCH_LOCK_SUMMARY pid={pid} launches=3 wait_ms_total={total} wait_p50_ms=0 wait_p95_ms={p95} wait_max_ms={max} " +
        "hold_ms_total=3 hold_p50_ms=1 hold_p95_ms=1 hold_max_ms=1 create_ms_total=1 by_entry=GitCli:1";

    private static string Row(string[] report, string key) =>
        Assert.Single(report, line => line.StartsWith(key + "\t", StringComparison.Ordinal));

    private sealed class AttemptFiles : IDisposable
    {
        private readonly string root = InfrastructureTestSupport.CreateTempDirectory();

        internal string Write(string goal, int day, params string[] lines) =>
            WriteLane(goal, day, "lane", out _, lines);

        internal string WriteLane(string goal, int day, string lane, out string path, params string[] lines)
        {
            var folder = Path.Combine(root, "acceptance-gate-attempts", goal);
            Directory.CreateDirectory(folder);
            var attempt = $"attempt-0-202612{day:D2}120000000-00000000000000000000000000000000";
            path = Path.Combine(folder, $"{attempt}.{lane}.launch-lock-summary.txt");
            File.WriteAllLines(path, lines);
            return "attempt=" + Path.Combine(goal, attempt);
        }

        internal string[] Run(string verb, params string[] flags)
        {
            string[] args = ["gate-stats", verb, .. flags];
            CliCommandHelp.ThrowIfInvalidFlags(args);
            using var output = new StringWriter();
            if (verb == "launches") CliGateStatsLaunchesCommand.Execute(args, root, output);
            else CliGateStatsCpuCommand.Execute(args, root, output);
            return output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
