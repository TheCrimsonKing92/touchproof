using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceLaneTimeoutStackCaptureTests
{
    private const string ProbeProject = "Mcg.AgentOrchestrator.RealProcessShardProbe";
    private static readonly string[] ProbeFiles = [ProbeProject + ".dll", ProbeProject + ".deps.json", ProbeProject + ".runtimeconfig.json"];
    private const string ProbeMethod = "NamedMutexWaitProbeTests.BlocksOnHelperHeldMutex";
    private static readonly TimeSpan LaneBudget = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failsafe = TimeSpan.FromMinutes(2);
    private static string PowerShell => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task TimedOutLaneNamesTestBlockedOnHelperHeldMutex()
    {
        using var stackTool = UseStackTool();
        using var fixture = new BlockedLane();
        await fixture.HoldMutexAsync();
        var run = fixture.Start();
        await fixture.TriggerTimeoutAsync();
        var result = await run.WaitAsync(Failsafe);

        Assert.True(result.TimedOut);
        var capture = Assert.IsType<AcceptanceLaneTimeoutStacks>(result.TimeoutStackCapture);
        Assert.Null(capture.UnavailableReason);
        var process = Assert.Single(capture.Processes);
        Assert.NotEqual(fixture.HelperPid, process.ProcessId);
        Assert.Equal(result.ChildProcessId, process.ProcessId);
        Assert.Equal("captured", process.Status);
        var thread = Assert.Single(process.Threads!, thread => thread.TestMethod == ProbeMethod);
        Assert.Contains(thread.Frames, IsWaitFrame);
        Assert.True(process.ManagedThreadCount >= process.TestThreadCount && process.TestThreadCount >= 1);
        Assert.Equal(process.Threads!.Count, process.DisplayedThreadCount);
        Assert.NotNull(process.StackPath);
        Assert.StartsWith(fixture.AttemptDirectory + Path.DirectorySeparatorChar, process.StackPath, StringComparison.OrdinalIgnoreCase);
        var stack = await File.ReadAllTextAsync(process.StackPath);
        Assert.Contains(ProbeMethod, stack);
        Assert.Contains(stack.Split('\n'), IsWaitFrame);

        var output = AcceptanceCommandResultSummary.BuildTimeoutOutput(result);
        Assert.Contains(ProbeMethod, output);
        Assert.Contains("System.Threading.WaitHandle", output);
        var receipt = new List<string>();
        GateLaneReceiptLedger.Record(fixture.AttemptDirectory, "stack-probe", "stack-probe",
            new AcceptanceCheckResult("stack-probe", false, -1, output) { TimeoutStackCapture = capture },
            LaneBudget + capture.Elapsed, DateTimeOffset.UtcNow, (_, row) => receipt.Add(row));
        using var json = JsonDocument.Parse(Assert.Single(receipt));
        Assert.Equal(JsonSerializer.Serialize(capture), json.RootElement.GetProperty("timeout_stacks").GetRawText());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task MissingStackToolRecordsReasonAndKeepsTimeoutVerdict()
    {
        using var baselineFixture = new BlockedLane();
        await baselineFixture.HoldMutexAsync();
        var baselineRun = baselineFixture.Start(suppressCapture: true);
        await baselineFixture.TriggerTimeoutAsync();
        var baseline = await baselineRun.WaitAsync(Failsafe);

        using var fixture = new BlockedLane();
        using var inputs = AcceptanceLaneTimeoutStackCapture.PushInputsForTests(new(
            ResolveStack: () => { fixture.ElapsedClock.Advance(TimeSpan.FromSeconds(12)); return null; },
            ResolveDump: () => null));
        await fixture.HoldMutexAsync();
        var run = fixture.Start();
        await fixture.TriggerTimeoutAsync();
        var result = await run.WaitAsync(Failsafe);

        Assert.Equal("tool-missing", result.TimeoutStackCapture?.UnavailableReason);
        Assert.Equal(TimeSpan.FromSeconds(12), result.TimeoutStackCapture!.Elapsed);
        Assert.Contains("tool-missing", AcceptanceCommandResultSummary.BuildTimeoutOutput(result));
        Assert.True(baseline.TimedOut);
        Assert.Equal(baseline.TimedOut, result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal(baseline.ExitCode, result.ExitCode);
        Assert.Equal(LaneBudget, result.Elapsed);
        Assert.Equal(baseline.Elapsed, result.Elapsed);
        Assert.Equal(baseline.Timeout, result.Timeout);
        Assert.Equal(AcceptanceCommandResultSummary.BuildTimeoutSummary(baseline), AcceptanceCommandResultSummary.BuildTimeoutSummary(result));
        var check = new GoalAcceptanceVerifier.AcceptanceManifestCheck { Name = "mutex probe" };
        Assert.Equal(AcceptanceCommandResultSummary.BuildTimeoutFailureName(check, baseline),
            AcceptanceCommandResultSummary.BuildTimeoutFailureName(check, result));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task OverrunningCaptureIsAbandonedAtDeadline()
    {
        using var fixture = new BlockedLane();
        using var toolReady = new EventWaitHandle(false, EventResetMode.ManualReset, fixture.Name + "-tool-ready");
        using var toolRelease = new EventWaitHandle(false, EventResetMode.ManualReset, fixture.Name + "-tool-release");
        var tool = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineClock = new OwnerConsoleTestClock();
        var scheduled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        deadlineClock.TimerChanged = due => scheduled.TrySetResult(due);
        using var inputs = AcceptanceLaneTimeoutStackCapture.PushInputsForTests(new(
            ResolveStack: () => PowerShell, ResolveDump: () => null, Clock: deadlineClock,
            ToolStarted: process => tool.TrySetResult(process.AttachProcess()),
            StackArguments: _ => ScriptArguments($$"""
                $ready = [Threading.EventWaitHandle]::OpenExisting('{{fixture.Name}}-tool-ready')
                $release = [Threading.EventWaitHandle]::OpenExisting('{{fixture.Name}}-tool-release')
                [void]$ready.Set()
                [void]$release.WaitOne()
                """)));
        await fixture.HoldMutexAsync();
        var wall = Stopwatch.StartNew();
        var run = fixture.Start();
        try
        {
            await fixture.TriggerTimeoutAsync();
            using var child = await tool.Task.WaitAsync(Failsafe);
            await AwaitEvent(toolReady);
            var deadline = await scheduled.Task.WaitAsync(Failsafe);
            Assert.Equal(TimeSpan.FromSeconds(30), deadline);
            var finalTick = TimeSpan.FromTicks(1);
            deadlineClock.Advance(deadline - finalTick);
            Assert.False(run.IsCompleted);
            Assert.False(child.HasExited);
            fixture.ElapsedClock.Advance(deadline);
            deadlineClock.Advance(finalTick);
            // The operator asked for a wall-time backstop in addition to the controlled deadline.
            await Task.WhenAll(run, child.WaitForExitAsync())
                .WaitAsync(LaneBudget + deadline + TimeSpan.FromSeconds(5) - wall.Elapsed);
            var result = await run;
            Assert.Equal("deadline-expired", result.TimeoutStackCapture?.UnavailableReason);
            Assert.Equal(deadline, result.TimeoutStackCapture!.Elapsed);
            Assert.True(result.TimedOut);
            Assert.Equal(-1, result.ExitCode);
            Assert.Equal(LaneBudget, result.Elapsed);
            Assert.True(child.HasExited);
        }
        finally { toolRelease.Set(); }
    }

    private static bool IsWaitFrame(string frame) =>
        frame.Contains("System.Threading.WaitHandle.SignalAndWait", StringComparison.Ordinal);

    private static Task AwaitEvent(EventWaitHandle signal) =>
        AssemblyTempRedirectTests.WaitForSignalAsync(signal, TestContext.Current.CancellationToken);

    private static string[] ScriptArguments(string script) =>
        ["-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; " + script];

    private static IDisposable? UseStackTool()
    {
        if (DotnetDiagnosticTool.ResolveStack() is not null) return null;

        var tool = Path.Combine(AppContext.BaseDirectory, "timeout-stack-tool", "dotnet-stack.dll");
        Assert.True(File.Exists(tool), $"Missing bundled dotnet-stack tool {tool}");
        var dotnet = ResolveDotnetHostPath();
        return AcceptanceLaneTimeoutStackCapture.PushInputsForTests(new(
            ResolveStack: () => dotnet,
            StackArguments: pid => [tool, .. DotnetDiagnosticTool.StackReportArguments(pid)]));
    }

    private static string FindProbeAssembly()
    {
        var anchor = typeof(AcceptanceLaneTimeoutStackCaptureTests);
        var closure = Path.GetDirectoryName(anchor.Assembly.Location)!;
        if (HasProbe(closure)) return Path.Combine(closure, ProbeFiles[0]);

        var directory = FixtureProbeLocator.FindDirectory(anchor, ProbeProject, ProbeFiles);
        if (directory is not null) return Path.Combine(directory, ProbeFiles[0]);

        var configuration = anchor.Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var localOutput = Path.Combine(FindRepositoryRoot(), "tests", "Mcg.AgentOrchestrator.Infrastructure.Tests",
            "Fixtures", "RealProcessShardProbe", "bin", configuration, "net10.0");
        if (HasProbe(localOutput)) return Path.Combine(localOutput, ProbeFiles[0]);

        var tried = FixtureProbeLocator.TriedPaths(anchor, ProbeProject, ProbeFiles);
        throw new FileNotFoundException($"Missing MTP fixture {ProbeProject}. Checked: {string.Join(", ", [closure, .. tried, localOutput])}");

        static bool HasProbe(string path) => ProbeFiles.All(file => File.Exists(Path.Combine(path, file)));
    }

    private sealed class BlockedLane : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mcg-timeout-stack-");
        private readonly OwnedProcessGroup _helperJob = OwnedProcessGroup.CreateContained();
        private readonly CancellationTokenSource _cancel = new();
        private readonly CancellationTokenSource _timeout = new();
        private readonly EventWaitHandle _helperReady;
        private readonly EventWaitHandle _helperRelease;
        private readonly EventWaitHandle _waiting;
        private HandleListLaunchedProcess? _helper;

        internal string Name { get; } = "mcg-stack-" + Guid.NewGuid().ToString("N");
        internal ManualRemoteLaneClock ElapsedClock { get; } = new();
        internal string AttemptDirectory => Path.Combine(_root.FullName, "attempt");
        internal int? HelperPid => _helper?.Id;

        internal BlockedLane()
        {
            _helperReady = new(false, EventResetMode.ManualReset, Name + "-owner-ready");
            _helperRelease = new(false, EventResetMode.ManualReset, Name + "-owner-release");
            _waiting = new(false, EventResetMode.ManualReset, Name + "-waiting");
        }

        internal Task HoldMutexAsync()
        {
            var info = new ProcessStartInfo(PowerShell) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in ScriptArguments($$"""
                $mutex = [Threading.Mutex]::new($true, '{{Name}}')
                $ready = [Threading.EventWaitHandle]::OpenExisting('{{Name}}-owner-ready')
                $release = [Threading.EventWaitHandle]::OpenExisting('{{Name}}-owner-release')
                [void]$ready.Set()
                [void]$release.WaitOne()
                $mutex.ReleaseMutex()
                """)) info.ArgumentList.Add(arg);
            _helper = _helperJob.StartRedirectedDirect(info, true);
            return AwaitEvent(_helperReady);
        }

        internal Task<GoalAcceptanceVerifier.CommandResult> Start(bool suppressCapture = false)
        {
            var probe = FindProbeAssembly();
            return AcceptanceCheckProcessInvoker.RunAsync(
                [ResolveDotnetHostPath(), probe, "--filter-class", "NamedMutexWaitProbeTests"], _root.FullName, LaneBudget, false,
                _cancel.Token, _timeout.Token, null,
                new AcceptanceProcessRequest
                {
                    AttemptResultsPrefix = AttemptDirectory,
                    CaptureTestHostStacks = true,
                    ChildEnvironmentOverrides = new Dictionary<string, string?> { ["MCG_STACK_PROBE_MUTEX"] = Name },
                    ElapsedClock = ElapsedClock,
                    KeepCaptureFiles = false,
                    ResolveBareCommand = true,
                    SuppressDiagnosticCaptures = suppressCapture
                });
        }

        internal async Task TriggerTimeoutAsync()
        {
            await AwaitEvent(_waiting);
            ElapsedClock.Advance(LaneBudget);
            await _timeout.CancelAsync();
        }

        public void Dispose()
        {
            _helperRelease.Set();
            _cancel.Cancel();
            _helperJob.Kill();
            _helper?.Dispose();
            _waiting.Dispose();
            _helperRelease.Dispose();
            _helperReady.Dispose();
            _timeout.Dispose();
            _cancel.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
