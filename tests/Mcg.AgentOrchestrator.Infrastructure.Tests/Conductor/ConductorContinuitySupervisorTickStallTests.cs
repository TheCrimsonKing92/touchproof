using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: scripted process host, per-scenario clocks and unique exit artifact directories.
public sealed class ConductorContinuitySupervisorTickStallTests
{
    private const string DrainLine = "LOOP_RELAUNCH_DRAIN tick=4 goal=g active=1 admitting=false";
    private const string LiveGateDrainLine = DrainLine + " liveGates=1 admittedGates=1";

    [Xunit.Fact]
    public async Task FirstTickOutputPastSilenceWindowIsAdopted()
    {
        var clock = new FirstTickClock([
            (1, "first tick progress"),
            (2, "first tick progress"),
            (3, "first tick progress"),
            (4, "ACTIVATION_ADMISSION_HEALTH tick=0 census=ok waiting=0 occupied=0 live=0 evidenceHeld=0 preparing=0"),
            (5, "TICK_END tick=1 activation=true")
        ]);
        var events = await RunFirstTick(clock, TimeSpan.FromMinutes(10));

        var adopted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "adopted");
        Assert.DoesNotContain(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        AssertActivationDetail(adopted, "ACTIVATION_ADOPTED", null,
            "healthyTicks=1 silence=120s ceiling=600s first-tick result=tick-completed expired-limit=none");
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task SilentFirstTickPastSilenceWindowRevertsWithTickStall(bool emitWhitespace)
    {
        var clock = new FirstTickClock(emitWhitespace ? [(1, " \t ")] : []);
        var events = await RunFirstTick(clock, TimeSpan.FromMinutes(10));

        var reverted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(2), reverted.OccurredAt);
        AssertActivationDetail(reverted, "ACTIVATION_REVERTED", "TickStall",
            "lastHealthyTick=0 silence=120s ceiling=600s first-tick result=expired expired-limit=silence");
        Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "restored");
    }

    [Xunit.Fact]
    public async Task DrainOnlyFirstTickRevertsAtOriginalSilenceDeadline()
    {
        const string drain = "LOOP_RELAUNCH_DRAIN tick=1 liveGates=1";
        var clock = new FirstTickClock([(0, drain), (1, drain)]);
        var events = await RunFirstTick(clock, TimeSpan.FromMinutes(10));

        var reverted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(2), reverted.OccurredAt);
        AssertActivationDetail(reverted, "ACTIVATION_REVERTED", "TickStall",
            "lastHealthyTick=0 silence=120s ceiling=600s first-tick result=expired expired-limit=silence");
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task OutputProducingFirstTickPastCeilingRevertsWithTickStall(bool emitLateTickEnd)
    {
        var ceiling = TimeSpan.FromMinutes(4.5);
        var clock = new FirstTickClock([
            (1, "first tick progress"), (2, "first tick progress"), (3, "first tick progress"),
            (4, "first tick progress"), (5, emitLateTickEnd ? "TICK_END tick=1 activation=true" : "first tick progress")
        ], deferTimerAt: ceiling);
        var events = await RunFirstTick(clock, ceiling);

        var reverted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.DoesNotContain(events.Events, evt => evt.Operation == "activation" && evt.Status == "adopted");
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(5.5), reverted.OccurredAt);
        AssertActivationDetail(reverted, "ACTIVATION_REVERTED", "TickStall",
            "lastHealthyTick=0 silence=120s ceiling=270s first-tick result=expired expired-limit=ceiling");
    }

    [Xunit.Fact]
    public async Task FirstTickSilenceExpiryPrecedesLateAdmissionFailure()
    {
        static string FailedCensus(int tick) => new ActivationAdmissionSample(
            tick, CensusFailed: true, WaitingVerified: 0, Occupied: 0, LiveGates: 0).Format();

        var clock = new FirstTickClock([(1, FailedCensus(0)), (2, FailedCensus(1)), (6, FailedCensus(2))],
            deferTimerAt: TimeSpan.FromMinutes(4), timerResumeDelay: TimeSpan.FromMinutes(3));
        var events = await RunFirstTick(clock, TimeSpan.FromMinutes(10));

        var reverted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(7), reverted.OccurredAt);
        AssertActivationDetail(reverted, "ACTIVATION_REVERTED", "TickStall",
            "lastHealthyTick=0 silence=120s ceiling=600s first-tick result=expired expired-limit=silence");
    }

    [Xunit.Theory]
    [Xunit.InlineData(1, "TickStall",
        "lastHealthyTick=0 silence=120s ceiling=600s first-tick result=expired expired-limit=silence")]
    [Xunit.InlineData(4, "ProbeNotAdmitted",
        "waitingSeconds=420 waiting=1 lastTick=0 silence=120s ceiling=600s first-tick result=interrupted expired-limit=none")]
    [Xunit.InlineData(5, "ProbeNotAdmitted",
        "waitingSeconds=420 waiting=1 lastTick=0 silence=120s ceiling=600s first-tick result=interrupted expired-limit=none")]
    public async Task FirstTickAndProbeTimeoutsHonorDeadlineOrder(int lastOutputMinute, string reason, string detail)
    {
        var waiting = new ActivationAdmissionProbeLine(0, "none", "none", 1).Format();
        var output = new List<(int Minute, string Line)> { (1, waiting) };
        for (var minute = 2; minute <= lastOutputMinute; minute++)
            output.Add((minute, "first tick progress"));

        // The probe expires at minute six. The observer handles its wake-up at minute eight.
        var clock = new FirstTickClock(output, deferTimerAt: TimeSpan.FromMinutes(2),
            timerResumeDelay: TimeSpan.FromMinutes(6));
        var events = await RunFirstTick(clock, TimeSpan.FromMinutes(10), enableAdmissionProbe: true);

        var reverted = Assert.Single(events.Events, evt => evt.Operation == "activation" && evt.Status == "reverted");
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(8), reverted.OccurredAt);
        AssertActivationDetail(reverted, "ACTIVATION_REVERTED", reason, detail);
    }

    [Xunit.Fact]
    public async Task StalledSuccessorAfterAdoptionIsRecordedDumpedStoppedAndRelaunchedOnSameBuild()
    {
        var run = await RunStalledSuccessor("captured", terminationConfirmed: true);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, run.Host.Requests.Count);
        Assert.Equal(new[] { "dump", "stop" }, run.Actions);
        Assert.Equal(new[] { "dotnet-test", "C:\\next\\Mcg.AgentOrchestrator.App.dll" },
            run.Host.Requests[2].CommandPrefix);
        var stall = Assert.Single(run.Events.Events.Where(e =>
            e.Operation == "tick-stall" && e.Status == "detected"));
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.Equal(5, payload.RootElement.GetProperty("lastTick").GetInt32());
        Assert.Equal("2026-09-26T06:00:00.0000000+00:00",
            payload.RootElement.GetProperty("lastTickEndAt").GetDateTimeOffset().ToString("O"));
        Assert.Equal(4242, payload.RootElement.GetProperty("processId").GetInt32());
        Assert.True(payload.RootElement.GetProperty("dump").GetProperty("captured").GetBoolean());
        Assert.Equal("head-next", payload.RootElement.GetProperty("build").GetProperty("commitSha").GetString());
        Assert.Equal("C:\\next", payload.RootElement.GetProperty("build").GetProperty("stagedBuildId").GetString());
        Assert.Contains(run.Events.Events, e => e.Operation == "restart" && e.Status == "unexpected" &&
            e.Detail.Contains("tick-stall lastTick=5", StringComparison.Ordinal));
        Assert.All(run.Delays, d => Assert.Equal(TimeSpan.FromMinutes(2), d));
    }

    [Xunit.Fact]
    public async Task MissingDumpToolStillStopsAndRelaunchesAndRecordsNoDump()
    {
        var run = await RunStalledSuccessor("tool-missing", terminationConfirmed: true);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, run.Host.Requests.Count);
        Assert.Equal(new[] { "dump", "stop" }, run.Actions);
        var stall = Assert.Single(run.Events.Events.Where(e =>
            e.Operation == "tick-stall" && e.Status == "detected"));
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.False(payload.RootElement.GetProperty("dump").GetProperty("captured").GetBoolean());
        Assert.Equal("tool-missing", payload.RootElement.GetProperty("dump").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("dump").GetProperty("path").ValueKind);
        Assert.Contains("dump=not-captured reason=tool-missing", stall.Detail, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task ThrowingDumpCaptureStillStopsAndRelaunches()
    {
        var run = await RunStalledSuccessor("throw", terminationConfirmed: true);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, run.Host.Requests.Count);
        Assert.Equal(new[] { "dump", "stop" }, run.Actions);
        var stall = Assert.Single(run.Events.Events.Where(e =>
            e.Operation == "tick-stall" && e.Status == "detected"));
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.False(payload.RootElement.GetProperty("dump").GetProperty("captured").GetBoolean());
        Assert.Equal("error=InvalidOperationException",
            payload.RootElement.GetProperty("dump").GetProperty("reason").GetString());
    }

    [Xunit.Fact]
    public async Task UnconfirmedTerminationAfterTickStallEscalatesWithoutRelaunch()
    {
        var run = await RunStalledSuccessor("tool-missing", terminationConfirmed: false);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(2, run.Host.Requests.Count);
        Assert.Contains(run.Events.Events, e => e.Operation == "tick-stall" && e.Status == "escalated");
        Assert.Contains(run.Events.Events, e => e.Operation == "restart" && e.Status == "escalated" &&
            e.Detail.Contains("terminationConfirmed=false", StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task ProgressingSuccessorWhoseTicksKeepEndingIsNeverStopped(bool repeatTickNumber)
    {
        var events = new RecordingEvents();
        var delays = new List<TimeSpan>();
        var stops = 0;
        var captures = 0;
        var tick = 3;
        var clock = new AdvancingClock();
        ConductorSupervisorProcessRequest? active = null;
        TaskCompletionSource<ConductorSupervisorProcessResult>? childExit = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0)
            {
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                    new("max-duration", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
            }

            Assert.Equal(1, index);
            active = request;
            request.OnProcessStarted?.Invoke(4242);
            request.OnStandardOutputLine!("LOOP_READY lock=acquired");
            request.OnStandardOutputLine("LOOP_START tick=0");
            for (var i = 1; i <= 3; i++) request.OnStandardOutputLine($"TICK_END tick={i} activation=true");
            childExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => Interlocked.Increment(ref stops));
            return childExit.Task;
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: clock, delay: (_, _) => Task.CompletedTask,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)], stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test",
            activationDelay: (_, _) => throw new InvalidOperationException("Already healthy"),
            tickStallBudget: TimeSpan.FromMinutes(2),
            tickStallDelay: (duration, _) =>
            {
                delays.Add(duration);
                if (++tick <= 9)
                {
                    clock.Advance(TimeSpan.FromMinutes(1));
                    active!.OnStandardOutputLine!($"TICK_END tick={(repeatTickNumber ? 7 : tick)} activation=true");
                }
                else
                {
                    ConductorContinuityExitArtifact.Write(active!.ExitArtifactPath,
                        new("stop-file", tick, 0, false));
                    childExit!.TrySetResult(new ConductorSupervisorProcessResult(0, 4242));
                }

                return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
            },
            dumpCapture: new ScriptedDump((_, _, _) =>
            {
                captures++;
                return Task.FromResult(ConductorDumpCaptureResult.NotCaptured("unused"));
            }),
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

        var exitCode = await supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(0, stops);
        Assert.Equal(0, captures);
        Assert.DoesNotContain(events.Events, e => e.Operation == "tick-stall");
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromMinutes(2), d));
    }

    [Xunit.Fact]
    public async Task LiveGateDrainPastTickEndBudgetIsNeverStopped()
    {
        var clock = new AdvancingClock();
        var originalDeadline = clock.GetUtcNow().AddMinutes(2);
        var run = await RunDrainingSuccessor(clock, [LiveGateDrainLine, LiveGateDrainLine, LiveGateDrainLine],
            stopGracefully: true);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(2, run.Host.Requests.Count);
        Assert.True(clock.GetUtcNow() > originalDeadline);
        Assert.Empty(run.Actions);
        Assert.DoesNotContain(run.Events.Events, e => e.Operation == "tick-stall");
        Assert.Equal(new[] { TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(90),
            TimeSpan.FromSeconds(90) }, run.Delays);
    }

    [Xunit.Theory]
    [Xunit.InlineData(" liveGates=0 admittedGates=0")]
    [Xunit.InlineData("")]
    [Xunit.InlineData(" liveGates=-1")]
    public async Task NonLiveDrainLeavesTickEndDeadlineInForce(string gateCounts)
    {
        var clock = new AdvancingClock();
        var lastTickEndAt = clock.GetUtcNow();
        var run = await RunDrainingSuccessor(clock, [DrainLine + gateCounts]);

        AssertTickEndStall(run, lastTickEndAt.AddMinutes(2), lastTickEndAt);
        Assert.Equal(TimeSpan.FromMinutes(2), Assert.Single(run.Delays));
    }

    [Xunit.Fact]
    public async Task StoppedLiveGateDrainStallsOneBudgetAfterLastLine()
    {
        var clock = new AdvancingClock();
        var lastTickEndAt = clock.GetUtcNow();
        var lastLiveGateLineAt = lastTickEndAt.AddMinutes(3);
        var run = await RunDrainingSuccessor(clock, [LiveGateDrainLine, LiveGateDrainLine, DrainLine + " liveGates=0"]);

        AssertTickEndStall(run, lastLiveGateLineAt.AddMinutes(2), lastTickEndAt);
        Assert.Equal(new[] { TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(90) }, run.Delays);
    }

    [Xunit.Fact]
    public async Task PlainLaunchIsWatchedAndRelaunched()
    {
        var events = new RecordingEvents();
        var stopped = false;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0)
            {
                request.OnProcessStarted?.Invoke(8181);
                request.OnStandardOutputLine!("LOOP_START tick=0");
                request.OnStandardOutputLine("TICK_END tick=1 activation=true");
                var exit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    stopped = true;
                    exit.TrySetResult(new(-1, 8181));
                });
                return exit.Task;
            }

            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                new("stop-file", 1, 0, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 8182));
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: new FixedClock(), delay: (_, _) => Task.CompletedTask,
            tickStallBudget: TimeSpan.FromMinutes(2),
            tickStallDelay: (_, _) => Task.CompletedTask,
            dumpCapture: new ScriptedDump((_, _, _) =>
                Task.FromResult(ConductorDumpCaptureResult.NotCaptured("tool-missing"))));

        var exitCode = await supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.True(stopped);
        Assert.Equal(2, host.Requests.Count);
        Assert.Null(host.Requests[1].CommandPrefix);
        Assert.Contains(events.Events, e => e.Operation == "tick-stall" && e.Status == "detected");
    }

    [Xunit.Fact]
    public void DefaultTickStallBudgetCoversLongestInlineAcceptancePhase()
    {
        Assert.True(ConductorContinuitySupervisor.ResolveTickStallBudget(null) >=
            AcceptanceCheckTimeouts.DefaultTimeout);
        Assert.True(ConductorContinuitySupervisor.ResolveTickStallBudget(null) >
            DispatchRecoveryPolicy.DefaultLiveIdleTimeout +
            TimeSpan.FromSeconds(ConductorBatchLoop.WatchStopPollIntervalSeconds));
        Assert.Equal(TimeSpan.FromMinutes(45), ConductorContinuitySupervisor.ResolveTickStallBudget("45"));
    }

    private static async Task<RecordingEvents> RunFirstTick(FirstTickClock clock, TimeSpan ceiling,
        bool enableAdmissionProbe = false)
    {
        var events = new RecordingEvents();
        var childExit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ConductorSupervisorProcessRequest? candidate = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0)
            {
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                    new("max-duration", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
            }

            request.OnStandardOutputLine!("LOOP_READY lock=acquired");
            request.OnStandardOutputLine("LOOP_START tick=0");
            if (index == 1)
            {
                candidate = request;
                token.Register(() => childExit.TrySetResult(new(-1, 101, TerminationConfirmed: true)));
                return childExit.Task;
            }

            Assert.Equal(2, index);
            Assert.Null(request.CommandPrefix);
            request.OnStandardOutputLine("TICK_END tick=1 activation=true");
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 1, 0, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 102));
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: clock, delay: (_, _) => Task.CompletedTask,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test",
            activationHealthyTicks: 1, activationStallTimeout: TimeSpan.FromMinutes(2), tickStallBudget: ceiling,
            changedPathsBetween: enableAdmissionProbe ? (_, _) =>
                ["src/Mcg.AgentOrchestrator.App/Orchestration/AcceptanceHolderLease.cs"] : null,
            activationDelay: (duration, _) => clock.Delay(duration, candidate!.OnStandardOutputLine!),
            tickStallDelay: (_, _) =>
            {
                ConductorContinuityExitArtifact.Write(candidate!.ExitArtifactPath, new("stop-file", 1, 0, false));
                childExit.SetResult(new(0, 101));
                return Task.CompletedTask;
            },
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

        var exit = await supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        return events;
    }

    private static void AssertActivationDetail(RunEventAppend evt, string lineKind, string? reason, string detail)
    {
        Assert.StartsWith(lineKind + " ", evt.Detail, StringComparison.Ordinal);
        Assert.EndsWith($"reason={reason ?? "none"} detail={detail}", evt.Detail, StringComparison.Ordinal);
        using var payload = JsonDocument.Parse(evt.PayloadJson!);
        Assert.Equal(reason, payload.RootElement.GetProperty("reason").GetString());
        Assert.Equal(detail, payload.RootElement.GetProperty("detail").GetString());
    }

    private static async Task<ScenarioResult> RunStalledSuccessor(string dumpReason, bool terminationConfirmed)
    {
        var events = new RecordingEvents();
        var actions = new List<string>();
        var delays = new List<TimeSpan>();
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0)
            {
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                    new("max-duration", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
            }

            if (index == 1)
            {
                request.OnProcessStarted?.Invoke(4242);
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                for (var tick = 1; tick <= 5; tick++)
                    request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                var stopped = new TaskCompletionSource<ConductorSupervisorProcessResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    actions.Add("stop");
                    stopped.TrySetResult(new(-1, 4242, TerminationConfirmed: terminationConfirmed));
                });
                return stopped.Task;
            }

            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath,
                new("stop-file", 1, 0, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 100 + index));
        });
        var dump = new ScriptedDump((pid, _, _) =>
        {
            Assert.Equal(4242, pid);
            actions.Add("dump");
            if (dumpReason == "throw") throw new InvalidOperationException("diagnostic tool failed");
            return Task.FromResult(dumpReason == "captured"
                ? new ConductorDumpCaptureResult(true, "x.dmp", "captured")
                : ConductorDumpCaptureResult.NotCaptured(dumpReason));
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: new FixedClock(), delay: (_, _) => Task.CompletedTask,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)], stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test",
            activationDelay: (_, _) => throw new InvalidOperationException("Already healthy"),
            tickStallBudget: TimeSpan.FromMinutes(2),
            tickStallDelay: (duration, _) =>
            {
                delays.Add(duration);
                return Task.CompletedTask;
            },
            dumpCapture: dump,
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));
        var exit = await supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);
        return new(exit, host, events, actions, delays);
    }

    private static async Task<ScenarioResult> RunDrainingSuccessor(AdvancingClock clock, string[] drainLines,
        bool stopGracefully = false)
    {
        var events = new RecordingEvents();
        var actions = new List<string>();
        var delays = new List<TimeSpan>();
        var childExit = new TaskCompletionSource<ConductorSupervisorProcessResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ConductorSupervisorProcessRequest? successor = null;
        var host = new ScriptedHost((request, index, token) =>
        {
            if (index == 0)
            {
                ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("max-duration", 1, 1, true));
                return Task.FromResult(new ConductorSupervisorProcessResult(0, 100));
            }

            if (index == 1)
            {
                successor = request;
                request.OnProcessStarted?.Invoke(4242);
                request.OnStandardOutputLine!("LOOP_READY lock=acquired");
                request.OnStandardOutputLine("LOOP_START tick=0");
                for (var tick = 1; tick <= 3; tick++)
                    request.OnStandardOutputLine($"TICK_END tick={tick} activation=true");
                token.Register(() =>
                {
                    actions.Add("stop");
                    childExit.TrySetResult(new(-1, 4242, TerminationConfirmed: true));
                });
                return childExit.Task;
            }

            Assert.Equal(2, index);
            ConductorContinuityExitArtifact.Write(request.ExitArtifactPath, new("stop-file", 1, 0, false));
            return Task.FromResult(new ConductorSupervisorProcessResult(0, 102));
        });
        var supervisor = new ConductorContinuitySupervisor(host, events,
            timeProvider: clock, delay: (_, _) => Task.CompletedTask,
            inspectStores: () => [new("fixture-store", "fixture.db", 1, 1)],
            stageSuccessor: _ => Prepared(), dotnetPath: "dotnet-test", activationHealthyTicks: 3,
            activationDelay: (_, _) => throw new InvalidOperationException("Already healthy"),
            tickStallBudget: TimeSpan.FromMinutes(2), outputSilenceBudget: TimeSpan.FromMinutes(10),
            tickStallDelay: (duration, _) =>
            {
                delays.Add(duration);
                if (delays.Count <= drainLines.Length)
                {
                    // Deliver the line while the current deadline is still pending.
                    var timeAfterLine = TimeSpan.FromSeconds(30);
                    Assert.True(duration >= timeAfterLine);
                    clock.Advance(duration - timeAfterLine);
                    successor!.OnStandardOutputLine!(drainLines[delays.Count - 1]);
                    clock.Advance(timeAfterLine);
                }
                else if (stopGracefully)
                {
                    ConductorContinuityExitArtifact.Write(successor!.ExitArtifactPath, new("stop-file", 4, 0, false));
                    childExit.SetResult(new(0, 4242));
                }
                else
                {
                    clock.Advance(duration);
                }

                return Task.CompletedTask;
            },
            dumpCapture: new ScriptedDump((_, _, _) =>
            {
                actions.Add("dump");
                return Task.FromResult(ConductorDumpCaptureResult.NotCaptured("fixture"));
            }),
            verifyRunClosure: (folder, _, _) => new(true, folder, 0, 0, "none", "fixture"));

        var exit = await supervisor.RunAsync(["conduct", "--loop"], "C:\\repo", ArtifactDirectory(),
            "default", "default").WaitAsync(TestContext.Current.CancellationToken);
        return new(exit, host, events, actions, delays);
    }

    private static void AssertTickEndStall(ScenarioResult run, DateTimeOffset expectedAt, DateTimeOffset lastTickEndAt)
    {
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(3, run.Host.Requests.Count);
        Assert.Equal(new[] { "dump", "stop" }, run.Actions);
        var stall = Assert.Single(run.Events.Events.Where(e => e.Operation == "tick-stall" && e.Status == "detected"));
        Assert.Equal(expectedAt, stall.OccurredAt);
        using var payload = JsonDocument.Parse(stall.PayloadJson!);
        Assert.Equal("tick-end", payload.RootElement.GetProperty("trigger").GetString());
        Assert.Equal(lastTickEndAt, payload.RootElement.GetProperty("lastTickEndAt").GetDateTimeOffset());
    }

    private static ConductorPreparedSuccessor Prepared() =>
        new("C:\\next", "C:\\next\\Mcg.AgentOrchestrator.App.dll", "head-next", "head-next",
            "LOOP_START selfCheck=true");

    private static string ArtifactDirectory() =>
        Path.Combine(Path.GetTempPath(), $"mcg-tick-stall-{Guid.NewGuid():N}");

    private sealed record ScenarioResult(int ExitCode, ScriptedHost Host, RecordingEvents Events,
        List<string> Actions, List<TimeSpan> Delays);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 9, 26, 6, 0, 0, TimeSpan.Zero);
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 26, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        internal void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class FirstTickClock(IEnumerable<(int Minute, string Line)> output,
        TimeSpan? deferTimerAt = null, TimeSpan? timerResumeDelay = null) : TimeProvider
    {
        private readonly Queue<(int Minute, string Line)> _output = new(output);
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        internal Task Delay(TimeSpan duration, Action<string> emit)
        {
            var due = _now + duration;
            // The observer resumes only after this callback delivers the lines and completes the timer.
            var resumedAt = due - DateTimeOffset.UnixEpoch == deferTimerAt
                ? due + (timerResumeDelay ?? TimeSpan.FromMinutes(1)) : due;
            while (_output.TryPeek(out var next) && DateTimeOffset.UnixEpoch.AddMinutes(next.Minute) < resumedAt)
            {
                _now = DateTimeOffset.UnixEpoch.AddMinutes(next.Minute);
                emit(_output.Dequeue().Line);
            }
            _now = resumedAt;
            return Task.CompletedTask;
        }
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
