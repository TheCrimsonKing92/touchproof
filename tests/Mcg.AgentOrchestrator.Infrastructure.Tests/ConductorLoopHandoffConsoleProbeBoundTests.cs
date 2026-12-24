using System.ComponentModel;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: instance-owned probes, barriers, and launch output directories.
public sealed class ConductorLoopHandoffConsoleProbeBoundTests
{
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(5);
    private static readonly WindowsConsoleObservation FreshObservation = new(true, false, true);

    [Fact]
    public async Task Read_BlockedWorker_TimesOutAndKeepsSlotUntilWorkerExits()
    {
        var entered = new TaskCompletionSource<(Thread Worker, bool IsThreadPoolThread)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitRequested = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expireWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ProbeClock(TimeSpan.FromMilliseconds(25));
        var reads = 0;
        var probe = new BoundedWindowsConsoleStateProbe(() =>
        {
            if (Interlocked.Increment(ref reads) != 1)
                return FreshObservation;

            var worker = Thread.CurrentThread;
            entered.SetResult((worker, worker.IsThreadPoolThread));
            release.Task.GetAwaiter().GetResult();
            return new(false, true, false);
        }, clock, (completion, remaining) =>
        {
            if (!waitRequested.TrySetResult(remaining))
                return WaitForConsoleReadCompletion(completion);

            expireWait.Task.GetAwaiter().GetResult();
            return false;
        });

        Thread? caller = null;
        var first = Task.Run(() =>
        {
            caller = Thread.CurrentThread;
            return probe.Read();
        });
        Task<WindowsConsoleObservation>? second = null;
        try
        {
            var (worker, _) = await Observe(entered.Task, "The first console read did not enter.");
            Assert.NotSame(caller, worker);
            Assert.True(worker.IsBackground);
            var remaining = await Observe(waitRequested.Task, "The caller did not request a bounded wait.");
            Assert.Equal(TimeSpan.FromMilliseconds(75), remaining);

            clock.AdvanceTo(TimeSpan.FromMilliseconds(100));
            expireWait.SetResult();
            Assert.Equal(default, await Observe(first, "The first probe did not return at the deadline."));

            second = Task.Run(probe.Read);
            Assert.Equal(default, await Observe(second, "The busy probe did not return while the worker was blocked."));
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally
        {
            release.TrySetResult();
            expireWait.TrySetResult();
            await Observe(first, "The first probe did not finish after release.");
            if (second is not null)
                await Observe(second, "The second probe did not finish after release.");
            JoinWorker(entered.Task);
        }

        Assert.Equal(FreshObservation, probe.Read());
        Assert.Equal(2, Volatile.Read(ref reads));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void Read_CompletedWithinDeadline_PreservesAllValues(bool window, bool attached, bool visible)
    {
        var observation = new WindowsConsoleObservation(window, attached, visible);
        var probe = new BoundedWindowsConsoleStateProbe(() => observation, new ProbeClock(),
            static (completion, _) => WaitForConsoleReadCompletion(completion));

        Assert.Equal(observation, probe.Read());
    }

    [Fact]
    public void Read_CompletedAtDeadline_DiscardsLateObservation()
    {
        var clock = new ProbeClock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCompletion = false;
        var probe = new BoundedWindowsConsoleStateProbe(() =>
        {
            release.Task.GetAwaiter().GetResult();
            return FreshObservation;
        }, clock, (completion, _) =>
        {
            clock.AdvanceTo(TimeSpan.FromMilliseconds(100));
            release.SetResult();
            Assert.True(completion.Wait(CleanupAllowance), "The wait did not observe the late read complete.");
            observedCompletion = true;
            return true;
        });

        try
        {
            Assert.Equal(default, probe.Read());
            Assert.True(observedCompletion, "The wait did not observe the late read complete.");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public void Read_ThrowingDelegate_FallsBackAndAllowsAnotherProbe()
    {
        Thread? failedWorker = null;
        var reads = 0;
        var probe = new BoundedWindowsConsoleStateProbe(() =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                failedWorker = Thread.CurrentThread;
                throw new InvalidOperationException("Injected console read failure.");
            }

            return FreshObservation;
        }, new ProbeClock(), static (completion, _) => WaitForConsoleReadCompletion(completion));

        Assert.Equal(default, probe.Read());
        Assert.NotNull(failedWorker);
        Assert.True(failedWorker.Join(CleanupAllowance), "The throwing console worker did not exit.");
        Assert.Equal(FreshObservation, probe.Read());
        Assert.Equal(2, Volatile.Read(ref reads));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Theory(Skip = "Requires Windows output handles.", SkipUnless = nameof(IsWindows))]
    [InlineData(true, "incumbentConsole=absent incumbentConsoleAttached=false incumbentConsoleVisible=false")]
    [InlineData(false, "incumbentConsole=present incumbentConsoleAttached=false incumbentConsoleVisible=true")]
    public async Task LaunchDetachedWindows_BlockedRead_ReachesProcessCreationAndRecordsSpawn(
        bool blockIncumbent, string expectedIncumbent)
    {
        var entered = new TaskCompletionSource<(Thread Worker, bool IsThreadPoolThread)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expireWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var creationAttempts = 0;
        var suppressionAcquired = false;

        WindowsConsoleObservation ReadConsole()
        {
            var read = Interlocked.Increment(ref reads);
            if (read == (blockIncumbent ? 1 : 2))
            {
                var worker = Thread.CurrentThread;
                entered.SetResult((worker, worker.IsThreadPoolThread));
                release.Task.GetAwaiter().GetResult();
            }

            return FreshObservation;
        }

        var probe = blockIncumbent
            ? new BoundedWindowsConsoleStateProbe(ReadConsole)
            : new BoundedWindowsConsoleStateProbe(ReadConsole, new ProbeClock(), (completion, _) =>
            {
                if (!suppressionAcquired)
                    return WaitForConsoleReadCompletion(completion);

                expireWait.Task.GetAwaiter().GetResult();
                return false;
            });

        ProcessTreeGuiSuppression.ConsoleSpawnScope AcquireSuppression()
        {
            if (blockIncumbent)
                Observe(entered.Task, "The incumbent console read did not enter.").GetAwaiter().GetResult();

            suppressionAcquired = true;
            return new(childConsolePolicyApplied: false, onDispose: () => { });
        }

        var root = Directory.CreateTempSubdirectory("mcg-handoff-console-");
        var request = new ConductLoopLaunchRequest("console-probe", [],
            Path.Combine(root.FullName, "stdout.log"), Path.Combine(root.FullName, "stderr.log"), root.FullName, 0);
        var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var launch = Task.Run(() => Assert.Throws<Win32Exception>(() => ConductorLoopHandoff.LaunchDetachedWindows(
            request, [command], acquireConsoleSuppression: AcquireSuppression,
            createProcess: (_, _) =>
            {
                Interlocked.Increment(ref creationAttempts);
                return new(false, IntPtr.Zero, IntPtr.Zero, 0, 2);
            }, consoleStateProbe: probe)));

        try
        {
            var (_, isThreadPoolThread) = await Observe(entered.Task, "The selected launch console read did not enter.");
            Assert.False(isThreadPoolThread);
            expireWait.SetResult();

            var failure = await Observe(launch, "The launch did not reach process creation with the read blocked.");
            Assert.Equal(2, failure.NativeErrorCode);
            Assert.Equal(1, Volatile.Read(ref creationAttempts));
            Assert.Equal(blockIncumbent ? 1 : 2, Volatile.Read(ref reads));

            var events = File.ReadAllLines(Path.Combine(root.FullName, ConductEventLogWriter.CurrentFileName));
            var spawn = Assert.Single(events, line => line.Contains("\"eventKind\":\"loop-handoff-spawn\"", StringComparison.Ordinal));
            using var entry = JsonDocument.Parse(spawn);
            Assert.Equal($"spawnPath=windows-createprocess {expectedIncumbent} " +
                "spawnConsoleAttached=false spawnConsoleVisible=false suppression=existing-console-preserved launch=console-probe",
                entry.RootElement.GetProperty("detail").GetString());
        }
        finally
        {
            release.TrySetResult();
            expireWait.TrySetResult();
            try
            {
                await Observe(launch, "The launch did not finish after its console read was released.");
                JoinWorker(entered.Task);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        }
    }

    private static bool WaitForConsoleReadCompletion(ManualResetEventSlim completion)
    {
        Assert.True(completion.Wait(CleanupAllowance), "The console read never signalled completion.");
        return true;
    }

    private static void JoinWorker(Task<(Thread Worker, bool IsThreadPoolThread)> entered)
    {
        if (entered.IsCompletedSuccessfully && !entered.Result.IsThreadPoolThread)
            Assert.True(entered.Result.Worker.Join(CleanupAllowance), "The blocked console worker did not exit after release.");
    }

    private static async Task<T> Observe<T>(Task<T> signal, string timeoutMessage)
    {
        try
        {
            return await signal.WaitAsync(CleanupAllowance);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException(timeoutMessage, error);
        }
    }

    private sealed class ProbeClock(TimeSpan startupElapsed = default) : TimeProvider
    {
        private long _timestamp = startupElapsed.Ticks;
        private int _started;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() =>
            Interlocked.Exchange(ref _started, 1) == 0 ? 0 : Volatile.Read(ref _timestamp);

        internal void AdvanceTo(TimeSpan elapsed) => Interlocked.Exchange(ref _timestamp, elapsed.Ticks);
    }
}
