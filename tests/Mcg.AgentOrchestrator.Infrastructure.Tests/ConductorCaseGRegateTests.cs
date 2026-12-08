using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: private kernel, clock, SQLite stores, and injected conductor driver.
public sealed class ConductorCaseGRegateTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string NewHead = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Xunit.Fact]
    public async Task Stranded_goal_is_regated_by_the_conductor_in_the_same_tick_without_a_steward_trigger()
    {
        using var h = new StewardCaseGHarness();
        var detection = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        var decisions = CollaborationItemStore.ForDirectory(h.Root);
        var coordinator = Coordinator(h, decisions);
        var ticks = new List<int>();
        var checkpoints = new List<GoalId>();

        new ConductorBatchLoop(operatorIntents: coordinator, utcNow: () => h.Clock.UtcNow)
            .WithSteward(h.Host).Run(h.Kernel, ConductorDriverTests.MakeDriver(),
                ConductorAutonomyPolicy.Conservative, Path.Combine(h.Root, "stop.signal"),
                maxIterations: 1, sleepFunc: _ => false, keepAliveWhenIdle: true,
                onTick: tick => ticks.Add(tick.Tick), persistGoalTick: (_, changed) => checkpoints.AddRange(changed));

        Assert.Equal(1, Assert.Single(ticks));
        Assert.Contains(h.Goal.Id, checkpoints);
        var intent = Assert.Single(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Applied, intent.Status);
        Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        Assert.Equal(OperatorActorKind.Agent, intent.ActorKind);
        Assert.Equal("conductor", intent.Actor);
        Assert.Equal("conductor-case-g", intent.Channel);
        Assert.Equal(h.Target.Id.Value, intent.TaskId);
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson, Json)!;
        Assert.Equal("reopen-regate", payload.Shape);
        Assert.Equal("steward-case=G", Assert.Single(payload.EvidenceReferences.Where(
            reference => reference.StartsWith("steward-case=", StringComparison.Ordinal))));
        Assert.Contains($"branch-head={h.Head}", payload.EvidenceReferences);
        Assert.Contains($"quiet-since={h.QuietSince:O}", payload.EvidenceReferences);
        Assert.Contains(detection.Evidence, payload.Text);
        Assert.DoesNotContain(payload.EvidenceReferences, reference => reference.StartsWith("steward-trigger="));
        var decision = await decisions.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.Equal(EffectReceiptStatus.Applied, decision!.Effect!.Status);
        Assert.Equal($"steward-case=G conductor head={h.Head}", decision.Receipt!.PrecedentRef);
        Assert.Equal(0, ConductorStewardCaseGTriggerTests.CountStoredTriggers(h));
        Assert.Equal(0, h.Model.Calls);
    }

    [Xunit.Theory]
    [Xunit.InlineData("terminal", "goal-terminal")]
    [Xunit.InlineData("live", "live-gate")]
    [Xunit.InlineData("grouped", "live-gate")]
    [Xunit.InlineData("queued", "queued-gate")]
    [Xunit.InlineData("landed", "landing-evidence")]
    [Xunit.InlineData("head", "head-changed")]
    public async Task Goal_that_changes_between_detection_and_apply_is_skipped_with_a_recorded_reason(
        string transition, string reason)
    {
        StewardCaseGHarness h = null!;
        var recheck = false;
        using var fixture = new StewardCaseGHarness(queuedBehindOtherOccupants: _ => recheck && transition == "queued",
            version: _ =>
            {
                if (recheck) return 7;
                recheck = true;
                switch (transition)
                {
                    case "terminal": h.Kernel.CancelGoal(h.Goal.Id, "Goal ended"); break;
                    case "live": h.HasLiveGate = true; break;
                    case "grouped": h.InGroupedGate = true; break;
                    case "landed": h.HasLanding = true; break;
                    case "head": h.Head = NewHead; break;
                }
                return 7;
            });
        h = fixture;
        Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        var submitted = new List<OperatorIntentRecord>();

        h.Host.ServiceTick(h.Kernel, onCaseGRegate: submitted.Add);

        Assert.True(recheck);
        Assert.Empty(submitted);
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
        var line = Assert.Single(File.ReadAllLines(h.ConductPath));
        var entry = JsonSerializer.Deserialize<ConductEventRecord>(line, Json);
        Assert.NotNull(entry);
        Assert.Equal("conductor-case-g", entry.EventKind);
        Assert.Equal(h.Goal.Id.Value, entry.GoalId);
        Assert.Contains($"kind=skip case=G candidate={StewardCaseGHarness.Sha} quiet-since={h.QuietSince:O} reason={reason}", entry.Detail);
        Assert.Equal(0, ConductorStewardCaseGTriggerTests.CountStoredTriggers(h));
    }

    [Xunit.Fact]
    public async Task Third_detection_on_one_head_raises_the_repeated_hold_and_a_new_head_releases_it()
    {
        using var h = new StewardCaseGHarness();
        var coordinator = Coordinator(h, CollaborationItemStore.ForDirectory(h.Root));
        void Apply(OperatorIntentRecord intent)
        {
            Assert.True(coordinator.ExecutePending(h.Kernel, h.Goal).MutatedGoalState);
            coordinator.CompletePersisted([h.Goal.Id]);
            Assert.Equal(OperatorIntentStatus.Applied, h.Intents.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            h.Host.ServiceTick(h.Kernel, onCaseGRegate: Apply);
            Assert.Null(h.Goal.CurrentHold);
            Assert.True(h.Kernel.BeginGoalAcceptanceVerification(h.Goal.Id, "Gate started again"));
            h.Clock.Advance(TimeSpan.FromMinutes(31));
        }
        var earlier = await h.Intents.ListForGoalAsync(h.Goal.Id.Value);
        Assert.Equal(2, earlier.Count);
        Assert.All(earlier, receipt => Assert.Equal(OperatorIntentStatus.Applied, receipt.Status));

        Assert.Contains(h.Goal.Id, h.Host.ServiceTick(h.Kernel));

        var hold = Assert.IsType<GoalHoldState>(h.Goal.CurrentHold);
        Assert.Equal("stranded-verifying-repeated", hold.State);
        Assert.Contains($"branch-head={h.Head}", hold.Blocker);
        Assert.All(earlier, receipt => Assert.Contains($"adjudicate-{receipt.Id}", hold.Blocker));
        foreach (var verb in new[] { " reopen-regate", " route --cause <cause>", " close", "park-goal", "abandon-goal" })
            Assert.Contains(verb, hold.Blocker);
        h.Host.ServiceTick(h.Kernel);
        Assert.Equal(hold, h.Goal.CurrentHold);
        Assert.Equal(earlier.Select(intent => intent.Id),
            (await h.Intents.ListForGoalAsync(h.Goal.Id.Value)).Select(intent => intent.Id));
        Assert.Single(File.ReadAllLines(h.ConductPath), line => line.Contains("kind=hold branch-head="));

        h.Head = NewHead;
        Assert.Contains(h.Goal.Id, h.Host.ServiceTick(h.Kernel, onCaseGRegate: Apply));

        Assert.Null(h.Goal.CurrentHold);
        Assert.Single(File.ReadAllLines(h.ConductPath), line => line.Contains("reason=new-candidate-head"));
        Assert.Equal(3, (await h.Intents.ListForGoalAsync(h.Goal.Id.Value)).Count);

        h.Head = StewardCaseGHarness.Sha;
        Assert.True(h.Kernel.BeginGoalAcceptanceVerification(h.Goal.Id, "Old candidate returned"));
        h.Clock.Advance(TimeSpan.FromMinutes(31));
        h.Host.ServiceTick(h.Kernel, onCaseGRegate: Apply);
        Assert.Equal(hold.Blocker, h.Goal.CurrentHold!.Blocker);
        Assert.Equal(3, (await h.Intents.ListForGoalAsync(h.Goal.Id.Value)).Count);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void Park_and_abandon_release_the_hold_during_the_goal_transition(bool park)
    {
        using var h = new StewardCaseGHarness();
        h.Kernel.ObserveGoalHold(h.Goal.Id, GoalHoldState.StrandedVerifyingRepeated,
            $"branch-head={h.Head} regates=first,second.", h.Clock.UtcNow, TimeSpan.MaxValue);
        Assert.NotNull(h.Goal.CurrentHold);

        if (park)
            h.Kernel.ParkGoal(h.Goal.Id, "Operator parked this candidate");
        else
            h.Kernel.CancelGoal(h.Goal.Id, "Operator abandoned this candidate");

        Assert.Equal(park ? GoalStatus.Parked : GoalStatus.Cancelled, h.Goal.Status);
        Assert.Null(h.Goal.CurrentHold);
    }

    [Xunit.Fact]
    public async Task Pending_case_G_trigger_is_closed_as_superseded_on_startup()
    {
        using var h = new StewardCaseGHarness();
        var detection = Assert.Single(h.CaseG.Detect(h.Goal, h.Clock.UtcNow));
        var pending = h.Triggers.Observe(detection);
        var historical = h.Triggers.Observe(detection with { CandidateSha = NewHead });
        h.Triggers.MarkServiced(historical.Key, "route-applied", "historic-intent");
        Assert.Equal("pending", pending.Status);
        h.Host.Enabled = false;

        h.Host.ServiceTick(h.Kernel);

        var closed = h.Triggers.Observe(detection);
        Assert.Equal("serviced", closed.Status);
        Assert.Equal("superseded", closed.Outcome);
        Assert.Equal(ConductorStewardTriggerKind.VerifyingWithoutLiveGate, closed.Trigger.Kind);
        Assert.Equal("route-applied", h.Triggers.Observe(historical.Trigger).Outcome);
        Assert.Equal("historic-intent", h.Triggers.Observe(historical.Trigger).IntentId);
        h.Host.ServiceTick(h.Kernel);
        Assert.Contains("kind=superseded case=G reason=superseded-by-conductor-regate",
            Assert.Single(File.ReadAllLines(h.ConductPath)));
        Assert.Empty(await h.Intents.ListForGoalAsync(h.Goal.Id.Value));
    }

    private static OperatorIntentCoordinator Coordinator(StewardCaseGHarness h, CollaborationItemStore decisions) =>
        new(h.Intents, utcNow: () => h.Clock.UtcNow, decisions: decisions, goalStateVersionResolver: _ => 7,
            evidenceResolver: new AdjudicationEvidenceResolver(h.Root), hasLiveAcceptanceAttempt: _ => h.HasLiveGate,
            goalHeadResolver: _ => h.Head);
}
