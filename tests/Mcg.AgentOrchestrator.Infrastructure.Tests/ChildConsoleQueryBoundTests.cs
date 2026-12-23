using System.Diagnostics;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: instance-owned queries and barriers.
public sealed class ChildConsoleQueryBoundTests(ITestOutputHelper output)
{
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Query_BlockedDelegate_FallsBackWithoutStartingAnotherProbe(bool blockWindow, bool controlDeadline)
    {
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitRequested = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expireWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windowCalls = 0;
        var attachmentCalls = 0;

        void Block()
        {
            entered.SetResult(Thread.CurrentThread);
            release.Task.GetAwaiter().GetResult();
        }

        bool QueryWindow()
        {
            var invocation = Interlocked.Increment(ref windowCalls);
            if (blockWindow && invocation == 1)
                Block();
            return invocation > 1;
        }

        bool QueryAttachment()
        {
            var invocation = Interlocked.Increment(ref attachmentCalls);
            if (!blockWindow && invocation == 1)
                Block();
            return true;
        }

        bool WaitForProbe(ManualResetEventSlim completed, TimeSpan remaining)
        {
            if (!waitRequested.TrySetResult(remaining))
            {
                Assert.True(completed.Wait(CleanupAllowance), "The follow-up console query probe never signalled completion.");
                return true;
            }

            expireWait.Task.GetAwaiter().GetResult();
            return false;
        }

        var query = controlDeadline
            ? new BoundedConsoleQuery(QueryWindow, QueryAttachment, new ProbeClock(TimeSpan.FromMilliseconds(25)), WaitForProbe)
            : new BoundedConsoleQuery(QueryWindow, QueryAttachment);

        (ConsoleAnswer Answer, TimeSpan Elapsed) MeasureQuery()
        {
            var started = Stopwatch.GetTimestamp();
            var answer = query.Query(includeAttachment: true);
            return (answer, Stopwatch.GetElapsedTime(started));
        }

        Thread? caller = null;
        var first = Task.Run(() =>
        {
            caller = Thread.CurrentThread;
            return MeasureQuery();
        });
        Task<(ConsoleAnswer Answer, TimeSpan Elapsed)>? second = null;
        try
        {
            var worker = await ObserveEvent(entered.Task, "The blocked console delegate did not enter.");
            Assert.NotSame(caller, worker);
            Assert.True(worker.IsBackground);

            if (controlDeadline)
            {
                var remaining = await ObserveEvent(waitRequested.Task, "The caller did not request a bounded wait.");
                Assert.Equal(TimeSpan.FromMilliseconds(75), remaining);
                expireWait.SetResult();
            }

            var timedOut = await ObserveReturn(first, "The blocked console query did not return.");
            Assert.Equal(new ConsoleAnswer(false, false), timedOut);

            second = Task.Run(MeasureQuery);
            var busy = await ObserveReturn(second, "The second console query did not return with the first still outstanding.");
            Assert.Equal(new ConsoleAnswer(false, false), busy);
            Assert.Equal(1, Volatile.Read(ref windowCalls));
            Assert.Equal(blockWindow ? 0 : 1, Volatile.Read(ref attachmentCalls));
        }
        finally
        {
            release.TrySetResult();
            expireWait.TrySetResult();
            await ObserveEvent(first, "The first console-query caller did not finish after release.");
            if (second is not null)
                await ObserveEvent(second, "The second console-query caller did not finish after release.");

            if (entered.Task.IsCompletedSuccessfully)
            {
                var worker = await entered.Task;
                if (worker != caller)
                    Assert.True(worker.Join(CleanupAllowance), "Console-query worker did not exit after release.");
            }
        }

        if (controlDeadline)
        {
            Assert.Equal(new ConsoleAnswer(true, false), query.Query(includeAttachment: true));
            Assert.Equal(2, Volatile.Read(ref windowCalls));
            Assert.Equal(1, Volatile.Read(ref attachmentCalls));
        }
    }

    private async Task<ConsoleAnswer> ObserveReturn(Task<(ConsoleAnswer Answer, TimeSpan Elapsed)> call, string timeoutMessage)
    {
        var (answer, elapsed) = await ObserveEvent(call, timeoutMessage);
        output.WriteLine($"Console query returned in {elapsed.TotalMilliseconds:F1} ms.");
        return answer;
    }

    private static async Task<T> ObserveEvent<T>(Task<T> signal, string timeoutMessage)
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

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public void Query_FastDelegates_PreserveLaunchSelection(bool hasWindow, bool attached, bool includeAttachment)
    {
        var attachmentCalls = 0;
        var query = CreateQueryWithFrozenClock(() => hasWindow, () =>
        {
            Interlocked.Increment(ref attachmentCalls);
            return attached;
        });

        var answer = query.Query(includeAttachment);

        var shouldQueryAttachment = includeAttachment && !hasWindow;
        Assert.Equal(new ConsoleAnswer(hasWindow, shouldQueryAttachment && attached), answer);
        Assert.Equal(shouldQueryAttachment ? 1 : 0, Volatile.Read(ref attachmentCalls));
        var experiment = includeAttachment ? ChildConsoleExperiment.InheritWindowlessConsole : ChildConsoleExperiment.Off;
        var expected = ChildConsoleLaunchPolicy.Select(experiment, hasWindow, () => attached);
        var actual = ChildConsoleLaunchPolicy.Select(experiment, answer.HasWindow, () => answer.Attached);
        Assert.Equal(expected.ChildCreationFlags, actual.ChildCreationFlags);
        Assert.Equal(expected.ChildCreateNoWindow, actual.ChildCreateNoWindow);
    }

    [Fact]
    public void Query_DelegateThrows_FallsBackAndAllowsAnotherProbe()
    {
        Thread? failedWorker = null;
        var calls = 0;
        var query = CreateQueryWithFrozenClock(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                failedWorker = Thread.CurrentThread;
                throw new InvalidOperationException("Injected console query failure.");
            }
            return true;
        }, () => false);

        Assert.Equal(new ConsoleAnswer(false, false), query.Query(includeAttachment: true));
        Assert.NotNull(failedWorker);
        Assert.True(failedWorker.Join(CleanupAllowance), "Console-query worker did not exit after the delegate threw.");
        Assert.Equal(new ConsoleAnswer(true, false), query.Query(includeAttachment: true));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    private static BoundedConsoleQuery CreateQueryWithFrozenClock(Func<bool> hasWindow, Func<bool> attached) =>
        new(hasWindow, attached, new ProbeClock(TimeSpan.Zero), static (completion, _) =>
        {
            Assert.True(completion.Wait(CleanupAllowance), "The console query probe never signalled completion.");
            return true;
        });

    private sealed class ProbeClock(TimeSpan startupElapsed) : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        // The caller reads the start timestamp before launching the worker.
        public override long GetTimestamp() => Interlocked.Exchange(ref _timestamp, startupElapsed.Ticks);
    }
}
