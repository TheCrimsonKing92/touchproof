using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection("IsolatedProcessSpawning")]
public sealed class LaunchLockWaitTimingTests
{
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumContention = TimeSpan.FromMilliseconds(300);

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows launch-lock telemetry.", SkipUnless = nameof(IsWindows))]
    public Task HandleList_Contended_SeparatesWaitFromHold() =>
        AssertContendedTimingAsync(LaunchHandleListAsync, LaunchLockEntryPoint.Start);

    [Fact(Skip = "Requires Windows launch-lock telemetry.", SkipUnless = nameof(IsWindows))]
    public Task OwnedPipe_Contended_SeparatesWaitFromHold() =>
        AssertContendedTimingAsync(LaunchOwnedPipeAsync, LaunchLockEntryPoint.AcquireSuppressedChildSpawn);

    [Fact(Skip = "Requires Windows launch-lock telemetry.", SkipUnless = nameof(IsWindows))]
    public async Task HandleList_WithoutRedirection_RecordsZeroWait()
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var child = new HandleListLaunchedProcess { StartInfo = ExitCommand(redirected: false) };
        Assert.True(child.Start());
        await AssertHandleListExitAsync(child);

        Assert.Equal(0, capture.Snapshot().WaitTicksTotal);
        Assert.Equal(0, Assert.Single(capture.Samples).WaitTicks);
    }

    [Fact(Skip = "Requires Windows launch-lock telemetry.", SkipUnless = nameof(IsWindows))]
    public async Task HandleList_Uncontended_WaitDoesNotExceedHoldPlusCreate()
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var child = new HandleListLaunchedProcess { StartInfo = ExitCommand(redirected: true) };
        // The monitor is reentrant. Holding it here guarantees immediate acquisition by Start.
        lock (HandleListProcessLauncher.InheritanceLock)
        {
            Assert.True(child.Start());
        }
        await AssertHandleListExitAsync(child);

        var sample = Assert.Single(capture.Samples);
        Assert.True(sample.WaitTicks <= sample.HoldTicks + sample.CreateTicks);
    }

    private static async Task AssertContendedTimingAsync(
        Func<Action, Task<long>> launch, LaunchLockEntryPoint entry)
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        var completed = new TaskCompletionSource<(long StartedAt, long FinishedAt)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var requestingLock = false;
        var launcher = new Thread(() =>
        {
            try
            {
                var startedAt = Stopwatch.GetTimestamp();
                var finishedAt = launch(() => Volatile.Write(ref requestingLock, true)).GetAwaiter().GetResult();
                completed.SetResult((startedAt, finishedAt));
            }
            catch (Exception error)
            {
                completed.SetException(error);
            }
        }) { IsBackground = true };

        long blockedAt = 0;
        long releasingAt = 0;
        bool blocked;
        lock (HandleListProcessLauncher.InheritanceLock)
        {
            launcher.Start();
            // The observer signals without blocking. Its next blocking operation is entering this monitor.
            blocked = SpinWait.SpinUntil(() => completed.Task.IsCompleted ||
                (Volatile.Read(ref requestingLock) && (launcher.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0),
                HangTimeout) && !completed.Task.IsCompleted;
            if (blocked)
            {
                blockedAt = Stopwatch.GetTimestamp();
                // Keep the monitor held for a measurable interval after the launcher blocks.
                SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(blockedAt) >= MinimumContention);
                releasingAt = Stopwatch.GetTimestamp();
            }
        }

        var (startedAt, finishedAt) = await completed.Task.WaitAsync(HangTimeout);
        Assert.True(blocked, "Launch thread did not block on the inheritance lock after the observer signaled.");
        var snapshot = capture.Snapshot();
        Assert.Equal(1, snapshot.Launches);
        Assert.Equal(1, snapshot.ByEntry[(int)entry]);
        Assert.Single(capture.Samples);
        var establishedWait = releasingAt - blockedAt;
        Assert.True(snapshot.WaitTicksTotal >= establishedWait,
            $"Recorded wait was {snapshot.WaitTicksTotal} ticks during at least {establishedWait} blocked ticks.");
        Assert.InRange(snapshot.HoldTicksTotal, snapshot.CreateTicksTotal, finishedAt - releasingAt);
        Assert.True(snapshot.WaitTicksTotal + snapshot.HoldTicksTotal <= finishedAt - startedAt,
            "Recorded wait plus hold exceeded elapsed launch time.");
    }

    private static async Task<long> LaunchHandleListAsync(Action beforeLock)
    {
        using var child = new HandleListLaunchedProcess { StartInfo = ExitCommand(redirected: true) };
        Assert.True(child.Start(windowObserver: _ => beforeLock()));
        var finishedAt = Stopwatch.GetTimestamp();
        await AssertHandleListExitAsync(child);
        return finishedAt;
    }

    private static async Task AssertHandleListExitAsync(HandleListLaunchedProcess child)
    {
        try
        {
            if (child.StartInfo.RedirectStandardInput)
            {
                child.StandardInput.Close();
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
            }
            Assert.True(child.WaitForExit(HangTimeout), "Handle-list child did not exit.");
            await child.WaitForExitAsync().WaitAsync(HangTimeout);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }

    private static async Task<long> LaunchOwnedPipeAsync(Action beforeLock)
    {
        using var child = OwnedProcessGroup.StartSuspendedContainedRedirected(ExitCommand(redirected: true), beforeLock);
        var finishedAt = Stopwatch.GetTimestamp();
        // Cache the process handle while the child is suspended so ExitCode can read it after exit.
        Assert.False(child.Process.SafeHandle.IsInvalid);
        child.StandardInput.Close();
        var drains = Task.WhenAll(child.StandardOutput.ReadToEndAsync(), child.StandardError.ReadToEndAsync());
        child.Resume();
        Assert.True(child.Process.WaitForExit((int)HangTimeout.TotalMilliseconds), "Owned pipe child did not exit.");
        await drains.WaitAsync(HangTimeout);
        Assert.Equal(0, child.Process.ExitCode);
        return finishedAt;
    }

    private static ProcessStartInfo ExitCommand(bool redirected)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirected,
            RedirectStandardOutput = redirected,
            RedirectStandardError = redirected
        };
        info.Environment.Clear();
        info.Environment["SystemRoot"] = Path.GetDirectoryName(Environment.SystemDirectory)!;
        return info;
    }
}
