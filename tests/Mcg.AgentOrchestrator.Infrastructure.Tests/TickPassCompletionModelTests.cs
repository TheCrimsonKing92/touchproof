using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TickPassCompletionModelTests(ITestOutputHelper output) : ConductorBatchLoopTests(output), IDisposable
{
    private readonly string _root = CreateTempDirectory("tick-pass");
    private string Log => Path.Combine(_root, "events.jsonl");
    private string Stop => Path.Combine(_root, "stop");

    public void Dispose() => TryDeleteDirectory(_root);

    [Fact]
    public void IdleContinueEndsBeforeTheFollowingPass()
    {
        var waits = 0;
        new ConductorBatchLoop(conductEventLogWriter: new ConductEventLogWriter(Log)).Run(
            new AgentOrchestratorKernel(), MakeDriver(), ConductorAutonomyPolicy.Conservative, Stop,
            maxIterations: 3, watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true,
            sleepFunc: _ => ++waits == 2);
        var events = Details();
        Assert.Equal(2, waits);
        var opens = Opens(events);
        Assert.Equal(2, opens.Length);
        var end = End(events, opens[0], "normal", "idle");
        Assert.True(Array.IndexOf(events, end) < Array.IndexOf(events, opens[1]));
        End(events, opens[1], "normal", "stopped");
    }

    [Fact]
    public void EmptyBacklogEndsBeforeRunReturns()
    {
        new ConductorBatchLoop(conductEventLogWriter: new ConductEventLogWriter(Log)).Run(
            new AgentOrchestratorKernel(), MakeDriver(), ConductorAutonomyPolicy.Conservative, Stop, maxIterations: 1);
        var events = Details();
        End(events, Assert.Single(Opens(events)), "normal", "stopped");
    }

    [Fact]
    public void CancellationEndsThePass() => AssertFault(new OperationCanceledException("cancel probe"), "cancelled");

    [Fact]
    public void MidStepExceptionEndsThePass() => AssertFault(new InvalidOperationException("broken step"), "exception");

    private void AssertFault(Exception failure, string reason)
    {
        var loop = new ConductorBatchLoop(conductEventLogWriter: new ConductEventLogWriter(Log))
            .WithStepProbe(name =>
            {
                if (name == "admission-pre-batch") throw failure;
            });
        var observed = Record.Exception(() =>
        {
            loop.Run(new AgentOrchestratorKernel(), MakeDriver(), ConductorAutonomyPolicy.Conservative, Stop, maxIterations: 1);
        });
        Assert.Same(failure, observed);
        var events = Details();
        var end = End(events, Assert.Single(Opens(events)), "aborted", reason);
        Assert.Contains("admission/admission-pre-batch:", end, StringComparison.Ordinal);
        Assert.Contains($"exception={failure.GetType().FullName} message={failure.Message.Replace(' ', '_')}", end, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void ConsecutiveGateOnlyDrainsShareOrdinalAndHaveDistinctPasses() => RunGateDrains(false);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void IsolatedDrainFaultStillEndsAsDrain() => RunGateDrains(true);

    private void RunGateDrains(bool faultFirstDrain)
    {
        var attempts = 0;
        var now = DateTimeOffset.UnixEpoch;
        var holders = new AcceptanceHolderExitFixture();
        var gates = new ConductorGroupedGateAttemptCoordinator(Path.Combine(_root, "attempts"),
            generationId: 111, isProcessAlive: pid => pid == 222, utcNow: () => now, classifyHolder: holders.Classify);
        var attempt = ConductorLiveGroupedGateCountTests.SaveAttempt(gates, _root, "train");
        var kernel = new AgentOrchestratorKernel();
        CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
        var waits = 0;
        var polls = 0;
        new ConductorBatchLoop(utcNow: () => now, readRelaunchDrainCap: () => null,
            janitorialPhaseProbe: phase =>
            {
                if (phase == "self-relaunch-drain" && ++attempts == 1 && faultFirstDrain)
                    throw new InvalidOperationException("isolated drain fault");
            },
            conductEventLogWriter: new ConductEventLogWriter(Log, utcNow: () => now),
            countLiveGroupedGates: () =>
            {
                if (++polls == 10) File.WriteAllText(Stop, "Drain did not hand off");
                return ConductorLiveGroupedGateCount.Count(gates);
            },
            selfRelaunchEnabled: true, selfRelaunch: _ => ConductorLiveGroupedGateCountTests.Handoff())
            .Run(kernel, ConductorLiveGroupedGateCountTests.LandingDriver(() => { }),
                ConductorAutonomyPolicy.Conservative, Stop, maxIterations: 10,
                watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true, sleepFunc: _ =>
                {
                    now += TimeSpan.FromMinutes(1);
                    if (++waits == 4)
                    {
                        File.WriteAllText(attempt.ExitCodePath, "0");
                        holders.RecordExit(attempt);
                    }
                    return waits > 6;
                });
        var events = Details();
        var opens = Opens(events);
        if (faultFirstDrain)
        {
            Assert.True(attempts > 0);
            var failure = Array.FindIndex(events, line => line.StartsWith("LOOP_JANITORIAL_FAILED ", StringComparison.Ordinal) &&
                line.Contains("phase=self-relaunch-drain ", StringComparison.Ordinal));
            Assert.True(failure >= 0, string.Join(Environment.NewLine, events));
            End(events, Opens(events[..failure]).Last(), "drain-only", "drain-completed");
            return;
        }
        var drains = opens.Where(open => events.Any(line => line.StartsWith(
            $"TICK_PASS_END {Identity(open)} mode=drain-only reason=drain-completed ", StringComparison.Ordinal))).ToArray();
        Assert.True(drains.Length >= 2, string.Join(Environment.NewLine, events));
        Assert.Equal(Array.IndexOf(opens, drains[0]) + 1, Array.IndexOf(opens, drains[1]));
        Assert.Equal(drains[0].Split(' ')[2], drains[1].Split(' ')[2]);
        Assert.NotEqual(drains[0].Split(' ')[1], drains[1].Split(' ')[1]);
        foreach (var open in drains)
        {
            var end = End(events, open, "drain-only", "drain-completed");
            AssertNoAdmissionTiming(events[Array.IndexOf(events, open)..Array.IndexOf(events, end)]);
        }
    }

    [Fact]
    public void DisabledWidthEndsDrainWithoutAdmissionSteps()
    {
        var (events, trains) = RunDrain(0);
        Assert.Empty(trains);
        var end = End(events, Assert.Single(Opens(events)), "drain-only", "width-disabled");
        Assert.Contains("steps=none", end, StringComparison.Ordinal);
    }

    [Fact]
    public void DrainTrainUsesLedgerWithoutAdmissionPhaseTiming()
    {
        var (events, trains) = RunDrain(3);
        Assert.Equal(2, Assert.Single(trains).Length);
        var end = End(events, Assert.Single(Opens(events)), "drain-only", "drain-completed");
        Assert.Matches(@"admission/merge-train:23:17:1(,| |$)", end);
        AssertNoAdmissionTiming(events);
    }

    private static void AssertNoAdmissionTiming(string[] events) =>
        Assert.DoesNotContain(events, line => line.StartsWith("PHASE_TIMING ", StringComparison.Ordinal) &&
            line.Contains(" phase=acceptance-admission ", StringComparison.Ordinal));

    private (string[] Events, List<GoalId[]> Trains) RunDrain(int width)
    {
        using var occupants = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        var kernel = new AgentOrchestratorKernel();
        var a = CreateVerifiedSimpleGoal(kernel, "First train goal");
        var b = CreateVerifiedSimpleGoal(kernel, "Second train goal");
        MergeTrainAdmissionTestContext.Refine(kernel, a, b);
        var paths = new Dictionary<GoalId, IReadOnlyList<string>>
        {
            [a.Id] = ["tests/Mcg.AgentOrchestrator.Core.Tests/Alpha.cs"],
            [b.Id] = ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/Beta.cs"]
        };
        var trains = new List<GoalId[]>();
        const string main = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        static string Branch(GoalId id) => id.Value.PadRight(40, 'b')[..40];
        var driver = MakeDriver(mergeTrainsEnabled: true, getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            classifyRisk: _ => ChangeRiskTier.DocsOnly, isVerificationGateSatisfied: _ => true,
            getLandingFileScopes: goal => paths[goal.Id], resolveAcceptanceHeads: goal => (Branch(goal.Id), main),
            gateReadyCandidateProjector: new GateReadyCandidateProjector(id => new(Branch(id), main),
                id => new(true, paths[id]), (_, _, _) => new(true)),
            parallelAcceptanceAttemptCoordinator: new(_root, TrunkBranchName.Default, runInline: true),
            runAcceptanceWithSlot: (_, _) => throw new InvalidOperationException("Expected both goals in the drain train."),
            runMergeTrain: (selection, _, policy) =>
            {
                trains.Add(selection.Members.Select(member => member.GoalId).ToArray());
                return new(null, selection.Members.ToDictionary(member => member.GoalId.Value,
                    member => new ConductorAdvanceResult(member.GoalId.Value, member.GoalId.Value[..8], policy.Name,
                        new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "admitted by train"))), [], "outcome=passed");
            });
        Assert.True(driver.MergeTrainsEnabled);
        Assert.True(driver.ParallelAcceptanceEnabled);
        var previous = ConductorBatchLoop.CurrentConductEventLogWriter.Value;
        ConductorBatchLoop.CurrentConductEventLogWriter.Value = new ConductEventLogWriter(Log);
        try
        {
            var clock = new PassClock();
            var loop = new ConductorBatchLoop().WithDiagnosticTimeProvider(clock);
            var cpu = TimeSpan.Zero;
            var ledger = new ConductorTickStepLedger(() => cpu, name =>
            {
                if (name != "merge-train") return;
                cpu += TimeSpan.FromMilliseconds(17);
                clock.Advance(TimeSpan.FromMilliseconds(23));
            });
            using var scope = loop.ActivatePassLedger(ledger);
            using var pass = new ConductorTickPassLifecycle(1, ledger, ConductorTickPassLifecycle.Append);
            pass.EnterDrain();
            using var memo = driver.BeginTestImpactPlanTick();
            driver.BeginTick(kernel, 1, new HashSet<GoalId>());
            pass.RunDrainAdmission(() => loop.RunParallelAcceptanceBatch([a, b], [a, b],
                new HashSet<GoalId> { a.Id, b.Id }, new HashSet<GoalId>(), kernel, driver,
                ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = width, AcceptanceCohortGatherWindowSeconds = 0 },
                [], [], 1, [], [], () => false, pass, drainAdmissionOnly: true));
        }
        finally
        {
            ConductorBatchLoop.CurrentConductEventLogWriter.Value = previous;
        }
        return (Details(), trains);
    }

    [Fact]
    public void SuccessorLeavesLiveIncumbentOpenUntilItsOwnEnd()
    {
        var writer = new ConductEventLogWriter(Log);
        void Append(string line) => writer.Append("tick-pass", null, line);
        var parentId = ProcessParentIdResolver.TryGetParentProcessId(Environment.ProcessId);
        using var incumbent = System.Diagnostics.Process.GetProcessById(Assert.IsType<int>(parentId));
        var open = $"TICK_PASS_OPEN pass={Guid.NewGuid():N} tick=7 pid={incumbent.Id} started={incumbent.StartTime.ToUniversalTime().Ticks}";
        Append(open);
        Append($"TICK_PASS_OPEN pass={Guid.NewGuid():N} tick=7 pid={incumbent.Id} started=1");
        var opens = Opens(Details());
        Assert.Equal(1, ConductorTickPassRecovery.Recover(Log, Append));
        End(Details(), opens[1], "aborted", "incomplete");
        Append($"TICK_PASS_END {Identity(open)} mode=drain-only reason=stopped source=live steps=none");
        Assert.Equal(0, ConductorTickPassRecovery.Recover(Log, Append));
        End(Details(), open, "drain-only", "stopped");
    }

    [Fact]
    public void RestartRecoversOnlyUnmatchedOpensOnce()
    {
        var writer = new ConductEventLogWriter(Log);
        void Append(string line) => writer.Append("tick-pass", null, line);
        var ledger = new ConductorTickStepLedger(() => TimeSpan.Zero);
        // Leave the first open behind, as a killed process would.
        _ = new ConductorTickPassLifecycle(7, ledger, Append);
        using (new ConductorTickPassLifecycle(7, ledger, Append)) { }
        var opens = Opens(Details());
        Assert.Equal(2, opens.Length);
        Append(opens[0]);
        Append(opens[1]);
        File.AppendAllText(Log, new string('x', 70000) + "\n{\"torn\":");
        Assert.Equal(1, ConductorTickPassRecovery.Recover(Log, Append));
        var events = Details();
        var recovered = End(events, opens[0], "aborted", "incomplete");
        Assert.Contains("source=recovery", recovered, StringComparison.Ordinal);
        End(events, opens[1], "normal", "completed");
        Assert.Equal(0, ConductorTickPassRecovery.Recover(Log, Append));
        Assert.Equal(events, Details());
    }

    private sealed class PassClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }

    private string[] Details() => File.ReadLines(Log).SelectMany(line =>
    {
        try
        {
            using var record = JsonDocument.Parse(line);
            return new[] { record.RootElement.GetProperty("detail").GetString()! };
        }
        catch (JsonException) { return Array.Empty<string>(); }
    }).ToArray();

    private static string[] Opens(string[] events) =>
        events.Where(line => line.StartsWith("TICK_PASS_OPEN ", StringComparison.Ordinal)).ToArray();

    private static string Identity(string open) => string.Join(" ", open.Split(' ').Skip(1).Take(2));

    private static string End(string[] events, string open, string mode, string reason)
    {
        var id = open.Split(' ')[1];
        var end = Assert.Single(events, line => line.StartsWith($"TICK_PASS_END {id} ", StringComparison.Ordinal));
        Assert.StartsWith($"TICK_PASS_END {Identity(open)} mode={mode} reason={reason} ", end, StringComparison.Ordinal);
        return end;
    }
}
