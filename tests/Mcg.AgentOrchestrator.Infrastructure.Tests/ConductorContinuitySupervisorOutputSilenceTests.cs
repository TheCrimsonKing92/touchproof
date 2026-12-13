using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: scripted children, per-test clocks and private run event stores.
public sealed class ConductorContinuitySupervisorOutputSilenceTests
{
    private const string TickEnd = "TICK_END tick=1 activation=true";
    private const string DerivedDetail = "sampleCount=5 p90Seconds=720 floorSeconds=600 windowSeconds=1440 ";

    [Xunit.Fact]
    public void LongTickSpacingsChooseTwiceTheNearestRankP90()
    {
        var ticks = TickTimes(720, 840, 1800, 450);

        var window = ConductorActivationSilenceWindow.Derive(ticks, TimeSpan.FromMinutes(10));

        Assert.Equal(new ConductorActivationSilenceWindow(TimeSpan.FromHours(1), TimeSpan.FromMinutes(10),
            TimeSpan.FromMinutes(30), 4), window);
    }

    [Xunit.Fact]
    public void ShortTickSpacingsKeepTheConfiguredFloor()
    {
        var ticks = TickTimes(60, 70, 80, 90, 100, 110, 115, 120, 128, 191);
        var floor = TimeSpan.FromMinutes(10);

        var window = ConductorActivationSilenceWindow.Derive(ticks, floor);

        Assert.Equal(new ConductorActivationSilenceWindow(floor, floor, TimeSpan.FromSeconds(128), 10), window);
    }

    [Xunit.Theory]
    [Xunit.InlineData(0)]
    [Xunit.InlineData(1)]
    public void FewerThanTwoTicksReportTheFloorWithNoSamples(int tickCount)
    {
        var floor = TimeSpan.FromMinutes(10);

        var window = ConductorActivationSilenceWindow.Derive(TickTimes().Take(tickCount), floor);

        Assert.Equal(new ConductorActivationSilenceWindow(floor, floor, TimeSpan.Zero, 0), window);
    }

    [Xunit.Fact]
    public void OnlyTheLatestTwentyTicksContributeSpacings()
    {
        var ticks = TickTimes([.. Enumerable.Repeat(7200, 5), .. Enumerable.Repeat(60, 19)]);
        var floor = TimeSpan.FromMinutes(10);

        var window = ConductorActivationSilenceWindow.Derive(ticks.Reverse(), floor);

        Assert.Equal(new ConductorActivationSilenceWindow(floor, floor, TimeSpan.FromMinutes(1), 19), window);
    }

