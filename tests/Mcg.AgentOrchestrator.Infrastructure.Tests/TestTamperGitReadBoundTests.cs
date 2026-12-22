using System.Text;
using Xunit;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class TestTamperGitReadBoundTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";
    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";
    private const string SourcePath = "tests/BoundTests.cs";
    private const string OtherPath = "tests/Other Tests.cs";
    private const string Source = """
        class BoundTests
        {
            [Fact]
            public void Removed()
            {
                VerifyRemoved();
            }
            private void VerifyRemoved()
            {
                Assert.NotNull(new object());
            }
        }
        """;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);
    private static readonly string[] Commands =
    [
        "git diff --unified=0 main...HEAD",
        "git merge-base main HEAD",
        $"git diff --unified=0 {Revision} HEAD",
        $@"git grep --full-name -l -z -F -I -e VerifyRemoved -e \u -e \U {Revision} -- :(icase,glob)**/*.cs",
        $"git show --no-color {EmptyTree} {EmptyTree} {Revision}:{SourcePath} {EmptyTree} \"{Revision}:{OtherPath}\" {EmptyTree} --",
    ];

    [Fact]
    public async Task HungGitGrepFailsWithinBoundNamingCommandElapsedAndLimit()
    {
        var fault = await ExpireHungReadAsync(callToHang: 3);

        Assert.Equal(
            $"test tamper git read timed out: elapsed=120.0s; limit=120.0s; command={Commands[3]}",
            fault.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task HungGitCallFailsNamingItsOwnCommand(int callToHang)
    {
        var fault = await ExpireHungReadAsync(callToHang);

        Assert.EndsWith($"command={Commands[callToHang]}", fault.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PromptGitCallsKeepBaselineVerdicts(bool baseSourcesAvailable)
    {
        var limits = new List<TimeSpan>();
        var result = await RunCheckAsync((args, _, limit, _) =>
        {
            limits.Add(limit);
            return Task.FromResult(Respond(args, baseSourcesAvailable));
        }, new GitReadClock());

        Assert.Equal(baseSourcesAvailable, result.Passed);
        Assert.Equal(baseSourcesAvailable ? 0 : 1, result.ExitCode);
        Assert.True(result.Advisory);
        Assert.Equal(baseSourcesAvailable
            ? "no test degradation detected; 1 helper credit(s)"
            : "1 test degradation signal(s)", result.ResultSummary);
        Assert.Equal(baseSourcesAvailable
            ? $"helper-credit: {SourcePath}::BoundTests.VerifyRemoved() (assertions credited: 1; declared tests: {SourcePath}::BoundTests.Removed())"
            : $"diff-wide net -1 assertion(s) removed (per-file: {SourcePath}: assertions -1/+0, tests -0/+0)", result.OutputTail);
        Assert.Equal(baseSourcesAvailable ? 5 : 4, limits.Count);
        Assert.All(limits, limit => Assert.Equal(TimeSpan.FromMinutes(2), limit));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(30, 2)]
    public async Task LimitIsCapOrShorterEngineDefault(int defaultMinutes, int expectedMinutes)
    {
        var runnerFault = new TimeoutException("runner capture timed out");
        var clock = new GitReadClock();
        var fault = await Assert.ThrowsAsync<TimeoutException>(() => RunCheckAsync((_, _, limit, _) =>
        {
            Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), limit);
            clock.Advance(TimeSpan.FromSeconds(7));
            throw runnerFault;
        }, clock, defaultMinutes: defaultMinutes));

        Assert.Same(runnerFault, fault.InnerException);
        Assert.Equal(FormattableString.Invariant(
            $"test tamper git read timed out: elapsed=7.0s; limit={TimeSpan.FromMinutes(expectedMinutes).TotalSeconds:F1}s; command={Commands[0]}"),
            fault.Message);
    }

    [Fact]
    public async Task RunnerTimeoutResultAtTheLimitIsAnApparatusFault()
    {
        var clock = new GitReadClock();
        var fault = await Assert.ThrowsAsync<TimeoutException>(() => RunCheckAsync((_, _, limit, _) =>
        {
            // The runner's timeout wins the race with the wrapper's timer callback.
            clock.AdvanceTimestamp(limit);
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(-1, "", TimedOut: true));
        }, clock));

        Assert.Equal(
            $"test tamper git read timed out: elapsed=120.0s; limit=120.0s; command={Commands[0]}",
            fault.Message);
    }

    [Fact]
    public async Task GitDiffCompletingAfterLimitBeforeTimerDeliveryIsAnApparatusFault()
    {
        var clock = new GitReadClock();
        var fault = await Assert.ThrowsAsync<TimeoutException>(() => RunCheckAsync((_, _, limit, _) =>
        {
            // Advance elapsed time without firing the deadline callback.
            clock.AdvanceTimestamp(limit + TimeSpan.FromSeconds(1));
            return Task.FromResult(new GoalAcceptanceVerifier.CommandResult(2, ""));
        }, clock));

        Assert.Equal(
            $"test tamper git read timed out: elapsed=121.0s; limit=120.0s; command={Commands[0]}",
            fault.Message);
    }

    [Fact]
    public async Task CallerCancellationRemainsCancellation()
    {
        using var caller = new CancellationTokenSource();
        var entered = NewSignal<CancellationToken>();
        var stopped = NewSignal<bool>();
        var pending = NewSignal<GoalAcceptanceVerifier.CommandResult>();
        var check = RunCheckAsync((_, _, _, token) =>
        {
            entered.SetResult(token);
            return pending.Task;
        }, new GitReadClock(), caller.Token);

        var runnerToken = await AwaitSignalAsync(entered.Task, "runner entering the first Git diff");
        using var registration = runnerToken.Register(() => stopped.TrySetResult(true));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AwaitSignalAsync(check, "tamper check observing caller cancellation"));
        await AwaitSignalAsync(stopped.Task, "runner receiving caller cancellation");
        Assert.False(pending.Task.IsCompleted);
    }

    [Fact]
    public async Task DeadlineIncludesSynchronousRunnerLaunch()
    {
        var clock = new GitReadClock();
        var entered = NewSignal<bool>();
        var release = NewSignal<bool>();
        var check = Task.Run(() => RunCheckAsync((args, _, _, _) =>
        {
            entered.SetResult(true);
            AwaitSignalAsync(release.Task, "release of the blocked Git runner launch").GetAwaiter().GetResult();
            return Task.FromResult(Respond(args));
        }, clock));

        try
        {
            await AwaitSignalAsync(entered.Task, "runner starting its synchronous launch");
            clock.Advance(TimeSpan.FromMinutes(2));

            var fault = await Assert.ThrowsAsync<TimeoutException>(
                () => AwaitSignalAsync(check, "wrapper independently timing out the blocked launch"));
            Assert.EndsWith($"command={Commands[0]}", fault.Message, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult(true);
        }
    }

    private static async Task<TimeoutException> ExpireHungReadAsync(int callToHang)
    {
        var clock = new GitReadClock();
        var entered = NewSignal<(TimeSpan Limit, CancellationToken Token)>();
        var stopped = NewSignal<bool>();
        var pending = NewSignal<GoalAcceptanceVerifier.CommandResult>();
        var nextCall = 0;
        var check = RunCheckAsync((args, _, limit, token) =>
        {
            if (nextCall++ != callToHang)
            {
                // Four prior reads can consume a whole cap without reducing the next read's budget.
                clock.Advance(TimeSpan.FromSeconds(30));
                return Task.FromResult(Respond(args));
            }

            entered.SetResult((limit, token));
            return pending.Task;
        }, clock);

        var (limit, runnerToken) = await AwaitSignalAsync(entered.Task, $"runner entering {Commands[callToHang]}");
        using var registration = runnerToken.Register(() => stopped.TrySetResult(true));
        Assert.Equal(TimeSpan.FromMinutes(2), limit);
        clock.Advance(limit - TimeSpan.FromTicks(1));
        Assert.False(check.IsCompleted);
        clock.Advance(TimeSpan.FromTicks(1));

        var fault = await Assert.ThrowsAsync<TimeoutException>(
            () => AwaitSignalAsync(check, $"wrapper timing out {Commands[callToHang]}"));
        await AwaitSignalAsync(stopped.Task, $"runner receiving cancellation for {Commands[callToHang]}");
        Assert.False(pending.Task.IsCompleted);
        Assert.Equal(callToHang + 1, nextCall);
        return fault;
    }

    private static Task<AcceptanceCheckResult> RunCheckAsync(
        Func<string[], string, TimeSpan, CancellationToken, Task<GoalAcceptanceVerifier.CommandResult>> runner,
        TimeProvider clock,
        CancellationToken cancellationToken = default,
        int defaultMinutes = 30) =>
        TestTamperAnalysis.RunTestTamperCheckAsync(runner,
            new AcceptanceGateEngineSettings { Timeouts = new() { DefaultMinutes = defaultMinutes } },
            "worktree", "main", ["BoundTests.Removed"], cancellationToken, clock);

    private static GoalAcceptanceVerifier.CommandResult Respond(string[] args, bool baseSourcesAvailable = true)
    {
        var source = Source.ReplaceLineEndings("\n") + "\n";
        var removed = source.Split('\n').Skip(2).Take(9);
        var diff = $"diff --git a/{SourcePath} b/{SourcePath}\n--- a/{SourcePath}\n+++ b/{SourcePath}\n@@ -3,9 +2,0 @@\n" +
            string.Join('\n', removed.Select(line => "-" + line));
        const string TreeHeader = $"tree {EmptyTree}\n\n";
        const string Separator = "\n" + TreeHeader;

        return args switch
        {
            ["git", "diff", "--unified=0", "main...HEAD"] => Capture(diff),
            ["git", "merge-base", "main", "HEAD"] => Capture(Revision + "\n"),
            ["git", "diff", "--unified=0", Revision, "HEAD"] => Capture(diff),
            ["git", "grep", .., Revision, "--", ":(icase,glob)**/*.cs"] => baseSourcesAvailable
                ? Capture($"{Revision}:{SourcePath}\0{Revision}:{OtherPath}\0")
                : new GoalAcceptanceVerifier.CommandResult(2, ""),
            ["git", "show", "--no-color", ..] => Capture(
                TreeHeader + Separator + source + Separator + "// VerifyRemoved\n" + Separator),
            _ => throw new InvalidOperationException($"Unexpected fixture command {string.Join(' ', args)}")
        };
    }

    private static GoalAcceptanceVerifier.CommandResult Capture(string output) =>
        new(0, output, StdoutBytes: Encoding.UTF8.GetByteCount(output)) { StandardOutput = output };

    private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<T> AwaitSignalAsync<T>(Task<T> task, string signal)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        try
        {
            return await task.WaitAsync(guard.Token);
        }
        catch (OperationCanceledException) when (guard.IsCancellationRequested && !task.IsCompleted)
        {
            throw new InvalidOperationException($"Hang guard expired waiting for {signal}");
        }
    }

    private sealed class GitReadClock : TimeProvider
    {
        private readonly ManualStewardTimeProvider _timers = new();
        private long _elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timers.CreateTimer(callback, state, dueTime, period);

        internal void AdvanceTimestamp(TimeSpan by) => Interlocked.Add(ref _elapsedTicks, by.Ticks);

        internal void Advance(TimeSpan by)
        {
            AdvanceTimestamp(by);
            _timers.Advance(by);
        }
    }
}
