using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: every harness owns its databases and logs and uses an in-process model.
public sealed class StewardSupersededTriggerRecurrenceTests
{
    [Xunit.Fact]
    public async Task Superseded_trigger_recurring_with_later_dispatch_start_is_inspected_and_routed()
    {
        using var harness = new StewardHarness("B");
        var store = OpenStore(harness);
        var original = await SupersedePlannerRoundAsync(harness);
        var superseded = store.Observe(original);
        AssertSuperseded(superseded, original.OccurredAt);

        var laterStart = original.OccurredAt.AddMinutes(1).ToOffset(TimeSpan.FromHours(-4));
        var recurrence = RecordPlannerFailure(harness, laterStart);
        Xunit.Assert.Equal(original.Identity, recurrence.Identity);
        await CompleteRoundAsync(harness);
        harness.Host.ServiceTick(harness.Kernel);

        var intent = Xunit.Assert.Single(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        Xunit.Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        var routed = store.Observe(original);
        Xunit.Assert.Equal(superseded.Key, routed.Key);
        Xunit.Assert.Equal("route-submitted", routed.Outcome);
        Xunit.Assert.Equal(intent.Id, routed.IntentId);
        Xunit.Assert.Equal(laterStart, routed.FirstOccurrence);
        Xunit.Assert.Equal(laterStart, routed.Trigger.OccurredAt);
        Xunit.Assert.Equal(2, harness.Model.Calls);
    }

    [Xunit.Theory]
    [Xunit.InlineData(0)]
    [Xunit.InlineData(-1)]
    public async Task Superseded_trigger_observed_again_with_same_dispatch_start_stays_serviced_without_route(
        int startDeltaSeconds)
    {
        using var harness = new StewardHarness("B");
        var store = OpenStore(harness);
        var original = await SupersedePlannerRoundAsync(harness);

        var repeatedStart = original.OccurredAt.AddSeconds(startDeltaSeconds).ToOffset(TimeSpan.FromHours(4));
        var repeated = RecordPlannerFailure(harness, repeatedStart);
        Xunit.Assert.Equal(original.Identity, repeated.Identity);
        harness.Host.ServiceTick(harness.Kernel);
        harness.Host.ServiceTick(harness.Kernel);

        Xunit.Assert.Null(harness.Host.CurrentRound);
        Xunit.Assert.Equal(1, harness.Model.Calls);
        Xunit.Assert.Empty(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        AssertSuperseded(store.Observe(repeated), original.OccurredAt);
    }

    [Xunit.Fact]
    public async Task Recurrence_after_applied_steward_route_raises_owner_question_once_without_new_route()
    {
        using var harness = new StewardHarness("B");
        var store = OpenStore(harness);
        var original = await SupersedePlannerRoundAsync(harness);
        var routedTrigger = RecordPlannerFailure(harness, original.OccurredAt.AddMinutes(1));
        await CompleteRoundAsync(harness);
        harness.Host.ServiceTick(harness.Kernel);
        var submitted = Xunit.Assert.Single(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        var routed = store.Observe(routedTrigger);
        Xunit.Assert.Equal(submitted.Id, routed.IntentId);
        store.MarkRouteApplied(routed.Key);
        Xunit.Assert.Equal("route-applied", store.Observe(routedTrigger).Outcome);

        RetryPlanner(harness);
        RecordPlannerFailure(harness, routedTrigger.OccurredAt.AddMinutes(1));
        harness.Host.ServiceTick(harness.Kernel);
        harness.Host.ServiceTick(harness.Kernel);

        Xunit.Assert.Single(File.ReadLines(harness.ConductPath), line =>
        {
            using var entry = JsonDocument.Parse(line);
            return entry.RootElement.GetProperty("eventKind").GetString() == "goal-escalation" &&
                entry.RootElement.GetProperty("detail").GetString()!
                    .Contains("recurred after a Steward retry", StringComparison.Ordinal);
        });
        var serviced = store.Observe(routedTrigger);
        Xunit.Assert.Equal("route-applied", serviced.Outcome);
        Xunit.Assert.True(serviced.RepeatQuestionRaised);
        Xunit.Assert.Equal(submitted.Id,
            Xunit.Assert.Single(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value)).Id);
        Xunit.Assert.Null(harness.Host.CurrentRound);
        Xunit.Assert.Equal(2, harness.Model.Calls);
    }

    private static ConductorStewardTriggerStore OpenStore(StewardHarness harness) =>
        new(Path.Combine(harness.Root, "steward-triggers.db"));

    private static async Task<ConductorStewardTrigger> SupersedePlannerRoundAsync(StewardHarness harness)
    {
        StewardHarvestFixture.SeedPlannerFailure(harness);
        var original = Xunit.Assert.Single(new ConductorStewardTriggerDetector().Detect(harness.Goal));
        Xunit.Assert.Equal(ConductorStewardTriggerKind.PlannerOutputContractRejected, original.Kind);
        harness.Model.Reply(StewardHarvestFixture.Route(harness));
        await CompleteRoundAsync(harness);
        RetryPlanner(harness);
        harness.Host.ServiceTick(harness.Kernel);
        Xunit.Assert.Contains("kind=no-action case=B reason=trigger-superseded", File.ReadAllText(harness.ConductPath));
        Xunit.Assert.Empty(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        return original;
    }

    private static async Task CompleteRoundAsync(StewardHarness harness)
    {
        harness.Host.ServiceTick(harness.Kernel);
        var round = harness.Host.CurrentRound;
        Xunit.Assert.NotNull(round);
        await round.WaitAsync(TimeSpan.FromMinutes(1));
    }

    private static void RetryPlanner(StewardHarness harness) =>
        harness.Kernel.RetryTaskWithAuthoritativeFeedback(harness.Goal.Id, harness.Task.Id,
            "Retry after correcting the Planner output", RetryCause.ContractClarification);

    private static ConductorStewardTrigger RecordPlannerFailure(StewardHarness harness, DateTimeOffset startedAt)
    {
        harness.Kernel.RecordTaskDispatch(harness.Goal.Id, harness.Task.Id,
            new TaskDispatchRecord("test-worker", "test.exe", harness.Root, startedAt.AddMilliseconds(-500),
                BaseCommit: StewardHarness.Sha));
        harness.Kernel.RecordTaskVerification(harness.Goal.Id, harness.Task.Id,
            new TaskVerificationRecord("test.exe", harness.Root, 1,
                "WORKER_RESULT: files: none END_WORKER_RESULT", "rule=planner-output-contract-rejected",
                startedAt.AddSeconds(1), WorkerResultPresent: true, DispatchStartedAt: startedAt,
                CompletionVerdictRule: "planner-output-contract-rejected"));
        harness.Kernel.ReportTaskProgress(harness.Goal.Id, harness.Task.Id, WorkTaskStatus.Failed, "failed");
        var trigger = Xunit.Assert.Single(new ConductorStewardTriggerDetector().Detect(harness.Goal));
        Xunit.Assert.Equal(startedAt, trigger.OccurredAt);
        return trigger;
    }

    private static void AssertSuperseded(ConductorStewardStoredTrigger stored, DateTimeOffset startedAt)
    {
        Xunit.Assert.Equal("serviced", stored.Status);
        Xunit.Assert.Equal("trigger-superseded", stored.Outcome);
        Xunit.Assert.Equal(startedAt, stored.FirstOccurrence);
        Xunit.Assert.Equal(startedAt, stored.Trigger.OccurredAt);
    }
}