    [Xunit.Fact]
    public async Task LateInsertedOlderTickDoesNotDisplaceRecentTickHistory()
    {
        using var workspace = new FirstTickWorkspace();
        var recentTicks = TickTimes([.. Enumerable.Repeat(60, 9), 720, .. Enumerable.Repeat(60, 9)]);
        var lateTick = recentTicks[0].AddMinutes(-12).ToOffset(TimeSpan.FromHours(1));
        await workspace.SeedAsync(recentTicks.Append(lateTick));

        var (startedAt, events) = await RunFirstTickAsync(workspace, 60, []);

        var reverted = Assert.Single(events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(startedAt.AddMinutes(10), reverted.OccurredAt);
        Assert.Contains("sampleCount=19 p90Seconds=60 floorSeconds=600 windowSeconds=600 ",
            reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("reason=TickStall detail=lastHealthyTick=0 silence=600s ceiling=3600s first-tick result=expired expired-limit=silence",
            reverted.Detail, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public async Task FifteenMinuteFirstTickIsAdoptedWithDerivedWindow(bool periodicOutput)
    {
        using var workspace = new FirstTickWorkspace();
        await workspace.SeedAsync();
        (int, string)[] output = periodicOutput ? [(5, "progress"), (10, "progress"), (15, TickEnd)] : [(15, TickEnd)];

        var (startedAt, events) = await RunFirstTickAsync(workspace, 60, output);

        var adopted = Assert.Single(events, evt => evt.Operation == "activation" && evt.Status == "adopted");
        Assert.DoesNotContain(events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(startedAt.AddMinutes(15), adopted.OccurredAt);
        Assert.Contains(DerivedDetail, adopted.Detail, StringComparison.Ordinal);
        Assert.Contains("silence=1440s ceiling=3600s first-tick result=tick-completed", adopted.Detail,
            StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task FirstTickRevertsAtDerivedDeadlineMeasuredFromLastOutput()
    {
        using var workspace = new FirstTickWorkspace();
        await workspace.SeedAsync();

        var (startedAt, events) = await RunFirstTickAsync(workspace, 60, [(5, "progress")]);

        var reverted = Assert.Single(events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(startedAt.AddMinutes(5 + 24), reverted.OccurredAt);
        Assert.Contains(DerivedDetail, reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("reason=TickStall", reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("silence=1440s ceiling=3600s first-tick result=expired expired-limit=silence",
            reverted.Detail, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task FirstTickCeilingExpiresBeforeTheDerivedWindow()
    {
        using var workspace = new FirstTickWorkspace();
        await workspace.SeedAsync();

        var (startedAt, events) = await RunFirstTickAsync(workspace, 15,
            [(5, "progress"), (10, "progress"), (20, TickEnd)]);

        var reverted = Assert.Single(events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(startedAt.AddMinutes(15), reverted.OccurredAt);
        Assert.Contains(DerivedDetail, reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("reason=TickStall", reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("silence=1440s ceiling=900s first-tick result=expired expired-limit=ceiling",
            reverted.Detail, StringComparison.Ordinal);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task UnavailableTickStoreUsesTheFloorWithoutWritingTheStore(bool corrupt)
    {
        using var workspace = new FirstTickWorkspace();
        var token = TestContext.Current.CancellationToken;
        byte[] invalidContents = [1, 2, 3, 4];
        if (corrupt) await File.WriteAllBytesAsync(workspace.StorePath, invalidContents, token);

        var (startedAt, events) = await RunFirstTickAsync(workspace, 60, []);

        var reverted = Assert.Single(events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(startedAt.AddMinutes(10), reverted.OccurredAt);
        Assert.Contains("sampleCount=0 p90Seconds=0 floorSeconds=600 windowSeconds=600 ",
            reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("reason=TickStall", reverted.Detail, StringComparison.Ordinal);
        Assert.Contains("silence=600s ceiling=3600s first-tick result=expired expired-limit=silence",
            reverted.Detail, StringComparison.Ordinal);
        if (corrupt) Assert.Equal(invalidContents, await File.ReadAllBytesAsync(workspace.StorePath, token));
        else Assert.False(File.Exists(workspace.StorePath));
    }

    [Xunit.Fact]
    public async Task SilentAdoptedSuccessorIsRecordedAsOutputSilenceDumpedStoppedAndRelaunchedOnSameBuild()
    {
        var clock = new AdvancingClock();
        var events = new RecordingEvents();
        var actions = new List<string>();
        var delays = new List<TimeSpan>();
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0) return DeliberateExit(request, "max-duration");
            if (index == 1)
            {
                request.OnProcessStarted?.Invoke(4242);
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                request.OnStandardOutputLine("TICK_END tick=1 activation=true");
                var exit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    actions.Add("stop");
                    exit.TrySetResult(new(-1, 4242));
                });
                return exit.Task;
            }
            return DeliberateExit(request, "stop-file");
        });
        var supervisor = NewSupervisor(host, events, clock,
            (duration, _) =>
            {
                delays.Add(duration);
                clock.Advance(duration);
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                actions.Add("dump");
                return Task.FromResult(new ConductorDumpCaptureResult(true, "x.dmp", "captured"));
            },
            activationHealthyTicks: 1);

        var exitCode = await Run(supervisor);

        Assert.Equal(0, exitCode);
        Assert.Equal(TimeSpan.FromMinutes(10), Assert.Single(delays));
        Assert.Equal(new[] { "dump", "stop" }, actions);
        Assert.Equal(3, host.Requests.Count);
        Assert.Equal(new[] { "dotnet-test", "C:\\next\\Mcg.AgentOrchestrator.App.dll" },
            host.Requests[2].CommandPrefix);
        var stall = Assert.Single(events.Events.Where(e => e.Operation == "tick-stall" && e.Status == "detected"));
        Assert.Contains("trigger=output-silence", stall.Detail, StringComparison.Ordinal);
        Assert.Contains("outputSilenceBudgetMinutes=10", stall.Detail, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.Equal("output-silence", payload.RootElement.GetProperty("trigger").GetString());
        Assert.Equal(clock.StartedAt, payload.RootElement.GetProperty("lastLineAt").GetDateTimeOffset());
        Assert.Equal(10, payload.RootElement.GetProperty("outputSilenceBudgetMinutes").GetDouble());
    }

    [Xunit.Fact]
    public async Task NeverWritingPlainChildIsRecoveredAtSilenceBudget()
    {
        var clock = new AdvancingClock();
        var events = new RecordingEvents();
        var delays = new List<TimeSpan>();
        var stops = 0;
        var captures = 0;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index > 0) return DeliberateExit(request, "stop-file");
            request.OnProcessStarted?.Invoke(4242);
            var exit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() =>
            {
                stops++;
                exit.TrySetResult(new(-1, 4242));
            });
            return exit.Task;
        });
        var supervisor = NewSupervisor(host, events, clock,
            (duration, _) =>
            {
                delays.Add(duration);
                clock.Advance(duration);
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                captures++;
                return Task.FromResult(ConductorDumpCaptureResult.NotCaptured("test"));
            });

        Assert.Equal(0, await Run(supervisor));
        Assert.Equal(TimeSpan.FromMinutes(10), Assert.Single(delays));
        Assert.Equal(1, stops);
        Assert.Equal(1, captures);
        var stall = Assert.Single(events.Events.Where(e => e.Operation == "tick-stall" && e.Status == "detected"));
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.Equal(clock.StartedAt, payload.RootElement.GetProperty("lastLineAt").GetDateTimeOffset());
    }

    [Xunit.Fact]
    public async Task DrainingSuccessorWritingRelaunchDrainEveryFiveSecondsIsNeverStopped()
    {
        var clock = new AdvancingClock();
        var events = new RecordingEvents();
        var delays = new List<TimeSpan>();
        var stops = 0;
        var captures = 0;
        ConductorSupervisorProcessRequest? active = null;
        TaskCompletionSource<ConductorSupervisorProcessResult>? childExit = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0) return DeliberateExit(request, "max-duration");
            Assert.Equal(1, index);
            active = request;
            request.OnProcessStarted?.Invoke(4242);
            request.OnStandardOutputLine!("LOOP_START tick=0");
            request.OnStandardOutputLine("TICK_END tick=1 activation=true");
            childExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => stops++);
            return childExit.Task;
        });
        var elapsed = TimeSpan.Zero;
        var supervisor = NewSupervisor(host, events, clock,
            (duration, _) =>
            {
                delays.Add(duration);
                for (var i = 0; i < 120 && elapsed < TimeSpan.FromMinutes(30); i++)
                {
                    clock.Advance(TimeSpan.FromSeconds(5));
                    elapsed += TimeSpan.FromSeconds(5);
                    active!.OnStandardOutputLine!("LOOP_RELAUNCH_DRAIN tick=2 active=1 admitting=false");
                }
                if (elapsed >= TimeSpan.FromMinutes(30))
                {
                    ConductorContinuityExitArtifact.Write(active!.ExitArtifactPath,
                        new("stop-file", 2, 0, false));
                    childExit!.TrySetResult(new(0, 4242));
                }
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                captures++;
                return Task.FromResult(ConductorDumpCaptureResult.NotCaptured("unused"));
            },
            activationHealthyTicks: 1);

        Assert.Equal(0, await Run(supervisor));
        Assert.Equal(TimeSpan.FromMinutes(30), elapsed);
        Assert.Equal(0, stops);
        Assert.Equal(0, captures);
        Assert.DoesNotContain(events.Events, e => e.Operation == "tick-stall");
        Assert.All(delays, d => Assert.True(d <= TimeSpan.FromMinutes(10)));
    }

    [Xunit.Fact]
    public async Task IdleChildTickingEveryPollIntervalAtThreeHundredSecondsIsNeverStopped()
    {
        var clock = new AdvancingClock();
        var events = new RecordingEvents();
        var stops = 0;
        var captures = 0;
        var tick = 1;
        ConductorSupervisorProcessRequest? active = null;
        TaskCompletionSource<ConductorSupervisorProcessResult>? childExit = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            Assert.Equal(0, index);
            active = request;
            request.OnProcessStarted?.Invoke(4242);
            request.OnStandardOutputLine!("LOOP_START tick=0");
            request.OnStandardOutputLine("TICK_END tick=1 activation=true");
            childExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => stops++);
            return childExit.Task;
        });
        var supervisor = NewSupervisor(host, events, clock,
            (_, _) =>
            {
                clock.Advance(TimeSpan.FromMinutes(5));
                active!.OnStandardOutputLine!($"TICK_END tick={++tick} activation=true");
                if (tick == 13)
                {
                    ConductorContinuityExitArtifact.Write(active.ExitArtifactPath,
                        new("stop-file", tick, 0, false));
                    childExit!.TrySetResult(new(0, 4242));
                }
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                captures++;
                return Task.FromResult(ConductorDumpCaptureResult.NotCaptured("unused"));
            },
            activationHealthyTicks: 1, outputSilenceBudget:
                ConductorContinuitySupervisor.ResolveOutputSilenceBudget(null, 300));

        Assert.Equal(0, await supervisor.RunAsync(["conduct", "--loop", "--poll-seconds", "300"],
            "C:\\repo", ArtifactDirectory(), "default", "default")
            .WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, stops);
        Assert.Equal(0, captures);
        Assert.DoesNotContain(events.Events, e => e.Operation == "tick-stall");
    }

    [Xunit.Theory]
    [Xunit.InlineData(null, 15, 10)]
    [Xunit.InlineData("15", 15, 15)]
    [Xunit.InlineData(" 12 ", 15, 12)]
    [Xunit.InlineData("3", 15, 3)]
    [Xunit.InlineData("", 15, 10)]
    [Xunit.InlineData("  ", 15, 10)]
    [Xunit.InlineData("abc", 15, 10)]
    [Xunit.InlineData("2.5", 15, 10)]
    [Xunit.InlineData("0", 15, 10)]
    [Xunit.InlineData("-5", 15, 10)]
    [Xunit.InlineData(null, 120, 10)]
    [Xunit.InlineData(null, 300, 16)]
    public void BudgetUsesPositiveIntegerMinutesAndPollFloor(string? value, int pollSeconds,
        int expectedMinutes) =>
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes),
            ConductorContinuitySupervisor.ResolveOutputSilenceBudget(value, pollSeconds));

    private static IReadOnlyList<DateTimeOffset> TickTimes(params int[] spacings)
    {
        var ticks = new List<DateTimeOffset> { DateTimeOffset.UnixEpoch };
        foreach (var seconds in spacings)
            ticks.Add(ticks[^1].AddSeconds(seconds));
        return ticks;
    }

    private static async Task<(DateTimeOffset StartedAt, IReadOnlyList<RunEventAppend> Events)> RunFirstTickAsync(
        FirstTickWorkspace workspace, int budgetMinutes, (int Minute, string Line)[] output)
    {
        var clock = new AdvancingClock();
        var pendingOutput = new Queue<(int Minute, string Line)>(output);
        var events = new RecordingEvents();
        var childExit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ConductorSupervisorProcessRequest? candidate = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0) return DeliberateExit(request, "max-duration");

            request.OnStandardOutputLine!("LOOP_READY lock=acquired");
            request.OnStandardOutputLine("LOOP_START tick=0");
            if (index == 1)
            {
                candidate = request;
                token.Register(() => childExit.TrySetResult(new(-1, 101)));
                return childExit.Task;
            }

            Assert.Equal(2, index);
            Assert.Null(request.CommandPrefix);
            request.OnStandardOutputLine(TickEnd);
            return DeliberateExit(request, "stop-file");
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: clock, delay: (_, _) => Task.CompletedTask,
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"),
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test", activationHealthyTicks: 1,
            activationStallTimeout: TimeSpan.FromMinutes(10), tickStallBudget: TimeSpan.FromMinutes(budgetMinutes),
            activationDelay: (duration, _) =>
            {
                if (pendingOutput.TryPeek(out var next))
                {
                    var untilNextLine = clock.StartedAt.AddMinutes(next.Minute) - clock.GetUtcNow();
                    if (untilNextLine <= duration)
                    {
                        pendingOutput.Dequeue();
                        clock.Advance(untilNextLine);
                        candidate!.OnStandardOutputLine!(next.Line);
                        return Task.CompletedTask;
                    }
                }
                clock.Advance(duration);
                return Task.CompletedTask;
            },
            tickStallDelay: (_, _) =>
            {
                ConductorContinuityExitArtifact.Write(candidate!.ExitArtifactPath, new("stop-file", 1, 0, false));
                childExit.SetResult(new(0, 101));
                return Task.CompletedTask;
            });

