using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection("ProcessSpawningProcessLocal")]
[Trait("Isolation", "ProcessSpawningProcessLocal")]
public sealed class AcceptanceLaneStallTreeSnapshotPoolStarvationTests(ITestOutputHelper output)
{
    private const int RootPid = 1;
    private static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CleanupFailsafe = TimeSpan.FromSeconds(30);

    [Fact]
    public void Blocked_reader_returns_deadline_while_pool_is_saturated()
    {
        var deadline = TimeSpan.FromSeconds(1);
        var readerEntered = new TaskCompletionSource();
        var releaseReader = new TaskCompletionSource();
        var readerDeparted = new TaskCompletionSource();
        var inputs = new AcceptanceLaneStallTreeSnapshot.Inputs(
            Walk: WalkRoot,
            Read: _ =>
            {
                readerEntered.TrySetResult();
                try { releaseReader.Task.GetAwaiter().GetResult(); }
                finally { readerDeparted.TrySetResult(); }
                return new(1, 0, []);
            },
            Delay: (_, _) => Task.CompletedTask,
            Deadline: deadline);

        UnderSaturation(() =>
        {
            try
            {
                var snapshot = Capture(inputs, deadline);
                Assert.True(readerEntered.Task.IsCompleted, "Reader did not enter before the capture deadline");
                Assert.Equal("deadline", snapshot.Unavailable);
            }
            finally
            {
                releaseReader.SetResult();
                if (readerEntered.Task.IsCompleted)
                    Assert.True(readerDeparted.Task.Wait(CleanupFailsafe), "Blocked reader did not depart after release");
            }
        });
    }

    [Fact]
    public void Nonblocking_reader_returns_both_samples_while_pool_is_saturated()
    {
        var deadline = TimeSpan.FromSeconds(5);
        var readingThreads = new List<(int Id, bool IsThreadPoolThread, bool IsBackground, string? Name)>();
        var inputs = new AcceptanceLaneStallTreeSnapshot.Inputs(
            Walk: WalkRoot,
            Read: _ =>
            {
                var thread = Thread.CurrentThread;
                readingThreads.Add((thread.ManagedThreadId, thread.IsThreadPoolThread, thread.IsBackground, thread.Name));
                return new(readingThreads.Count, 0, []);
            },
            Interval: TimeSpan.FromMilliseconds(50),
            Deadline: deadline);

        UnderSaturation(() =>
        {
            var snapshot = Capture(inputs, deadline);

            Assert.Null(snapshot.Unavailable);
            var process = Assert.Single(snapshot.Processes);
            Assert.Equal(RootPid, process.Pid);
            Assert.Equal(1d, process.CpuSecondsFirst);
            Assert.Equal(2d, process.CpuSecondsSecond);
            var inspection = Assert.Single(readingThreads.Distinct());
            Assert.False(inspection.IsThreadPoolThread);
            Assert.True(inspection.IsBackground);
            Assert.False(string.IsNullOrWhiteSpace(inspection.Name));
        });
    }

    private static IReadOnlyList<ProcessInspectionRecord> WalkRoot(int pid) =>
        [new(pid, 0, "root", null, DateTimeOffset.UnixEpoch, null, ProcessInspectionStatus.Available)];

    private static void UnderSaturation(Action check) =>
        RunOnBackgroundThread(() => BoundedThreadPoolSaturationApparatus.RunWithBoundedSaturatedThreadPool(evidence =>
        {
            Assert.Equal(0, evidence.AvailableWorkersAfterBarrier);
            check();
            ThreadPool.GetAvailableThreads(out var availableAfter, out _);
            Assert.Equal(0, availableAfter);
        }), TimeSpan.FromMinutes(2), "Saturation driver did not finish and restore the pool");

    private AcceptanceLaneStallTreeSnapshot Capture(AcceptanceLaneStallTreeSnapshot.Inputs inputs, TimeSpan deadline)
    {
        AcceptanceLaneStallTreeSnapshot? snapshot = null;
        var elapsed = TimeSpan.Zero;
        RunOnBackgroundThread(() =>
        {
            using var scope = AcceptanceLaneStallTreeSnapshot.PushInputsForTests(inputs);
            var timer = Stopwatch.StartNew();
            snapshot = AcceptanceLaneStallTreeSnapshot.CaptureAsync(RootPid).GetAwaiter().GetResult();
            elapsed = timer.Elapsed;
        }, deadline + CaptureGrace, "Capture did not return within its deadline plus five seconds");
        output.WriteLine($"Capture completed in {elapsed.TotalMilliseconds:F0} ms during saturation.");
        return snapshot!;
    }

    private static void RunOnBackgroundThread(Action action, TimeSpan failsafe, string missingEvent)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(failsafe), missingEvent);
        failure?.Throw();
    }
}
