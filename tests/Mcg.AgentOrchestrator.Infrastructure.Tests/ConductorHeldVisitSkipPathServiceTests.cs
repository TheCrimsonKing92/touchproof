using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
[Xunit.Trait("Category", "CrossTick")]
public sealed class ConductorHeldVisitSkipPathServiceTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private static readonly DateTimeOffset InitialTime = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void DispatchCancellationForcesFullWalkOnNextTick()
    {
        using var fixture = new Fixture(startAttempt: true);
        Assert.Equal(1, fixture.FullHold());
        var task = Assert.Single(fixture.Goal.Tasks);
        var process = Assert.IsType<TaskProcessRecord>(task.LastProcess);
        Assert.True(process.IsRunning);
        AssertReused(fixture.Tick());

        fixture.Now = fixture.Now.AddSeconds(1);
        fixture.Kernel.RecordTaskProcessCancelled(fixture.Goal.Id, task.Id, process with
        {
            CompletedAt = fixture.Now,
            WasCancelled = true,
            WasCancelledByConductor = true
        });
        Assert.True(task.LastProcess!.WasCancelled);

        Assert.Equal(2, fixture.FullHold());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void WorkerCompletionForcesFullWalkOnNextTick()
    {
        using var fixture = new Fixture(startAttempt: true);
        Assert.Equal(1, fixture.FullHold());
        var task = Assert.Single(fixture.Goal.Tasks);
        var process = Assert.IsType<TaskProcessRecord>(task.LastProcess);
        Assert.True(process.IsRunning);
        AssertReused(fixture.Tick());

        fixture.Now = fixture.Now.AddSeconds(1);
        fixture.Kernel.RecordTaskProcessRefreshed(fixture.Goal.Id, task.Id,
            process with { CompletedAt = fixture.Now, ExitCode = 0 }, verification: null);
        Assert.False(task.LastProcess!.IsRunning);
        Assert.Equal(0, task.LastProcess.ExitCode);

        Assert.Equal(2, fixture.FullHold());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task QueuedOperatorIntentForcesFullWalkOnNextTick()
    {
        using var fixture = new Fixture(withIntents: true);
        Assert.Equal(1, fixture.FullHold());
        AssertReused(fixture.Tick());

        var store = fixture.IntentStore!;
        var intent = new OperatorIntentRecord(
            "prioritize-held-goal", "prioritize-held-goal-key", OperatorIntentVerbs.GoalPriority, fixture.Goal.Id.Value, null,
            JsonSerializer.Serialize(new GoalPriorityOperatorIntentPayload("high", "Move this goal up.")),
            [], "operator", "cli", "local-process", fixture.Now);
        // Queue after the tick-start capture so the intent is handled at the goal's walk boundary.
        fixture.DuringSweep = () => store.EnqueueAsync(intent).GetAwaiter().GetResult();

        Assert.Equal(2, fixture.FullHold());
        Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(intent.Id))!.Status);
        Assert.Equal(GoalPriority.High, fixture.Goal.Priority);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void ChangedInputsMatchMemoFreeVisitAndUnchangedInputsReuseWithoutWrites()
    {
        using var fixture = new Fixture();
        Assert.Equal(1, fixture.FullHold());
        var original = fixture.ExportGoal();
        var dispatchCalls = fixture.DispatchCalls;
        var policyDecisions = fixture.PolicyDecisions;

        var reused = fixture.Tick();
        AssertReused(reused);
        Assert.True(reused.WatchSleeping);

        Assert.Equal(original, fixture.ExportGoal());
        Assert.Equal(policyDecisions, fixture.PolicyDecisions);
        Assert.Equal(dispatchCalls, fixture.DispatchCalls);
        Assert.Equal(1, fixture.RefreshCalls);
        Assert.Equal(0, fixture.LandingCalls);
        Assert.Empty(fixture.TickWrites);

        fixture.Kernel.RecordGoalPolicyDecision(fixture.Goal.Id, "Observed new goal evidence between visits.");
        var freshKernel = new AgentOrchestratorKernel(new FixedClock());
        freshKernel.ReplaceWithSnapshot(fixture.Kernel.ExportSnapshot());
        using var memoFree = new Fixture(kernel: freshKernel);
        Assert.Equal(fixture.ExportGoal(), memoFree.ExportGoal());

        var withMemo = fixture.Tick();
        var withoutMemo = memoFree.Tick();

        AssertFullHold(withMemo);
        AssertFullHold(withoutMemo);
        Assert.Equal(2, fixture.RefreshCalls);
        Assert.Equal(1, memoFree.RefreshCalls);
        Assert.Equal(HeldDisposition(withoutMemo), HeldDisposition(withMemo));
        Assert.Equal(memoFree.ExportGoal(), fixture.ExportGoal());
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void ReuseDoesNotRenewOriginalDeadline()
    {
        using var fixture = new Fixture();
        Assert.Equal(1, fixture.FullHold());
        fixture.Now = InitialTime.AddSeconds(59);
        AssertReused(fixture.Tick());
        Assert.Equal(1, fixture.RefreshCalls);

        fixture.Now = InitialTime.AddSeconds(60);
        Assert.Equal(2, fixture.FullHold());
    }

    private static string WalkPhase(BatchTickSummary tick) => ConductorBatchLoopTestsStepLedger.Phase(tick, "per-goal-walk");

    private static string HeldDisposition(BatchTickSummary tick) =>
        Assert.Single(tick.ProgressLines!, line => line.StartsWith("GOAL ", StringComparison.Ordinal) &&
            line.Contains(" result=held ", StringComparison.Ordinal));

    private static void AssertReused(BatchTickSummary tick)
    {
        Assert.Equal(1, tick.Held);
        var walk = WalkPhase(tick);
        Assert.Contains(":held-reused", walk, StringComparison.Ordinal);
        Assert.Contains("walk-advance:0:0:0", walk, StringComparison.Ordinal);
    }

    private static void AssertFullHold(BatchTickSummary tick)
    {
        Assert.Equal(1, tick.Held);
        var walk = WalkPhase(tick);
        Assert.Contains(":Held ", walk, StringComparison.Ordinal);
        Assert.DoesNotContain(":held-reused", walk, StringComparison.Ordinal);
        Assert.Matches(@"\bwalk-advance:\d+:\d+:1\b", walk);
    }

    private sealed class FixedClock : TimeProvider, IClock
    {
        public DateTimeOffset UtcNow => GetUtcNow();

        public override DateTimeOffset GetUtcNow() => InitialTime;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateTempDirectory("mcg-held-visit-skip-path");
        private readonly ConductorDriver _driver;
        private readonly ConductorBatchLoop _loop;
        private string? _attemptDirectory;

        public Fixture(AgentOrchestratorKernel? kernel = null, bool startAttempt = false, bool withIntents = false)
        {
            Kernel = kernel ?? new AgentOrchestratorKernel(new FixedClock());
            Goal = kernel is null
                ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, DefaultAgents(), "Hold while another owner advances")
                : Kernel.Goals.Single();
            if (withIntents) IntentStore = new(Path.Combine(_root, "operator-intents.db"), Path.Combine(_root, "logs"));

            _driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: goal =>
                {
                    DispatchCalls++;
                    if (startAttempt && DispatchCalls == 1)
                    {
                        // The background owner takes the dispatch during this walk.
                        var task = goal.Tasks.Single();
                        StartProcess(Kernel, goal, task, Now, baseCommit: "base");
                        _attemptDirectory = task.LastProcess!.WorkingDirectory;
                    }
                    return DispatchStartOutcome.Deferred("Waiting on the background owner.")
                        with { HoldOwner = ConductorHoldOwner.BackgroundAttempt };
                },
                land: _ =>
                {
                    LandingCalls++;
                    throw new InvalidOperationException("A held goal must not land.");
                },
                utcNow: () => Now);
            _loop = new ConductorBatchLoop(utcNow: () => Now,
                operatorIntents: IntentStore is null ? null : new OperatorIntentCoordinator(IntentStore),
                sweep: _ =>
                {
                    var action = DuringSweep;
                    DuringSweep = null;
                    action?.Invoke();
                },
                refreshGoalDispatchesBeforeAdvance: (_, _) =>
                {
                    RefreshCalls++;
                    return null;
                }).WithDiagnosticTimeProvider(new FixedClock());
        }

        public AgentOrchestratorKernel Kernel { get; }
        public Goal Goal { get; }
        public DateTimeOffset Now { get; set; } = InitialTime;
        public SqliteOperatorIntentStore? IntentStore { get; }
        public Action? DuringSweep { get; set; }
        public int DispatchCalls { get; private set; }
        public int LandingCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int PolicyDecisions => Goal.Timeline.Count(item => item.Kind == ProgressKind.GoalPolicyDecision);
        public List<GoalId> TickWrites { get; } = [];

        public string ExportGoal() => JsonSerializer.Serialize(Kernel.ExportGoalSnapshot(Goal.Id));

        public BatchTickSummary Tick()
        {
            TickWrites.Clear();
            BatchTickSummary? captured = null;
            // Stop at the watch boundary so the tick is published before the detach checkpoint.
            _loop.Run(Kernel, _driver, ConductorAutonomyPolicy.Conservative, Path.Combine(_root, "stop.txt"),
                maxIterations: 1, watchInterval: TimeSpan.FromSeconds(1), onTick: tick => captured = tick,
                sleepFunc: _ => true, persistGoalTick: (_, ids) =>
                {
                    if (captured is null) TickWrites.AddRange(ids);
                });
            return Assert.IsType<BatchTickSummary>(captured);
        }

        public int FullHold()
        {
            AssertFullHold(Tick());
            return RefreshCalls;
        }

        public void Dispose()
        {
            if (_attemptDirectory is not null) TryDeleteDirectory(_attemptDirectory);
            TryDeleteDirectory(_root);
        }
    }
}
