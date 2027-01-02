using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ExecutorSlotHoldBoundTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ExecutorSlotControllerSettings Policy = new(
        MinimumSoloSamples: 2, MinimumSamplesPerK: 2, JobsPerWindow: 20, MaximumHoldHours: 1);
    private readonly string _root = Directory.CreateTempSubdirectory("slot-hold-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ExecutorSlotSample[] Samples() =>
        Enumerable.Range(1, 6).Select(i => new ExecutorSlotSample($"job{i}", "lane",
            Now.AddMinutes(-i), Now.AddMinutes(-i).AddSeconds(-10), i <= 3 ? 1 : 2,
            "accepted", 10, PlannedSeconds: 10)).ToArray();

    [Fact]
    public void FirstHold_SurvivesRepeatAndLedgerUntilTrial()
    {
        var samples = Samples();
        var first = ExecutorSlotDecision.Decide(samples, Policy, null, 2, false, Now);
        Assert.Equal("hold", first.Action);
        Assert.Equal(Now, first.NextState.HoldingSince);
        var path = Path.Combine(_root, ExecutorSlotDecisionLedger.FileName);
        ExecutorSlotDecisionLedger.Append(path, new("id", Now, "exec", Policy, first, first.NextState, "no-change"));
        var restored = ExecutorSlotDecisionLedger.ReadLatest(path)["exec"].ControllerState;
        Assert.Equal(Now, restored.HoldingSince);
        Assert.Equal(1, restored.Settings.MaximumHoldHours);
        var repeat = ExecutorSlotDecision.Decide(samples, Policy, restored, 2, false, Now.AddMinutes(10));
        Assert.Equal("hold", repeat.Action);
        Assert.Equal(Now, repeat.NextState.HoldingSince);
        var start = ExecutorSlotDecision.Decide(samples, Policy, repeat.NextState, 2, false, Now.AddHours(1));
        Assert.Equal("trial-up", start.Action);
        Assert.Null(start.NextState.HoldingSince);
    }

    [Fact]
    public void LegacyRow_RestoresDefaultLimitAndNoStartTime()
    {
        var path = Path.Combine(_root, ExecutorSlotDecisionLedger.FileName);
        var hold = ExecutorSlotDecision.Decide([], Policy, null, 1, false, Now);
        ExecutorSlotDecisionLedger.Append(path, new("id", Now, "exec", Policy, hold, hold.NextState, "no-change"));
        var row = JsonNode.Parse(File.ReadAllText(path))!;
        var state = row["controller_state"]!.AsObject();
        Assert.True(state.Remove("holding_since"));
        Assert.True(state["settings"]!.AsObject().Remove("maximum_hold_hours"));
        Assert.True(row["settings"]!.AsObject().Remove("maximum_hold_hours"));
        File.WriteAllText(path, row.ToJsonString() + Environment.NewLine);
        var legacy = ExecutorSlotDecisionLedger.ReadLatest(path)["exec"];
        Assert.Null(legacy.ControllerState.HoldingSince);
        Assert.Equal(24, legacy.Settings.MaximumHoldHours);
        Assert.Equal(24, legacy.ControllerState.Settings.MaximumHoldHours);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveLimit_IsRejected(int hours)
    {
        var invalid = Policy with { MaximumHoldHours = hours };
        Assert.Throws<InvalidOperationException>(() => invalid.Validate());
    }

    [Fact]
    public void ElapsedHold_UsesCountedSamplesForPooledBaseline()
    {
        var samples = Samples();
        Assert.True(samples.Length < Policy.JobsPerWindow);
        var state = new ExecutorSlotControllerState(2, Policy,
            CompletedThrough: new(Now, "latest"), HoldingSince: Now.AddHours(-2));
        var result = ExecutorSlotDecision.Decide(samples, Policy, state, 2, false, Now);
        Assert.Equal("trial-up", result.Action);
        Assert.Equal("hold-bound-neighbour-trial", result.Reason);
        var trial = Assert.IsType<ExecutorSlotTrial>(result.NextState.Trial);
        Assert.Equal(2, trial.PriorSlots);
        Assert.Equal(3, trial.TargetSlots);
        Assert.Equal(2d, result.Estimates[1].Throughput);
        Assert.Same(result.Estimates[1], trial.Baseline.Estimate);
        Assert.Null(result.NextState.HoldingSince);
    }

    [Fact]
    public void ElapsedHold_BoundsLedgerRowWhilePoolingEntireLookback()
    {
        string RecordTrial(int count)
        {
            var samples = Enumerable.Range(0, count).Select(i => new ExecutorSlotSample(
                $"job{i:D5}", "lane", Now, Now.AddSeconds(-10), i % 2 + 1,
                "accepted", 10, PlannedSeconds: 10)).ToArray();
            var state = new ExecutorSlotControllerState(2, Policy, HoldingSince: Now.AddHours(-2));
            var result = ExecutorSlotDecision.Decide(samples, Policy, state, 2, false, Now);
            Assert.Equal("hold-bound-neighbour-trial", result.Reason);
            var path = Path.Combine(_root, $"{count}.jsonl");
            ExecutorSlotDecisionLedger.Append(path, new("id", Now, "exec", Policy, result,
                result.NextState, "pending-handler", BeforeTransitionState: state));
            var row = ExecutorSlotDecisionLedger.ReadLatest(path)["exec"];
            var trial = Assert.IsType<ExecutorSlotTrial>(row.ControllerState.Trial);
            var pool = trial.Baseline.Estimate.Lanes.Single(l => l.Lane == "pooled:planned-seconds-normalized");
            Assert.Equal(count / 2, pool.Samples);
            var expected = samples.Where(s => s.Concurrency == 2)
                .TakeLast(Policy.JobsPerWindow).Select(s => s.AttemptId);
            Assert.Equal(expected, trial.Baseline.AttemptIds);
            return Assert.Single(File.ReadAllLines(path));
        }

        var small = RecordTrial(100);
        var large = RecordTrial(10_000);
        Assert.True(large.Length <= small.Length + 512);
    }

    [Fact]
    public void YoungHold_StillRequiresNewJobs()
    {
        var state = new ExecutorSlotControllerState(2, Policy,
            CompletedThrough: new(Now, "latest"), HoldingSince: Now.AddMinutes(-30));
        var result = ExecutorSlotDecision.Decide(Samples(), Policy, state, 2, false, Now);
        Assert.Equal("hold", result.Action);
        Assert.Equal("insufficient-new-jobs", result.Reason);
        Assert.Equal(2, result.ProposedSlots);
        Assert.Null(result.NextState.Trial);
        Assert.Equal(state.HoldingSince, result.NextState.HoldingSince);
    }

    [Theory]
    [InlineData(0, "no-samples")]
    [InlineData(1, "insufficient-solo-samples")]
    [InlineData(3, "insufficient-k-samples")]
    public void UnsafeTrial_PreservesHoldForRetry(int count, string cause)
    {
        var state = new ExecutorSlotControllerState(2, Policy, HoldingSince: Now.AddHours(-2));
        var result = ExecutorSlotDecision.Decide(Samples()[..count], Policy, state, 2, false, Now);
        Assert.Equal("hold", result.Action);
        Assert.Equal("hold-bound-trial-unsafe:" + cause, result.Reason);
        Assert.Null(result.NextState.Trial);
        Assert.Equal(state.HoldingSince, result.NextState.HoldingSince);
    }

    [Fact]
    public void Controller_RecordsUnsafeCauseOnceBetweenHeartbeats()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;
        var config = Path.Combine(directory, "remote-lane-executors.json");
        var events = Path.Combine(directory, "conduct-events.jsonl");
        File.WriteAllText(config, """
            { "executors": [{ "id": "exec", "slots": 1 }], "lanes": ["*"] }
            """);
        var now = Now;
        ExecutorSlotSample[] samples = [];
        var controller = new ExecutorSlotController(_root, config,
            new ExecutorSettingIntentHandler(config, events), new ConductEventLogWriter(events),
            () => Policy, utcNow: () => now, readSamples: (_, _, _) => samples);
        Assert.Single(controller.Evaluate());

        // A fresh sample just before the deadline moves the heartbeat past it.
        now = Now.AddMinutes(59);
        samples = Samples()[..1];
        Assert.Single(controller.Evaluate());
        now = Now.AddHours(1);
        Assert.Single(controller.Evaluate());
        var row = ExecutorSlotDecisionLedger.ReadLatest(controller.LedgerPath)["exec"];
        Assert.Equal("hold-bound-trial-unsafe:insufficient-solo-samples", row.Decision.Reason);
        now = now.AddMinutes(2);
        Assert.Single(controller.Evaluate());
        Assert.Equal(3, File.ReadAllLines(controller.LedgerPath).Length);
    }

    [Fact]
    public void Controller_RecordsBoundTrialOnceAtDeadline()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, ".orchestrator")).FullName;
        var config = Path.Combine(directory, "remote-lane-executors.json");
        var events = Path.Combine(directory, "conduct-events.jsonl");
        File.WriteAllText(config, """
            { "executors": [{ "id": "exec", "slots": 1 }], "lanes": ["*"] }
            """);
        var now = Now;
        var samples = Samples()[..3];
        var controller = new ExecutorSlotController(_root, config,
            new ExecutorSettingIntentHandler(config, events), new ConductEventLogWriter(events),
            () => Policy, utcNow: () => now, readSamples: (_, _, _) => samples);
        Assert.Single(controller.Evaluate());
        var first = ExecutorSlotDecisionLedger.ReadLatest(controller.LedgerPath)["exec"];
        Assert.Equal("hold", first.Decision.Action);
        Assert.Equal(Now, first.ControllerState.HoldingSince);

        now = Now.AddHours(1);
        Assert.Single(controller.Evaluate());
        var row = ExecutorSlotDecisionLedger.ReadLatest(controller.LedgerPath)["exec"];
        Assert.Equal("trial-up", row.Decision.Action);
        Assert.Equal("hold-bound-neighbour-trial", row.Decision.Reason);
        Assert.Equal(2, Assert.Single(RemoteLaneExecutorConfiguration.LoadExecutors(config)).Slots);
        var decisions = File.ReadAllLines(events).Select(line => JsonNode.Parse(line)!)
            .Where(e => e["eventKind"]!.GetValue<string>() == "executor-slot-decision")
            .Select(e => JsonNode.Parse(e["detail"]!.GetValue<string>())!).ToArray();
        Assert.Equal(2, decisions.Length);
        var detail = decisions[^1];
        Assert.Equal(row.EvaluationId, detail["evaluation_id"]!.GetValue<string>());
        Assert.Equal("trial-up", detail["action"]!.GetValue<string>());
        Assert.Equal("hold-bound-neighbour-trial", detail["reason"]!.GetValue<string>());
        var eventCount = File.ReadAllLines(events).Length;
        Assert.Empty(controller.Evaluate());
        Assert.Equal(2, File.ReadAllLines(controller.LedgerPath).Length);
        Assert.Equal(eventCount, File.ReadAllLines(events).Length);
    }
}
