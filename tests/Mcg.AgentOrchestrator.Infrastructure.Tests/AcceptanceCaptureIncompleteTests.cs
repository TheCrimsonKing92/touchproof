using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using CaptureLimitResult = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.CaptureLimitResult;

public sealed class AcceptanceCaptureIncompleteTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds,
        Skip = "Uses the Windows command shell to inherit stdout.", SkipUnless = nameof(IsWindows))]
    public async Task RunAsync_descendant_holding_stdout_returns_capture_incomplete_with_real_exit_code()
    {
        var root = Directory.CreateTempSubdirectory("mcg-acceptance-incomplete-").FullName;
        var identityPath = Path.Combine(root, "descendant.identity");
        const string command = @".\capture-parent.cmd";
        const string descendantOutput = "descendant-stdout";
        using var cancellation = new CancellationTokenSource();
        var releaseStdout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? stdoutPath = null;
        string? stderrPath = null;
        try
        {
            const string powershell = @"""%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -NonInteractive -Command";
            const string publishIdentity =
                "$identity = '{0} {1}' -f $PID, [Diagnostics.Process]::GetCurrentProcess().StartTime.ToUniversalTime().Ticks; " +
                "[IO.File]::WriteAllText('descendant.identity.tmp', $identity); " +
                "[IO.File]::Move('descendant.identity.tmp', 'descendant.identity')";
            const string waitForIdentity =
                "$timer = [Diagnostics.Stopwatch]::StartNew(); " +
                "while (![IO.File]::Exists('descendant.identity') -and $timer.Elapsed.TotalSeconds -lt 15) { Start-Sleep -Milliseconds 50 }; " +
                "if (![IO.File]::Exists('descendant.identity')) { [Console]::Error.WriteLine('Capture fixture descendant did not publish its identity.'); exit 1 }";

            File.WriteAllLines(Path.Combine(root, command),
            [
                "@echo off",
                $"start \"\" /b {powershell} \"$ErrorActionPreference = 'Stop'; [Console]::Out.Write('{descendantOutput}'); " +
                    $"[Console]::Out.Flush(); {publishIdentity}; Start-Sleep -Seconds 90\"",
                "if errorlevel 1 exit /b 1",
                // Keep the root alive until its descendant has written stdout and published its identity.
                $"{powershell} \"{waitForIdentity}\"",
                "if errorlevel 1 exit /b 1",
                "exit /b 7"
            ]);

            var run = AcceptanceCheckProcessInvoker.RunAsync(
                [command], root, TestHangGuard.HangSafetyBound,
                forceUtf8ConsoleOutput: false, cancellationToken: cancellation.Token,
                timeoutSignal: default, registrationIdentityReader: null,
                request: new AcceptanceProcessRequest
                {
                    CaptureObserver = (stdout, stderr, _) => (stdoutPath, stderrPath) = (stdout, stderr)
                },
                // Job termination closes the inherited pipe. Keep completion pending after that cleanup.
                interceptStdoutDrainForTests: async drain =>
                {
                    var descendantReady = File.Exists(identityPath);
                    var capture = await drain;
                    if (descendantReady)
                    {
                        await releaseStdout.Task;
                    }
                    return capture;
                });
            await TestHangGuard.CompletesWithinAsync(
                run, GoalAcceptanceVerifier.CaptureDrainTimeout * 2 + TimeSpan.FromSeconds(5),
                "RunAsync returning after the root exits while its descendant holds stdout");
            var result = await run;

            Assert.True(File.Exists(identityPath),
                $"The descendant must publish its process identity. Exit code: {result.ExitCode}. Stderr: {result.Stderr}");
            Assert.True(result.CaptureIncomplete);
            Assert.False(result.TimedOut);
            Assert.Equal(7, result.ExitCode);
            Assert.Equal(command, result.CommandLine);
            Assert.NotNull(stdoutPath);
            Assert.NotNull(stderrPath);
            Assert.Equal(stdoutPath, result.StdoutPath);
            Assert.Equal(stderrPath, result.StderrPath);
            Assert.NotEqual(stdoutPath, stderrPath);
            Assert.Equal(descendantOutput, result.StandardOutput);
            Assert.Equal(descendantOutput, File.ReadAllText(stdoutPath));
            Assert.True(File.Exists(stderrPath));
        }
        finally
        {
            cancellation.Cancel();
            releaseStdout.TrySetResult();
            try
            {
                StopDescendant(identityPath);
            }
            finally
            {
                DeleteCaptures(stdoutPath, stderrPath);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task CompleteCaptureDrains_never_finishing_drain_reports_incomplete_and_one_diagnostic_line()
    {
        var root = Directory.CreateTempSubdirectory("mcg-acceptance-stuck-drain-").FullName;
        try
        {
            var stdoutPath = Path.Combine(root, "partial.stdout");
            byte[] partialOutput = [11, 21, 31, 41];
            File.WriteAllBytes(stdoutPath, partialOutput);
            var stderrPath = Path.Combine(root, "completed.stderr");
            var stderrResult = new CaptureLimitResult(stderrPath, 9, LimitReached: true);
            var pending = new TaskCompletionSource<CaptureLimitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancellation = new CancellationTokenSource();
            using var stdoutSource = new MemoryStream();
            using var stderrSource = new MemoryStream();
            using var diagnostics = new StringWriter();
            var killCalls = 0;

            var result = await GoalAcceptanceVerifierCaptureCustody.CompleteCaptureDrainsAsync(
                [pending.Task, Task.FromResult(stderrResult)], cancellation, [stdoutSource, stderrSource],
                "probe\r\nargument", [stdoutPath, stderrPath],
                killProcessTree: () =>
                {
                    Assert.True(cancellation.IsCancellationRequested);
                    Assert.True(stdoutSource.CanRead);
                    killCalls++;
                },
                drainTimeout: TimeSpan.FromMilliseconds(200), diagnostics);

            Assert.True(result.CaptureIncomplete);
            Assert.Collection(result.Results,
                stdout => Assert.Equal(new CaptureLimitResult(
                    stdoutPath, partialOutput.Length, LimitReached: false, Incomplete: true), stdout),
                stderr => Assert.Equal(stderrResult, stderr));
            Assert.Equal(1, killCalls);
            Assert.False(stdoutSource.CanRead);
            Assert.False(stderrSource.CanRead);
            using var lines = new StringReader(diagnostics.ToString());
            var line = lines.ReadLine();
            Assert.NotNull(line);
            Assert.StartsWith("ACCEPTANCE_CAPTURE_DRAIN_INCOMPLETE ", line);
            Assert.Contains("command=probe\\nargument", line);
            Assert.Contains(stdoutPath, line);
            Assert.DoesNotContain(stderrPath, line);
            Assert.Null(lines.ReadLine());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task RunAsync_normal_drains_report_capture_complete_and_unchanged_output()
    {
        var root = Directory.CreateTempSubdirectory("mcg-acceptance-complete-").FullName;
        const string stdout = "acceptance-runner-out";
        const string stderr = "acceptance-runner-err";
        GoalAcceptanceVerifier.CommandResult? result = null;
        try
        {
            result = await AcceptanceProcessRunner.RunProcessForTestsAsync(
                ["powershell", "-NoProfile", "-NonInteractive", "-Command",
                    $"[Console]::Out.Write('{stdout}'); [Console]::Error.Write('{stderr}'); exit 0"],
                root, TestHangGuard.HangSafetyBound, keepCaptureFiles: true);

            Assert.False(result.CaptureIncomplete);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(stdout, result.StandardOutput);
            Assert.Equal(stderr, result.Stderr);
            Assert.Equal(stdout + stderr, result.Output);
            Assert.NotNull(result.StdoutPath);
            Assert.NotNull(result.StderrPath);
            Assert.NotEqual(result.StdoutPath, result.StderrPath);
            Assert.Equal(stdout, File.ReadAllText(result.StdoutPath));
            Assert.Equal(stderr, File.ReadAllText(result.StderrPath));
        }
        finally
        {
            DeleteCaptures(result?.StdoutPath, result?.StderrPath);
            Directory.Delete(root, recursive: true);
        }
    }

    private static void StopDescendant(string identityPath)
    {
        if (!File.Exists(identityPath))
        {
            return;
        }

        var identity = File.ReadAllText(identityPath).Split(' ');
        var pid = int.Parse(identity[0], CultureInfo.InvariantCulture);
        var startTicks = long.Parse(identity[1], CultureInfo.InvariantCulture);
        var recordedIdentity = new ConductorSupervisorProcessIdentity(pid, new DateTimeOffset(startTicks, TimeSpan.Zero));
        TestOwnedProcessStop.StopTreeIfSame(recordedIdentity);
        Assert.True(SpinWait.SpinUntil(
            () => TestOwnedProcessStop.TryIdentify(pid) != recordedIdentity, TestHangGuard.Bound),
            $"Capture fixture descendant {pid} did not exit.");
    }

    private static void DeleteCaptures(string? stdoutPath, string? stderrPath)
    {
        if (stdoutPath is not null) File.Delete(stdoutPath);
        if (stderrPath is not null) File.Delete(stderrPath);
    }
}
