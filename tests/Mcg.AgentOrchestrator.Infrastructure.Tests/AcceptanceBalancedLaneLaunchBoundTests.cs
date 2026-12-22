using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: pure packing inputs and uniquely owned replay artifacts.
public sealed class AcceptanceBalancedLaneLaunchBoundTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pack_BindingCapSeparatesEqualSecondsHeavyAndLightUnits(bool useCollection)
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.F", null), new("Fixture.I", null), new("Fixture.L", null)];
        var medians = new Dictionary<string, double> { ["Fixture.F"] = 300, ["Fixture.I"] = 100, ["Fixture.L"] = 100 };
        var costs = new List<string> { SummaryLine("Fixture.L", 100) };
        if (useCollection)
        {
            classes = [.. classes, new("Fixture.H", "Shared"), new("Fixture.H2", "Shared")];
            medians.Add("Fixture.H", 50);
            medians.Add("Fixture.H2", 50);
            costs.AddRange([SummaryLine("Fixture.H", 500), SummaryLine("Fixture.H2", 500)]);
        }
        else
        {
            classes = [.. classes, new("Fixture.H", null)];
            medians.Add("Fixture.H", 100);
            costs.Add(SummaryLine("Fixture.H", 1000));
        }

        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 3 };
        var legacy = AcceptanceBalancedLanePacker.Pack(classes, medians, settings);
        var aware = AcceptanceBalancedLanePacker.Pack(classes, medians, settings,
            launchCosts: AcceptanceClassLaunchCosts.Parse(costs));

        Assert.Contains("Fixture.H", legacy.Lanes[1].Members);
        Assert.Contains("Fixture.L", legacy.Lanes[1].Members);
        Assert.Equal(useCollection ? ["Fixture.H", "Fixture.H2"] : new[] { "Fixture.H" }, aware.Lanes[1].Members);
        Assert.Equal(["Fixture.I", "Fixture.L"], aware.Lanes[2].Members);
    }

    [Fact]
    public void Pack_NoCappedLaneKeepsCurrentWall_UsesOriginalRanking()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.A", null), new("Fixture.B", null), new("Fixture.C", null)];
        var medians = new Dictionary<string, double> { ["Fixture.A"] = 300, ["Fixture.B"] = 200, ["Fixture.C"] = 150 };
        var costs = AcceptanceClassLaunchCosts.Parse([SummaryLine("Fixture.B", 1000), SummaryLine("Fixture.C", 100)]);
        var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, new() { LaneCount = 2 }, launchCosts: costs);

        // Adding C to the only lane within the cap would raise the wall from 300 to 450.
        Assert.Equal(["Fixture.B", "Fixture.C"], layout.Lanes[1].Members);
        Assert.Equal(350, layout.Lanes.Max(lane => lane.PredictedWallSeconds));
    }

    [Fact]
    public void Pack_WithoutPositiveLaunchCosts_MatchesLegacyOrderedLanes()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Tests.Z", null), new("Tests.A", null),
            new("Tests.B", "shared"), new("Tests.C", "shared")];
        var medians = classes.ToDictionary(item => item.FullName, _ => 10d);
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 2 };
        var legacy = AcceptanceBalancedLanePacker.Pack(classes, medians, settings);

        // Fixed mapping from the pre-launch packer, including collection member order.
        Assert.Equal(["Balanced 1", "Balanced 2"], legacy.Lanes.Select(lane => lane.Name));
        Assert.Equal(["Tests.B", "Tests.C"], legacy.Lanes[0].Members);
        Assert.Equal(["Tests.A", "Tests.Z"], legacy.Lanes[1].Members);
        AcceptanceClassLaunchCosts?[] equivalentCosts = [null, AcceptanceClassLaunchCosts.Parse([]),
            AcceptanceClassLaunchCosts.Parse([SummaryLine("Tests.Z", 0), SummaryLine("Unmeasured.Class", 2000)])];
        foreach (var costs in equivalentCosts)
        {
            var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, settings, launchCosts: costs);
            Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(layout));
        }
    }

    [Fact]
    public void Pack_LaunchFloorAboveWallModel_ReportsSummedSerializedLaunchSeconds()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.A", "Shared"), new("Fixture.B", "Shared"),
            new("Fixture.C", null)];
        var medians = new Dictionary<string, double> { ["Fixture.A"] = 10, ["Fixture.B"] = 20, ["Fixture.C"] = 5 };
        var costs = AcceptanceClassLaunchCosts.Parse(
            [SummaryLine("Fixture.A", 0, 30_000), SummaryLine("Fixture.B", 0, 45_000), SummaryLine("Fixture.C", 0, 5_000)]);

        var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, new() { LaneCount = 1 }, launchCosts: costs);

        var lane = Assert.Single(layout.Lanes);
        Assert.Equal(35, lane.PredictedSeconds);
        Assert.Equal([30d, 5d], lane.Units.Select(unit => unit.PredictedSeconds));
        Assert.Equal(80, lane.PredictedWallSeconds);
        Assert.Equal(classes.Sum(item => costs.SerializedLaunchSecondsFor(item.FullName)), lane.PredictedWallSeconds);
    }

    [Fact]
    public void Pack_LaunchFloorRanking_SeparatesEqualSecondsHeavyCreateClass()
    {
        var (capOnly, floorAware, _) = PackRankingFixture();

        // Both candidate lanes can take L under the count cap (200 of 400 launches each).
        Assert.Equal(["Fixture.H", "Fixture.L"], capOnly.Lanes[1].Members);
        Assert.Equal(["Fixture.H"], floorAware.Lanes[1].Members);
        Assert.Equal(["Fixture.I", "Fixture.L"], floorAware.Lanes[2].Members);
        Assert.Equal([300d, 290d, 200d], floorAware.Lanes.Select(lane => lane.PredictedWallSeconds));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Pack_ZeroCreateTimeLaunchCosts_MatchesNoCostLayoutBytes(int launches)
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.A", null), new("Fixture.B", null)];
        var medians = classes.ToDictionary(item => item.FullName, _ => 10d);
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 1 };
        var noCosts = AcceptanceBalancedLanePacker.Pack(classes, medians, settings);
        var expected = JsonSerializer.SerializeToUtf8Bytes(noCosts);
        var zeroCreate = AcceptanceClassLaunchCosts.Parse(classes.Select(item => SummaryLine(item.FullName, launches, 0)));
        AcceptanceClassLaunchCosts?[] equivalentCosts = [null, AcceptanceClassLaunchCosts.Empty, zeroCreate];

        foreach (var costs in equivalentCosts)
        {
            var layout = AcceptanceBalancedLanePacker.Pack(classes, medians, settings, launchCosts: costs);
            Assert.Equal(expected, JsonSerializer.SerializeToUtf8Bytes(layout));
        }

        var positiveCreate = AcceptanceClassLaunchCosts.Parse(
            classes.Select(item => SummaryLine(item.FullName, launches, 15_000)));
        var withFloor = AcceptanceBalancedLanePacker.Pack(classes, medians, settings, launchCosts: positiveCreate);
        Assert.Equal(30, Assert.Single(withFloor.Lanes).PredictedWallSeconds);
    }

    [Fact]
    public void Pack_LaunchFloorPlan_MaxWallNoWorseThanCapOnlyPlanWithFloor()
    {
        var (capOnly, floorAware, costs) = PackRankingFixture();

        // Pin the pre-floor placement and measure both plans with the same launch floor.
        Assert.Equal(["Fixture.F"], capOnly.Lanes[0].Members);
        Assert.Equal(["Fixture.H", "Fixture.L"], capOnly.Lanes[1].Members);
        Assert.Equal(["Fixture.I"], capOnly.Lanes[2].Members);
        // For this one-slot fixture, the model wall equals each lane's summed class seconds.
        double WallWithFloor(AcceptanceBalancedLanePrediction lane) =>
            Math.Max(lane.PredictedSeconds, lane.Members.Sum(costs.SerializedLaunchSecondsFor));

        var baselineMaxWall = capOnly.Lanes.Max(WallWithFloor);
        var actualMaxWall = floorAware.Lanes.Max(WallWithFloor);
        Assert.Equal(319, baselineMaxWall);
        Assert.Equal(actualMaxWall, floorAware.Lanes.Max(lane => lane.PredictedWallSeconds));
        Assert.True(actualMaxWall <= baselineMaxWall);
    }

    [Fact]
    public void ReadFiles_MissingDuplicateAndMalformedInputs_RetainsValidClassTotals()
    {
        var root = Directory.CreateTempSubdirectory("launch-costs-");
        try
        {
            var first = Path.Combine(root.FullName, "first.launch-lock-summary.txt");
            var second = Path.Combine(root.FullName, "second.launch-lock-summary.txt");
            File.WriteAllLines(first,
            [
                "LAUNCH_LOCK_SUMMARY pid=1 launches=99",
                "LAUNCH_LOCK_BY_CLASS pid=1 launches=99 create_ms_total=1000",
                SummaryLine("", 99),
                SummaryLine("(none)", 99),
                SummaryLine("Fixture.A", -1),
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=1.5 create_ms_total=1000",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=x create_ms_total=1000",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=99 create_ms_total=NaN",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=99 create_ms_total=-1",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=99 create_ms_total=abc",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=99",
                "LAUNCH_LOCK_BY_CLASS class=Fixture.A launches=99 launches=1 create_ms_total=1000",
                " " + SummaryLine("Fixture.A", 99),
                "",
                SummaryLine("Fixture.A", 3, 1250.5),
            ]);
            File.WriteAllLines(second, [SummaryLine("Fixture.A", 2, 749.5), SummaryLine("Fixture.a", 1, 500)]);
            var costs = AcceptanceClassLaunchCosts.ReadFiles([first, Path.Combine(root.FullName, "missing.txt"),
                Path.Combine(root.FullName, ".", Path.GetFileName(first)), second]);

            Assert.Equal(5m, costs.LaunchesFor("Fixture.A"));
            Assert.Equal(2, costs.SerializedLaunchSecondsFor("Fixture.A"));
            Assert.Equal(1m, costs.LaunchesFor("Fixture.a"));
            Assert.Equal(0.5, costs.SerializedLaunchSecondsFor("Fixture.a"));
            Assert.Equal(0m, costs.LaunchesFor("(none)"));
            Assert.Equal(0m, costs.LaunchesFor(""));
            Assert.Equal(0, costs.SerializedLaunchSecondsFor("Fixture.Missing"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Replay_ThreeHeavyRecordedLanes_BoundsLaunchesWithoutRaisingWall()
    {
        var root = Directory.CreateTempSubdirectory("launch-replay-");
        try
        {
            // Class numbers set ordinal placement order. Historically lanes 4, 6 and 8
            // hosted the 4,000-launch classes. Each lighter class launched 750 times.
            int[][] recordedRanks =
            [
                [0, 4, 5, 6], [7, 8, 12, 14], [15, 16, 21, 22], [1, 2, 3, 9, 10],
                [23, 24, 28], [11, 13, 17, 18, 19, 20], [29, 30, 31], [25, 26, 27],
            ];
            const string receiptsPath = "gate-lane-receipts.jsonl";
            var receipts = new List<string>();
            var lanes = new List<AcceptanceBalancedLaneReplay.LaneInput>();
            var recordedLaunches = new List<long>();
            for (var index = 0; index < recordedRanks.Length; index++)
            {
                var lane = $"Balanced {index + 1}";
                var trxFile = $"lane{index + 1}.trx";
                var classes = recordedRanks[index].Select(rank => $"Fixture.C{rank:D2}").ToArray();
                var launchesPerClass = index is 3 or 5 or 7 ? 4000 : 750;
                var trx = Path.Combine(root.FullName, trxFile);
                WriteLaneArtifacts(trx, classes, launchesPerClass);
                receipts.Add(JsonSerializer.Serialize(new { lane, wall_ms = classes.Length * 60_000, slot_count = 1 }));
                lanes.Add(new(lane, [trxFile]));
                recordedLaunches.Add(classes.Length * launchesPerClass);
            }
            File.WriteAllLines(Path.Combine(root.FullName, receiptsPath), receipts);
            var manifest = Path.Combine(root.FullName, "gate.json");
            var gate = new AcceptanceBalancedLaneReplay.GateInput("synthetic-launch-skew", receiptsPath, lanes.ToArray());
            File.WriteAllText(manifest, JsonSerializer.Serialize(gate, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var replay = new AcceptanceBalancedLaneReplay().Read(manifest);

            Assert.True(recordedLaunches[3] + recordedLaunches[5] + recordedLaunches[7] >= 0.75 * recordedLaunches.Sum());
            Assert.Equal(lanes.Select(lane => lane.Name), replay.PlannedLanes.Select(lane => lane.Lane));
            Assert.Equal((decimal)recordedLaunches.Sum(), replay.PlannedLanes.Sum(lane => lane.Launches));
            Assert.True(replay.PlannedLanes.Max(lane => lane.Launches) <= 1.25m * replay.PlannedLanes.Average(lane => lane.Launches));
            Assert.Equal(240, replay.LaunchUnawareMaxPredictedWallSeconds);
            Assert.Equal(replay.PlannedLanes.Max(lane => lane.PredictedWallSeconds), replay.NewMaxPredictedWallSeconds);
            Assert.True(replay.NewMaxPredictedWallSeconds <= replay.LaunchUnawareMaxPredictedWallSeconds);
        }
        finally { root.Delete(recursive: true); }
    }

    private static (AcceptanceBalancedLaneLayout CapOnly, AcceptanceBalancedLaneLayout FloorAware,
        AcceptanceClassLaunchCosts Costs) PackRankingFixture()
    {
        AcceptanceTestClassDescriptor[] classes = [new("Fixture.F", null), new("Fixture.H", null),
            new("Fixture.I", null), new("Fixture.L", null)];
        var medians = new Dictionary<string, double>
            { ["Fixture.F"] = 300, ["Fixture.H"] = 100, ["Fixture.I"] = 100, ["Fixture.L"] = 100 };
        var settings = new AcceptanceBalancedLanePoolSettings { LaneCount = 3 };
        var capOnlyCosts = AcceptanceClassLaunchCosts.Parse(
            [SummaryLine("Fixture.F", 400, 0), SummaryLine("Fixture.H", 100, 0),
                SummaryLine("Fixture.I", 100, 0), SummaryLine("Fixture.L", 100, 0)]);
        var costs = AcceptanceClassLaunchCosts.Parse(
            [SummaryLine("Fixture.F", 400, 0), SummaryLine("Fixture.H", 100, 290_000),
                SummaryLine("Fixture.I", 100, 0), SummaryLine("Fixture.L", 100, 29_000)]);

        return (AcceptanceBalancedLanePacker.Pack(classes, medians, settings, launchCosts: capOnlyCosts),
            AcceptanceBalancedLanePacker.Pack(classes, medians, settings, launchCosts: costs), costs);
    }

    private static string SummaryLine(string className, long launches, double createMilliseconds = 1000) =>
        FormattableString.Invariant($"LAUNCH_LOCK_BY_CLASS pid=1 class={className} launches={launches} create_ms_total={createMilliseconds:F3} by_entry=GitCli:1");

    private static void WriteLaneArtifacts(string trx, string[] classes, long launchesPerClass)
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definitions = classes.Select(name => new XElement("UnitTest", new XAttribute("id", name),
            new XElement("TestMethod", new XAttribute("className", name), new XAttribute("name", "Test"))));
        var results = classes.Select((name, index) => new XElement("UnitTestResult", new XAttribute("testId", name),
            new XAttribute("outcome", "Passed"), new XAttribute("duration", "00:01:00"),
            new XAttribute("startTime", start.AddMinutes(index).ToString("O", CultureInfo.InvariantCulture)),
            new XAttribute("endTime", start.AddMinutes(index + 1).ToString("O", CultureInfo.InvariantCulture))));
        new XElement("TestRun", new XElement("TestDefinitions", definitions), new XElement("Results", results),
            new XElement("ResultSummary", new XAttribute("outcome", "Completed"),
                new XElement("Counters", new XAttribute("total", classes.Length), new XAttribute("executed", classes.Length),
                    new XAttribute("notExecuted", 0)))).Save(trx);
        File.WriteAllLines(LaneSlotTimingReader.PathFor(trx), classes.Select(name => JsonSerializer.Serialize(new
        {
            test_name = name + ".Test", wait_ms = 0, held_ms = 60_000, slot_count = 1, process_id = 1,
        })));
        File.WriteAllLines(Path.ChangeExtension(trx, ".launch-lock-summary.txt"),
            classes.Select(name => SummaryLine(name, launchesPerClass)));
    }
}
