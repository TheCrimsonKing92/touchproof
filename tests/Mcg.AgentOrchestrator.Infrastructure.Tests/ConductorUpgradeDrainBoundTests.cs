using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class ConductorUpgradeDrainBoundTests
{
    [Theory]
    [InlineData(5, 4, 5)]
    [InlineData(4, 6, 6)]
    [InlineData(1, 1, 3)]
    [InlineData(120, 4, 30)]
    public void Select_WithEnoughSamples_ClampsTheLargerPercentile(int roundMinutes, int gateMinutes, int boundMinutes)
    {
        var result = ConductorUpgradeDrainBound.Select(null, Samples(roundMinutes), Samples(gateMinutes));

        Assert.Equal(TimeSpan.FromMinutes(boundMinutes), result.Bound);
        Assert.Equal(ConductorUpgradeDrainBound.Source.Measured, result.Source);
    }

    [Fact]
    public void Select_UsesNearestRankAndRetainsSubsecondPrecision()
    {
        var nineteenth = TimeSpan.FromMinutes(5) + TimeSpan.FromTicks(1234);
        TimeSpan[] rounds = [TimeSpan.FromHours(2), .. Samples(4, 18), nineteenth];

        var result = ConductorUpgradeDrainBound.Select(null, rounds, Samples(4));

        Assert.Equal(nineteenth, result.Bound);
        Assert.Equal(ConductorUpgradeDrainBound.Source.Measured, result.Source);
    }

    [Theory]
    [InlineData(19, 20)]
    [InlineData(20, 19)]
    [InlineData(0, 0)]
    public void Select_RequiresTwentyUsableSamplesInEachCategory(int roundCount, int gateCount)
    {
        TimeSpan[] rounds = [.. Samples(5, roundCount), TimeSpan.FromTicks(-1)];
        TimeSpan[] gates = [.. Samples(6, gateCount), TimeSpan.FromTicks(-1)];

        var result = ConductorUpgradeDrainBound.Select(null, rounds, gates);

        Assert.Equal(TimeSpan.FromMinutes(3), result.Bound);
        Assert.Equal(ConductorUpgradeDrainBound.Source.Default, result.Source);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(45)]
    public void Select_UsesOverrideWithoutApplyingMeasuredLimits(int overrideMinutes)
    {
        var capOverride = TimeSpan.FromMinutes(overrideMinutes);

        var result = ConductorUpgradeDrainBound.Select(capOverride, Samples(5), Samples(6));

        Assert.Equal(capOverride, result.Bound);
        Assert.Equal(ConductorUpgradeDrainBound.Source.Override, result.Source);
    }

    [Fact]
    public void Resolve_OnReadFailure_FallsBackAndPropagatesCancellation()
    {
        var kernel = new AgentOrchestratorKernel();

        var result = ConductorUpgradeDrainBound.Resolve(null, kernel, () => throw new IOException("ledger unavailable"));

        Assert.Equal(TimeSpan.FromMinutes(3), result.Bound);
        Assert.Equal(ConductorUpgradeDrainBound.Source.Default, result.Source);
        Assert.Throws<OperationCanceledException>(() =>
            ConductorUpgradeDrainBound.Resolve(null, kernel, () => throw new OperationCanceledException()));
    }

    [Fact]
    public void ReadGateDurationSamples_UsesUsableTerminalAttemptsOnce()
    {
        string[] rows =
        [
            """{"gateAttemptId":"a","observedAt":"2026-09-28T00:00:01Z","outcome":"failed","totalMs":1000.125}""",
            """{"gateAttemptId":"a","observedAt":"2026-09-28T00:00:00Z","outcome":"completed","totalMs":9000}""",
            """{"gateAttemptId":"b","outcome":"cancelled","totalMs":0}""",
            """{"gateAttemptId":"c","outcome":"faulted","totalMs":500}""",
            """{"gateAttemptId":"d","outcome":"running","totalMs":1000}""",
            """{"gateAttemptId":"e","outcome":"completed"}""",
            """{"gateAttemptId":"f","outcome":"completed","totalMs":-1}""",
            """{"gateAttemptId":"g","outcome":"completed","totalMs":1e20}""",
            """{"gateAttemptId":"h","outcome":"completed","totalMs":"NaN"}""",
            """{"outcome":"completed","totalMs":1000}""",
            "{" // A partially written line must leave the valid attempts usable.
        ];

        var durations = ConductorUpgradeDrainBound.ReadGateDurationSamples(rows);

        Assert.Equal(new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(500), TimeSpan.FromTicks(10_001_250) },
            durations.Order());
    }

    private static IEnumerable<TimeSpan> Samples(int minutes, int count = 20) =>
        Enumerable.Repeat(TimeSpan.FromMinutes(minutes), count);
}
