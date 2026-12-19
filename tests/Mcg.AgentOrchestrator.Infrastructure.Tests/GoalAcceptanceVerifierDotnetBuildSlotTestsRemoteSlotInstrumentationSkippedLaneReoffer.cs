using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;
using Scenario = global::GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteSlotInstrumentation.Scenario;

// Parallel safe: private roots and overrides, with a stable-slot lease for each scenario.
[Xunit.Collection(TestCollections.GoalAcceptanceRemoteExecutorSlots)]
[Xunit.Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GoalAcceptanceVerifierDotnetBuildSlotTestsRemoteSlotInstrumentationSkippedLaneReoffer
{
    [Fact]
    public async Task SkippedLaneReofferedIntoFreedSlotWhenAdmittedLaneReleasesFirst()
    {
        using var admittedLaneReleased = new ManualResetEventSlim();
        using var scenario = new Scenario(3, shadow: true) { HoldRemoteCompletionUntilLocalFallback = false };
        var transport = scenario.TestOverrides.RemoteLaneTransportRunnerForTests!;
        var firstStatusPoll = 0;
        scenario.TestOverrides.RemoteLaneTransportRunnerForTests = (args, directory, bound, token) =>
        {
            // The first status poll belongs to the admitted lane. Its handle is abandoned after
            // the coordinator releases the slot (RemoteLaneCoordinator.cs:460-461).
            if (args.Any(arg => arg.EndsWith("/status.json", StringComparison.Ordinal)) &&
                Interlocked.Exchange(ref firstStatusPoll, 1) == 0)
                token.Register(admittedLaneReleased.Set);
            return transport(args, directory, bound, token);
        };

        WaitOnFirstSkip(scenario, admittedLaneReleased, "admitted lane slot release before reoffer");
        var result = await scenario.RunAsync();

        Assert.True(result.Passed, JsonSerializer.Serialize(result.Checks));
        var rows = scenario.Health();
        AssertSkippedOffer(scenario, rows);
        Assert.Equal(new[] { scenario.Lane(0), scenario.Lane(1) },
            rows.Where(row => row.Outcome == RemoteLaneOutcomeCode.Accepted).Select(row => row.Lane).Order());
        Assert.Equal(2, Assert.Single(scenario.LocalStarts));
    }

    [Fact]
    public async Task SkippedLaneFallsBackLocallyOnceWhileHoldParksAdmittedLane()
    {
        using var scenario = new Scenario(3, shadow: true);
        WaitOnFirstSkip(scenario, scenario.WaitingForLocalFallback, "admitted lane holding its slot until local fallback");
        var result = await scenario.RunAsync();

        Assert.True(result.Passed, JsonSerializer.Serialize(result.Checks));
        var rows = scenario.Health();
        AssertSkippedOffer(scenario, rows);
        Assert.Equal(scenario.Lane(0), Assert.Single(rows, row => row.Outcome == RemoteLaneOutcomeCode.Accepted).Lane);
        Assert.Equal(new[] { 1, 2 }, scenario.LocalStarts.Order());
    }

    private static void WaitOnFirstSkip(Scenario scenario, ManualResetEventSlim signal, string expectedEvent)
    {
        scenario.TestOverrides.OnRemoteLaneOutcomeForTests = (lane, outcome) =>
        {
            if (lane == scenario.Lane(1) && outcome == RemoteLaneOutcomeCode.OfferSkippedNoExecutor &&
                !signal.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException($"Missing event: {expectedEvent}");
        };
    }

    private static void AssertSkippedOffer(Scenario scenario, IReadOnlyList<RemoteExecutorHealthRecord> rows)
    {
        var skipped = Assert.Single(rows, row => row.Outcome == RemoteLaneOutcomeCode.OfferSkippedNoExecutor);
        Assert.Equal(scenario.Lane(1), skipped.Lane);
        var skippedEvent = Assert.Single(scenario.Events, line => line.StartsWith("REMOTE_LANE ", StringComparison.Ordinal) &&
            line.Contains(" outcome=offer-skipped-no-executor ", StringComparison.Ordinal));
        Assert.Contains($" lane=\"{skipped.Lane}\" attempt={skipped.GateAttemptId} ", skippedEvent, StringComparison.Ordinal);
    }
}
