using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: reads a committed fixture and uses local predictions.
public sealed class AcceptanceLaneWallModelReplayAccuracyTests
{
    private const double QuartileTolerance = 1e-6;

    [Fact]
    public void Replay_ImprovesTailAccuracyAcrossAllMeasuredLanes()
    {
        var lanes = LoadReplayLanes();
        Assert.Equal(41, lanes.Length);

        var current = Summarize(lanes.Select(lane => lane.ActualWallSeconds /
            new AcceptanceLaneWallModel(lane.SlotCount).Predict(lane.Units)));
        var legacy = Summarize(lanes.Select(lane => lane.ActualWallSeconds /
            PredictLegacy(lane.Units, lane.SlotCount)));
        var diagnostic = $"Actual/predicted wall ratios (p25, p50, p75, p90): current {current}, legacy {legacy}.";

        Assert.True(current.P50 is >= 0.9 and <= 1.1, diagnostic);
        Assert.True(current.P90 < 1.5, diagnostic);
        Assert.True(legacy.P50 is >= 1.0 and <= 1.2, diagnostic);
        Assert.True(legacy.P90 > 2.0, diagnostic);
        Assert.True(Math.Abs(current.P25 - 0.6400335781741869) <= QuartileTolerance, diagnostic);
        Assert.True(Math.Abs(current.P75 - 1.156489315360897) <= QuartileTolerance, diagnostic);
        Assert.True(Math.Abs(legacy.P25 - 0.7156949764399622) <= QuartileTolerance, diagnostic);
        Assert.True(Math.Abs(legacy.P75 - 1.341616458027659) <= QuartileTolerance, diagnostic);
    }

    [Fact]
    public void Replay_ReferenceLaneAndRepresentativeSlotFreeWorkUseSerialCapacity()
    {
        var lane = Assert.Single(LoadReplayLanes(), item =>
            item.Gate.StartsWith("9ee8f119-", StringComparison.Ordinal) && item.Lane == "Balanced selected 10");
        Assert.Equal(10, lane.Units.Length);
        Assert.Equal(707, Math.Round(lane.Units.Sum(unit => unit.SerialSeconds)));
        Assert.Equal(306.7, lane.ActualWallSeconds);
        Assert.InRange(new AcceptanceLaneWallModel(lane.SlotCount).Predict(lane.Units), 150, 460);

        var slotFree = Enumerable.Repeat(new AcceptanceLaneWallModel.Unit(50, 0, false), 4).ToArray();
        Assert.True(new AcceptanceLaneWallModel(2).Predict(slotFree) > 50);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 5)]
    [InlineData(2, 1)]
    [InlineData(2, 5)]
    public void Predict_MatchesLegacyWhenSlotHeldCapacityDominates(int slotCount, int unitCount)
    {
        var units = Enumerable.Repeat(new AcceptanceLaneWallModel.Unit(50, 50, false), unitCount).ToArray();
        Assert.Equal(PredictLegacy(units, slotCount), new AcceptanceLaneWallModel(slotCount).Predict(units));
    }

    [Fact]
    public void Predict_AddsRunAloneWorkToSerialCapacity()
    {
        var model = new AcceptanceLaneWallModel(2);
        var parallel = Enumerable.Repeat(new AcceptanceLaneWallModel.Unit(50, 0, false), 10).ToArray();
        AcceptanceLaneWallModel.Unit[] runAlone = [new(20, 20, true), new(10, 10, true)];

        Assert.Equal(0, model.Predict([]));
        Assert.Equal(30, model.Predict(runAlone));
        Assert.Equal(30 + 500 / 2.9, model.Predict([.. parallel, .. runAlone]));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1d)]
    public void Predict_RejectsInvalidSerialAndSlotHeldMeasurements(double invalidSeconds)
    {
        var model = new AcceptanceLaneWallModel(2);
        Assert.Throws<ArgumentException>(() => model.Predict([new(invalidSeconds, 0, false)]));
        Assert.Throws<ArgumentException>(() => model.Predict([new(1, invalidSeconds, false)]));
    }

    private static ReplayLane[] LoadReplayLanes()
    {
        var path = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "tests",
            "Mcg.AgentOrchestrator.Infrastructure.Tests", "Fixtures", "lane-wall-replay-fixture-2026-12-14.json");
        using var stream = File.OpenRead(path);
        using var fixture = JsonDocument.Parse(stream);
        return fixture.RootElement.GetProperty("lanes").EnumerateArray().Select(lane => new ReplayLane(
            Assert.IsType<string>(lane.GetProperty("gate").GetString()),
            Assert.IsType<string>(lane.GetProperty("lane").GetString()),
            lane.GetProperty("actualWallSeconds").GetDouble(),
            lane.GetProperty("slotCount").GetInt32(),
            lane.GetProperty("units").EnumerateArray().Select(unit => new AcceptanceLaneWallModel.Unit(
                unit.GetProperty("serialSeconds").GetDouble(),
                unit.GetProperty("slotHeldSeconds").Deserialize<double?>(),
                unit.GetProperty("runsAlone").GetBoolean())).ToArray())).ToArray();
    }

    private static double PredictLegacy(AcceptanceLaneWallModel.Unit[] units, int slotCount)
    {
        var parallel = units.Where(unit => !unit.RunsAlone).ToArray();
        var alone = units.Where(unit => unit.RunsAlone).Sum(unit => unit.SerialSeconds);
        var longest = parallel.Select(unit => unit.SerialSeconds).DefaultIfEmpty(0).Max();
        var held = parallel.Sum(unit => unit.SlotHeldSeconds ?? unit.SerialSeconds);
        return alone + Math.Max(longest, held / slotCount);
    }

    private static (double P25, double P50, double P75, double P90) Summarize(IEnumerable<double> ratios)
    {
        var sorted = ratios.Order().ToArray();
        return (Percentile(0.25), Percentile(0.50), Percentile(0.75), Percentile(0.90));

        // Nearest-rank percentiles, as in OwnerDigestReport.
        double Percentile(double proportion) => sorted[(int)Math.Ceiling(sorted.Length * proportion) - 1];
    }

    private sealed record ReplayLane(string Gate, string Lane, double ActualWallSeconds, int SlotCount,
        AcceptanceLaneWallModel.Unit[] Units);
}