        var token = TestContext.Current.CancellationToken;
        var exit = await supervisor.RunAsync(["conduct", "--loop", $"--expected-state-directory={workspace.Path}"],
            "C:\\repo", workspace.Path, "default", "default", cancellationToken: token).WaitAsync(token);
        Assert.Equal(0, exit);
        return (clock.StartedAt, events.Events);
    }

    private sealed class FirstTickWorkspace : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("mcg-first-tick-");
        internal string Path => _directory.FullName;
        internal string StorePath => System.IO.Path.Combine(Path, "run-events.db");

        internal async Task SeedAsync(IEnumerable<DateTimeOffset>? tickTimes = null)
        {
            var store = new SqliteRunEventStore(StorePath);
            var token = TestContext.Current.CancellationToken;
            foreach (var at in tickTimes ?? TickTimes(720, 720, 720, 720, 720))
                await store.AppendAsync(new(RunEventTypes.ConductorTick, null, "conduct:tick", "Active", "tick",
                    PayloadJson: null, OccurredAt: at), token);

            // Handoff journal rows share the event type. They must not contribute samples.
            await store.AppendAsync(new(RunEventTypes.ConductorTick, null, "LOOP_HANDOFF", "completed", "handoff",
                PayloadJson: null, OccurredAt: DateTimeOffset.UnixEpoch.AddHours(4)), token);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private static ConductorContinuitySupervisor NewSupervisor(
        ScriptedHost host, RecordingEvents events, AdvancingClock clock,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<int?, string, CancellationToken, Task<ConductorDumpCaptureResult>> capture,
        int activationHealthyTicks = 3, TimeSpan? outputSilenceBudget = null) =>
        new(host, events, timeProvider: clock, delay: (_, _) => Task.CompletedTask,
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"),
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)], stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test",
            activationHealthyTicks: activationHealthyTicks,
            activationDelay: (_, _) => throw new InvalidOperationException("Already healthy"),
            tickStallBudget: ConductorContinuitySupervisor.ResolveTickStallBudget(null),
            tickStallDelay: delay, dumpCapture: new ScriptedDump(capture),
            outputSilenceBudget: outputSilenceBudget ?? TimeSpan.FromMinutes(10));

    private static Task<int> Run(ConductorContinuitySupervisor supervisor) =>
        supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);

    private static Task<ConductorSupervisorProcessResult> DeliberateExit(
        ConductorSupervisorProcessRequest request, string reason)
    {
        ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
            reason == "max-duration" ? new(reason, 1, 1, true) : new(reason, 1, 0, false));
        return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
    }

    private static ConductorPreparedSuccessor Prepared() =>
        new("C:\\next", "C:\\next\\Mcg.AgentOrchestrator.App.dll", "head-next", "head-next",
            "LOOP_START selfCheck=true");

    private static string ArtifactDirectory() =>
        Path.Combine(Path.GetTempPath(), $"mcg-output-silence-{Guid.NewGuid():N}");

    private sealed class AdvancingClock : TimeProvider
    {
        internal DateTimeOffset StartedAt { get; } = new(2026, 9, 26, 6, 0, 0, TimeSpan.Zero);
        private DateTimeOffset _now;
        internal AdvancingClock() => _now = StartedAt;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class ScriptedDump(
        Func<int?, string, CancellationToken, Task<ConductorDumpCaptureResult>> capture)
        : IConductorDiagnosticDumpCapture
    {
        public Task<ConductorDumpCaptureResult> CaptureAsync(int? pid, string outputDirectory,
            CancellationToken cancellationToken) => capture(pid, outputDirectory, cancellationToken);
    }

    private sealed class ScriptedHost(
        Func<ConductorSupervisorProcessRequest, int, CancellationToken,
            Task<ConductorSupervisorProcessResult>> step) : IConductorSupervisorProcessHost
    {
        public List<ConductorSupervisorProcessRequest> Requests { get; } = [];
        public Task<ConductorSupervisorProcessResult> RunAsync(ConductorSupervisorProcessRequest request,
            CancellationToken cancellationToken)
        {
            var index = Requests.Count;
            Requests.Add(request);
            return step(request, index, cancellationToken);
        }
    }

    private sealed class RecordingEvents : IRunEventStore
    {
        public List<RunEventAppend> Events { get; } = [];
        public Task<RunEventRecord> AppendAsync(RunEventAppend evt, CancellationToken cancellationToken = default)
        {
            Events.Add(evt);
            return Task.FromResult(new RunEventRecord(Events.Count, evt.EventId ?? Guid.NewGuid().ToString("N"),
                evt.OccurredAt ?? DateTimeOffset.MinValue, evt.EventType, evt.GoalId, evt.Operation,
                evt.Status, evt.Detail, evt.PayloadJson));
        }
        public Task<IReadOnlyList<RunEventRecord>> ReadSinceAsync(long afterSequence = 0,
            string? goalId = null, int maxCount = 500, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RunEventRecord>>([]);
    }
}
