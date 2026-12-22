using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its ledger path and console capture is routed through AsyncLocal.
public sealed class GateStatsHostTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "gate-stats-host", Guid.NewGuid().ToString("N"));
    private string StorePath => GateHostSampleLedger.ResolveStorePath(root);

    [Fact]
    public void HostStore_ReportsEveryGateCellAndMatchesJson()
    {
        var writerLines = WriteFromLedger();
        WriteStore([.. writerLines, "{broken", Summary("g2", """
            "committedBytes":{"peak":200,"p95":175},
            "futureCounter":{"peak":18446744073709551615,"p95":9007199254740993},
            "peakJobBytes":{"peak":40,"p95":35}
            """, outcome: "cancelled", launchRate: "1.25")]);

        var lines = Lines(Dispatch());
        Assert.Equal(new[]
        {
            "attemptId=g2\toutcome=cancelled\tsampleCount=12\tlaunchesPerSecond=1.25\tcommittedBytes.peak=200\tcommittedBytes.p95=175\tfutureCounter.peak=18446744073709551615\tfutureCounter.p95=9007199254740993\tpeakJobBytes.peak=40\tpeakJobBytes.p95=35\tkernelCoreSeconds=-\twide-cpu-read-window-count=unavailable",
            "attemptId=g1\toutcome=completed\tsampleCount=1\tlaunchesPerSecond=-\tbusyMillicores.peak=1250\tbusyMillicores.p95=1250\tcommitLimitBytes.peak=1000\tcommitLimitBytes.p95=1000\tcommittedBytes.peak=150\tcommittedBytes.p95=150\tkernelCoreSeconds=-\twide-cpu-read-window-count=0",
            "resource=busyCores\tstatus=unavailable",
            "resource=committedBytes\tstatus=available\tB=160\tD=40\tC=1000\tlimit=800\tpredictedUsage=240\theadroom=560",
            "resource=spawnLatency\tstatus=unavailable",
            "binding=committedBytes",
            "skipped=1",
            "total-wide-cpu-read-window-count=0"
        }, lines);

        using var json = JsonDocument.Parse(Dispatch("--json"));
        var report = json.RootElement;
        Assert.Collection(report.GetProperty("gates").EnumerateArray(),
            gate => AssertGate(gate, "g2", "cancelled", 12, 1.25,
                ("committedBytes", 200, 175), ("futureCounter", ulong.MaxValue, 9007199254740993),
                ("peakJobBytes", 40, 35)),
            gate => AssertGate(gate, "g1", "completed", 1, null,
                ("busyMillicores", 1250, 1250), ("commitLimitBytes", 1000, 1000), ("committedBytes", 150, 150)));
        Assert.All(report.GetProperty("gates").EnumerateArray(),
            gate => Assert.Equal(JsonValueKind.Null, gate.GetProperty("kernelCoreSeconds").ValueKind));
        Assert.Equal(0, report.GetProperty("gates")[1].GetProperty("wideCpuReadWindowCount").GetInt32());
        Assert.Equal(0, report.GetProperty("totalWideCpuReadWindowCount").GetInt64());
        var headroom = report.GetProperty("headroom");
        AssertUnavailable(headroom.GetProperty("busyCores"));
        AssertPrediction(headroom.GetProperty("committedBytes"), 160, 40, 1000, 800, 240, 560);
        AssertUnavailable(headroom.GetProperty("spawnLatency"));
        Assert.Equal("committedBytes", report.GetProperty("binding").GetString());
        Assert.Equal(1, report.GetProperty("skipped").GetInt32());
        Assert.Collection(report.GetProperty("owners").EnumerateArray(),
            window => AssertUnavailableOwnerWindow(window, "g2"),
            window => AssertUnavailableOwnerWindow(window, "g1"));
        Assert.Equal(new[]
        {
            "window=g2\tkind=gate\townerSplit=unavailable",
            "window=g1\tkind=gate\townerSplit=unavailable"
        }, Dispatch().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("window=", StringComparison.Ordinal)));
    }

    [Fact]
    public void DiskQueue_FakeReaderDepthsProduceSummaryPeakAndP95()
    {
        var clock = new SampleClock();
        ulong?[] cumulative = new ulong?[22];
        cumulative[0] = 0;
        for (var depth = 0; depth <= 20; depth++)
            cumulative[depth + 1] = cumulative[depth] + (ulong)(depth * SampleClock.IntervalTicks);
        var native = new FakeDiskNative(clock, cumulative);
        var sampler = new GateHostSampler(clock, native);
        var ledger = new GateHostSampleLedger(StorePath, clock);
        var gate = ledger.BeginGate("disk-gate");
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var observation = sampler.BeginObservation(gate.AttemptKey, capture, clock.GetTimestamp());

        for (var sample = 0; sample < 20; sample++)
            gate.Rows.Add(TakeDiskSample(observation, clock, native));
        var final = TakeDiskSample(observation, clock, native);
        Assert.Equal<ulong?>(0, gate.Rows[0].DiskQueueDepthMilli);
        Assert.Equal(GateHostSampleFlags.None, gate.Rows[0].Flags & GateHostSampleFlags.DiskQueueUnavailable);
        ledger.Complete(gate, final, "completed", observation.InitialProcessCount,
            clock.GetElapsedTime(observation.StartedAt, clock.GetTimestamp()));

        var summary = Assert.Single(GateHostHeadroomReport.Parse(File.ReadLines(StorePath), 1, 10).Gates);
        var disk = summary.Resources["diskQueueDepthMilli"];
        Assert.Equal(20_000ul, disk.Peak.GetUInt64());
        Assert.Equal(19_000ul, disk.P95.GetUInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiskQueue_UnavailableReaderFlagsSamplesAndKeepsCpuAndCommit(bool counterDecreases)
    {
        var clock = new SampleClock();
        var native = new FakeDiskNative(clock, counterDecreases ? [300, 200, 100] : [null, null, null]);
        var sampler = new GateHostSampler(clock, native);
        var ledger = new GateHostSampleLedger(StorePath, clock);
        var gate = ledger.BeginGate("disk-gap");
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var observation = sampler.BeginObservation(gate.AttemptKey, capture, clock.GetTimestamp());

        gate.Rows.Add(TakeDiskSample(observation, clock, native));
        var final = TakeDiskSample(observation, clock, native);
        foreach (var row in new[] { Assert.Single(gate.Rows), final })
        {
            Assert.Equal(GateHostSampleFlags.DiskQueueUnavailable,
                row.Flags & (GateHostSampleFlags.DiskQueueUnavailable | GateHostSampleFlags.CpuUnavailable |
                    GateHostSampleFlags.CommitUnavailable));
            Assert.Null(row.DiskQueueDepthMilli);
        }
        ledger.Complete(gate, final, "completed", observation.InitialProcessCount,
            clock.GetElapsedTime(observation.StartedAt, clock.GetTimestamp()));

        var summary = Assert.Single(GateHostHeadroomReport.Parse(File.ReadLines(StorePath), 1, 10).Gates);
        Assert.DoesNotContain("diskQueueDepthMilli", summary.Resources.Keys);
        Assert.Equal(2_000ul, summary.Resources["busyMillicores"].Peak.GetUInt64());
        Assert.Equal(150ul, summary.Resources["committedBytes"].Peak.GetUInt64());
        Assert.Equal(1_000ul, summary.Resources["commitLimitBytes"].Peak.GetUInt64());
        Assert.Equal(1_000ul, summary.Resources["commitLimitBytes"].P95.GetUInt64());
    }

    [Fact]
    public void DiskQueue_ResumesFromFreshBaselineAfterUnavailableRead()
    {
        var clock = new SampleClock();
        var native = new FakeDiskNative(clock, [0, null, 100_000_000, 175_000_000]);
        var sampler = new GateHostSampler(clock, native);
        using var capture = LaunchLockTelemetry.BeginCapture();
        using var observation = sampler.BeginObservation("disk-recovery", capture, clock.GetTimestamp());

        Assert.Null(TakeDiskSample(observation, clock, native).DiskQueueDepthMilli);
        Assert.Null(TakeDiskSample(observation, clock, native).DiskQueueDepthMilli);
        var recovered = TakeDiskSample(observation, clock, native);
        Assert.Equal<ulong?>(1500, recovered.DiskQueueDepthMilli);
        Assert.Equal(GateHostSampleFlags.None, recovered.Flags & GateHostSampleFlags.DiskQueueUnavailable);
    }

    [Fact]
    public void HostReport_PrintsLatencyMillisecondsAndDiskQueueInTextAndJson()
    {
        WriteStore(Summary("timings", """
            "createP50Ticks":{"peak":25000,"p95":12345},
            "createP95Ticks":{"peak":50000,"p95":37500},
            "diskQueueDepthMilli":{"peak":2500,"p95":1250},
            "waitP95Ticks":{"peak":7500,"p95":125}
            """));

        Assert.Equal(
            "attemptId=timings\toutcome=completed\tsampleCount=12\tlaunchesPerSecond=-" +
            "\tcreateP50Ticks.peak=25000\tcreateP50Ticks.p95=12345" +
            "\tcreateP95Ticks.peak=50000\tcreateP95Ticks.p95=37500" +
            "\tdiskQueueDepthMilli.peak=2500\tdiskQueueDepthMilli.p95=1250" +
            "\twaitP95Ticks.peak=7500\twaitP95Ticks.p95=125" +
            "\tcreateP50Ms.peak=2.5\tcreateP50Ms.p95=1.2345" +
            "\tcreateP95Ms.peak=5\tcreateP95Ms.p95=3.75\twaitP95Ms.peak=0.75\twaitP95Ms.p95=0.0125" +
            "\tkernelCoreSeconds=-\twide-cpu-read-window-count=unavailable",
            Lines(Dispatch())[0]);

        using var json = JsonDocument.Parse(Dispatch("--json"));
        var gate = Assert.Single(json.RootElement.GetProperty("gates").EnumerateArray());
        AssertGate(gate, "timings", "completed", 12, null, ("createP50Ticks", 25000, 12345),
            ("createP95Ticks", 50000, 37500), ("diskQueueDepthMilli", 2500, 1250), ("waitP95Ticks", 7500, 125));
        AssertMilliseconds("createP50Ms", 2.5, 1.2345);
        AssertMilliseconds("createP95Ms", 5, 3.75);
        AssertMilliseconds("waitP95Ms", 0.75, 0.0125);

        void AssertMilliseconds(string name, double peak, double p95)
        {
            var stats = gate.GetProperty(name);
            Assert.Equal(peak, stats.GetProperty("peak").GetDouble());
            Assert.Equal(p95, stats.GetProperty("p95").GetDouble());
        }
    }

    [Fact]
    public void Ledger_DiskEntryAndFlagRoundTripThroughVersion1Reader()
    {
        var ledger = new GateHostSampleLedger(StorePath, new SampleClock());
        var gate = ledger.BeginGate("version-one");
        var sample = new GateHostSampleRow(gate.AttemptKey, DateTimeOffset.UnixEpoch, 1,
            GateHostSampleFlags.None, 1000, 200, 300,
            new(5, 2, 3, 4, true, 6, 7, 8, 9),
            new(10, 11, 12, 13, 14, 15), DiskQueueDepthMilli: 1250);
        gate.Rows.Add(sample);
        var gap = sample with { Flags = GateHostSampleFlags.DiskQueueUnavailable, DiskQueueDepthMilli = null };
        gate.Rows.Add(gap);
        ledger.Complete(gate, gap, "completed", 0, TimeSpan.FromSeconds(10));

        var lines = File.ReadAllLines(StorePath);
        Assert.Equal(3, lines.Length);
        using var sampleJson = JsonDocument.Parse(lines[0]);
        using var gapJson = JsonDocument.Parse(lines[1]);
        using var summaryJson = JsonDocument.Parse(lines[2]);
        Assert.Equal("00000000000000001250", sampleJson.RootElement.GetProperty("diskQueueDepthMilli").GetString());
        Assert.Equal("064", gapJson.RootElement.GetProperty("flags").GetString());
        Assert.Equal(1, gapJson.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(1, summaryJson.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("summary", summaryJson.RootElement.GetProperty("kind").GetString());
        Assert.Equal(gate.AttemptKey, summaryJson.RootElement.GetProperty("attemptKey").GetString());

        var result = GateHostHeadroomReport.Parse(lines, 1, 10);
        Assert.Equal(0, result.Skipped);
        var parsed = Assert.Single(result.Gates);
        Assert.Equal(DateTimeOffset.UnixEpoch, parsed.ObservedAt);
        AssertGate(JsonSerializer.SerializeToElement(parsed, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "version-one", "completed", 2, 0.5, ("activeProcesses", 2, 2), ("busyMillicores", 1000, 1000),
            ("commitLimitBytes", 300, 300), ("committedBytes", 200, 200), ("createMaxTicks", 12, 12),
            ("createP50Ticks", 10, 10), ("createP95Ticks", 11, 11), ("diskQueueDepthMilli", 1250, 1250),
            ("kernelTimeTicks", 4, 4), ("peakJobBytes", 7, 7), ("peakProcessBytes", 6, 6),
            ("processesCreated", 5, 5), ("readBytes", 8, 8), ("userTimeTicks", 3, 3),
            ("waitMaxTicks", 15, 15), ("waitP50Ticks", 13, 13), ("waitP95Ticks", 14, 14), ("writeBytes", 9, 9));
    }

    [Fact]
    public void Headroom_UsesTheWorstCompleteGateForEachResource()
    {
        WriteStore([
            .. MinuteSamples("g1"),
            Summary("g1", """
                "busyMillicores":{"peak":4500,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000},
                "committedBytes":{"peak":5000000000,"p95":4000000000},
                "peakJobBytes":{"peak":1000000000,"p95":800000000},
                "commitLimitBytes":{"peak":9000000000,"p95":8000000000}
                """),
            .. MinuteSamples("g2"),
            Summary("g2", """
                "busyMillicores":{"peak":5000,"p95":4500},
                "userTimeTicks":{"peak":600000000,"p95":500000000},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":6000000000,"p95":5000000000},
                "peakJobBytes":{"peak":500000000,"p95":400000000},
                "commitLimitBytes":{"peak":10000000000,"p95":9000000000}
                """)]);

        Assert.Equal(new[]
        {
            "resource=busyCores\tstatus=available\tB=1.5\tD=3\tC=10\tlimit=8\tpredictedUsage=7.5\theadroom=0.5",
            "resource=committedBytes\tstatus=available\tB=5500000000\tD=500000000\tC=10000000000\tlimit=8000000000\tpredictedUsage=6500000000\theadroom=1500000000",
            "resource=spawnLatency\tstatus=unavailable",
            "binding=busyCores",
            "skipped=0",
            "total-wide-cpu-read-window-count=unavailable"
        }, Lines(Report(10))[2..]);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var headroom = json.RootElement.GetProperty("headroom");
        AssertPrediction(headroom.GetProperty("busyCores"), 1.5, 3, 10, 8, 7.5, 0.5);
        AssertPrediction(headroom.GetProperty("committedBytes"), 5500000000, 500000000, 10000000000,
            8000000000, 6500000000, 1500000000);
        Assert.Equal("busyCores", json.RootElement.GetProperty("binding").GetString());

        using var newest = JsonDocument.Parse(Report(10, "--last", "1", "--json"));
        AssertPrediction(newest.RootElement.GetProperty("headroom").GetProperty("busyCores"), 4, 1, 10, 8, 6, 2);
        Assert.Equal("committedBytes", newest.RootElement.GetProperty("binding").GetString());
    }

    [Theory]
    [InlineData(12)]
    [InlineData(0)]
    public void Headroom_CpuDemandUsesMeasuredSampleSpan(int summarySampleCount)
    {
        WriteStore(
            Sample("key-measured", "2026-01-01T00:01:00Z"),
            Sample("key-unrelated", "2026-01-01T12:00:00Z"),
            Sample("key-measured", "2026-01-01T00:01:30Z"),
            Summary("measured", """
                "busyMillicores":{"peak":4000,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000}
                """, sampleCount: summarySampleCount),
            Sample("key-measured", "2026-01-01T02:00:00+02:00"),
            Sample("key-measured", "2026-01-01T00:00:30Z"));

        Assert.Contains(
            "resource=busyCores\tstatus=available\tB=2\tD=2\tC=10\tlimit=8\tpredictedUsage=6\theadroom=2",
            Lines(Report(10)));
        using var json = JsonDocument.Parse(Report(10, "--json"));
        AssertPrediction(json.RootElement.GetProperty("headroom").GetProperty("busyCores"), 2, 2, 10, 8, 6, 2);
    }

    [Theory]
    [InlineData(12000000000L, true)]
    [InlineData(6000000000L, false)]
    public void Headroom_DemandAboveProcessorCountIsRejectedAndNamed(long cpuTicks, bool rejected)
    {
        WriteStore([
            .. MinuteSamples("valid"),
            Summary("valid", """
                "busyMillicores":{"peak":4500,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000}
                """),
            .. MinuteSamples("runaway"),
            Summary("runaway", FormattableString.Invariant($$"""
                "busyMillicores":{"peak":8000,"p95":8000},
                "userTimeTicks":{"peak":{{cpuTicks}},"p95":{{cpuTicks}}},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":200,"p95":175},
                "peakJobBytes":{"peak":40,"p95":35},
                "commitLimitBytes":{"peak":1000,"p95":1000}
                """))]);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var report = json.RootElement;
        var headroom = report.GetProperty("headroom");
        AssertPrediction(headroom.GetProperty("committedBytes"), 160, 40, 1000, 800, 240, 560);
        var cpu = headroom.GetProperty("busyCores");
        var rejections = report.GetProperty("rejectedCpuDemands");
        var text = Lines(Report(10));
        if (rejected)
        {
            AssertPrediction(cpu, 1.5, 3, 10, 8, 7.5, 0.5);
            var rejection = Assert.Single(rejections.EnumerateArray());
            Assert.Equal("runaway", rejection.GetProperty("attemptId").GetString());
            Assert.Equal("key-runaway", rejection.GetProperty("attemptKey").GetString());
            Assert.Equal(20, rejection.GetProperty("demand").GetDouble());
            Assert.Contains("rejectedCpuDemand\tattemptId=runaway\tattemptKey=key-runaway\tdemand=20\tC=10", text);
        }
        else
        {
            AssertPrediction(cpu, 0, 10, 10, 8, 20, -12);
            Assert.Empty(rejections.EnumerateArray());
            Assert.DoesNotContain(text, line => line.StartsWith("rejectedCpuDemand\t", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(12_000, true)]
    [InlineData(10_000, false)]
    public void Headroom_BusyPeakAboveProcessorCountIsRejectedWithReason(int busyMillicores, bool rejected)
    {
        WriteBusyPeakStore(busyMillicores);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var report = json.RootElement;
        var headroom = report.GetProperty("headroom");
        var cpu = headroom.GetProperty("busyCores");
        var rejections = report.GetProperty("rejectedBusyPeaks");
        var text = Lines(Report(10));
        Assert.Empty(report.GetProperty("rejectedCpuDemands").EnumerateArray());
        AssertPrediction(headroom.GetProperty("committedBytes"), 160, 40, 1000, 800, 240, 560);
        if (rejected)
        {
            AssertPrediction(cpu, 1.5, 3, 10, 8, 7.5, 0.5);
            var rejection = Assert.Single(rejections.EnumerateArray());
            Assert.Equal("high-busy", rejection.GetProperty("attemptId").GetString());
            Assert.Equal("key-high-busy", rejection.GetProperty("attemptKey").GetString());
            Assert.Equal(12, rejection.GetProperty("busyCores").GetDouble());
            var reason = rejection.GetProperty("reason").GetString()!;
            Assert.Contains("12 cores", reason, StringComparison.Ordinal);
            Assert.Contains("exceeds processor capacity of 10", reason, StringComparison.Ordinal);
            Assert.Contains($"rejectedBusyPeak\tattemptId=high-busy\tattemptKey=key-high-busy\tbusyCores=12\tC=10\treason={reason}", text);
            using var newest = JsonDocument.Parse(Report(10, "--json", "--last", "1"));
            AssertUnavailable(newest.RootElement.GetProperty("headroom").GetProperty("busyCores"));
        }
        else
        {
            AssertPrediction(cpu, 9, 1, 10, 8, 11, -3);
            Assert.Empty(rejections.EnumerateArray());
            Assert.DoesNotContain(text, line => line.StartsWith("rejectedBusyPeak\t", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Headroom_MissingOrZeroSampleSpanYieldsNoCpuDemand(int timestampedSampleCount)
    {
        WriteStore([
            .. Enumerable.Repeat(Sample("key-no-span", "2026-01-01T00:01:00Z"), timestampedSampleCount),
            Sample("key-no-span", "not-a-timestamp"),
            Summary("no-span", """
                "busyMillicores":{"peak":4000,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000}
                """)]);

        Assert.Equal(EmptyReport, Lines(Report(10))[1..]);
        using var json = JsonDocument.Parse(Report(10, "--json"));
        var report = json.RootElement;
        Assert.Equal("no-span", Assert.Single(Attempts(report)));
        AssertUnavailable(report.GetProperty("headroom").GetProperty("busyCores"));
        Assert.Empty(report.GetProperty("rejectedCpuDemands").EnumerateArray());
    }

    [Fact]
    public void SpawnLatency_UsesPeakExtremesAndHighestRateWithinTheReportWindow()
    {
        var report = GateHostHeadroomReport.Parse([
            Summary("outside-window", """ "createP95Ticks":{"peak":10000,"p95":5000} """, launchRate: "10"),
            Summary("solo", """ "createP95Ticks":{"peak":20000,"p95":5000} """, launchRate: "2"),
            Summary("worst", """ "createP95Ticks":{"peak":25000,"p95":5000} """, launchRate: "3.5"),
            Summary("rate-only", "", launchRate: "4")
        ], 3, 10);

        var prediction = Assert.IsType<GateHostSpawnLatencyPrediction>(report.SpawnLatency);
        Assert.Equal(2, prediction.SoloMs);
        Assert.Equal(2.5, prediction.WorstMs);
        Assert.Equal(3, prediction.LimitMs);
        Assert.Equal(0.5, prediction.HeadroomMs);
        Assert.Equal(4d, prediction.SoloLaunchesPerSecond);
        Assert.Equal(8d, prediction.PairedLaunchesPerSecond);
        Assert.Equal("spawnLatency", report.Binding);
    }

    [Fact]
    public void SpawnLatency_OneGateWithCreateTimingIsUnavailable()
    {
        var report = GateHostHeadroomReport.Parse([
            Summary("timed", """ "createP95Ticks":{"peak":20000,"p95":15000} """, launchRate: "2"),
            Summary("wait-only", """ "waitP95Ticks":{"peak":30000,"p95":10000} """, launchRate: "3.5")
        ], 2, 10);

        Assert.Null(report.SpawnLatency);
        Assert.Equal("none", report.Binding);
    }

    [Theory]
    [InlineData(29000, 500, "spawnLatency")]
    [InlineData(20000, 500, "busyCores")]
    [InlineData(29000, 1990, "committedBytes")]
    [InlineData(28125, 500, "busyCores")]
    public void Binding_WithSpawnLatencyUsesSmallestHeadroomFraction(int worstTicks, int jobBytes, string expected)
    {
        var report = GateHostHeadroomReport.Parse([
            .. MinuteSamples("solo"),
            Summary("solo", """
                "createP95Ticks":{"peak":20000,"p95":5000},
                "busyMillicores":{"peak":4500,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000}
                """),
            Summary("worst", FormattableString.Invariant($$"""
                "createP95Ticks":{"peak":{{worstTicks}},"p95":5000},
                "committedBytes":{"peak":6000,"p95":5500},
                "commitLimitBytes":{"peak":10000,"p95":10000},
                "peakJobBytes":{"peak":{{jobBytes}},"p95":400}
                """))
        ], 2, 10);

        Assert.NotNull(report.Cpu);
        Assert.NotNull(report.Memory);
        Assert.NotNull(report.SpawnLatency);
        Assert.Equal(expected, report.Binding);
    }

    [Fact]
    public void SpawnLatency_ZeroLimitIsReportedAndDoesNotBind()
    {
        var report = GateHostHeadroomReport.Parse([
            Summary("zero", """ "createP95Ticks":{"peak":0,"p95":0} """),
            Summary("timed", """ "createP95Ticks":{"peak":25000,"p95":5000} """)
        ], 2, 10);

        var prediction = Assert.IsType<GateHostSpawnLatencyPrediction>(report.SpawnLatency);
        Assert.Equal(0, prediction.LimitMs);
        Assert.Equal(-2.5, prediction.HeadroomMs);
        Assert.Equal("none", report.Binding);
    }

    [Theory]
    [InlineData("3.5", "3.5", "7")]
    [InlineData("null", "-", "-")]
    public void HostReport_PrintsSpawnLatencyInTextAndJson(string launchRate, string soloRate, string pairedRate)
    {
        WriteStore(
            Summary("solo", """ "createP95Ticks":{"peak":20000,"p95":5000} """),
            Summary("worst", """ "createP95Ticks":{"peak":25000,"p95":5000} """, launchRate: launchRate));

        Assert.Contains("resource=spawnLatency\tstatus=available\tsoloMs=2\tworstMs=2.5\tlimitMs=3\theadroomMs=0.5" +
            $"\tsoloLaunchesPerSecond={soloRate}\tpairedLaunchesPerSecond={pairedRate}", Lines(Report(10)));

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var spawn = json.RootElement.GetProperty("headroom").GetProperty("spawnLatency");
        Assert.Equal(7, spawn.EnumerateObject().Count());
        Assert.Equal("available", spawn.GetProperty("status").GetString());
        Assert.Equal(2, spawn.GetProperty("soloMs").GetDouble());
        Assert.Equal(2.5, spawn.GetProperty("worstMs").GetDouble());
        Assert.Equal(3, spawn.GetProperty("limitMs").GetDouble());
        Assert.Equal(0.5, spawn.GetProperty("headroomMs").GetDouble());
        Assert.Equal(soloRate == "-" ? "null" : soloRate, spawn.GetProperty("soloLaunchesPerSecond").GetRawText());
        Assert.Equal(pairedRate == "-" ? "null" : pairedRate, spawn.GetProperty("pairedLaunchesPerSecond").GetRawText());
    }

    [Fact]
    public void HostReport_PrintsKernelPeakCoreSecondsInTextAndJson()
    {
        WriteStore([
            .. MinuteSamples("capacity"),
            Summary("capacity", """
                "busyMillicores":{"peak":4500,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000},
                "committedBytes":{"peak":5000000000,"p95":4000000000},
                "peakJobBytes":{"peak":1000000000,"p95":800000000},
                "commitLimitBytes":{"peak":9000000000,"p95":8000000000}
                """),
            Summary("fractional", """
                "kernelTimeTicks":{"peak":12345678,"p95":10000000}
                """)]);

        var lines = Lines(Report(10));
        Assert.Contains("\tkernelCoreSeconds=1.2345678\t", lines[0], StringComparison.Ordinal);
        Assert.Contains("\tkernelCoreSeconds=60\t", lines[1], StringComparison.Ordinal);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var report = json.RootElement;
        Assert.Equal(new[] { "fractional", "capacity" }, Attempts(report));
        Assert.Collection(report.GetProperty("gates").EnumerateArray(),
            gate => Assert.Equal(1.2345678, gate.GetProperty("kernelCoreSeconds").GetDouble()),
            gate => Assert.Equal(60, gate.GetProperty("kernelCoreSeconds").GetDouble()));

        var headroom = report.GetProperty("headroom");
        AssertPrediction(headroom.GetProperty("busyCores"), 1.5, 3, 10, 8, 7.5, 0.5);
        AssertPrediction(headroom.GetProperty("committedBytes"), 4000000000, 1000000000, 9000000000,
            7200000000, 6000000000, 1200000000);
        Assert.Equal("busyCores", report.GetProperty("binding").GetString());
    }

    [Fact]
    public void HostReport_PrintsWideCpuReadWindowCountPerGateAndTotalInTextAndJson()
    {
        WriteStore(Summary("measured", "", wideCount: "3"), Summary("legacy", ""));

        var lines = Lines(Dispatch());
        Assert.StartsWith("attemptId=legacy\t", lines[0], StringComparison.Ordinal);
        Assert.EndsWith("\twide-cpu-read-window-count=unavailable", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("attemptId=measured\t", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("\twide-cpu-read-window-count=3", lines[1], StringComparison.Ordinal);
        Assert.Contains("total-wide-cpu-read-window-count=3", lines);

        using var json = JsonDocument.Parse(Dispatch("--json"));
        var report = json.RootElement;
        Assert.Equal(new[] { "legacy", "measured" }, Attempts(report));
        Assert.Collection(report.GetProperty("gates").EnumerateArray(),
            gate => Assert.Equal(JsonValueKind.Null, gate.GetProperty("wideCpuReadWindowCount").ValueKind),
            gate => Assert.Equal(3, gate.GetProperty("wideCpuReadWindowCount").GetInt32()));
        Assert.Equal(3, report.GetProperty("totalWideCpuReadWindowCount").GetInt64());
    }

    [Fact]
    public void HostReport_LegacySummariesReportTotalWideCpuReadWindowCountUnavailable()
    {
        WriteBusyPeakStore(12000);
        const string reason = "Busy peak of 12 cores exceeds processor capacity of 10.";

        var lines = Lines(Report(10));
        Assert.Contains("total-wide-cpu-read-window-count=unavailable", lines);
        Assert.Contains("resource=busyCores\tstatus=available\tB=1.5\tD=3\tC=10\tlimit=8\tpredictedUsage=7.5\theadroom=0.5", lines);
        Assert.Contains($"rejectedBusyPeak\tattemptId=high-busy\tattemptKey=key-high-busy\tbusyCores=12\tC=10\treason={reason}", lines);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var report = json.RootElement;
        Assert.Equal(JsonValueKind.Null, report.GetProperty("totalWideCpuReadWindowCount").ValueKind);
        AssertPrediction(report.GetProperty("headroom").GetProperty("busyCores"), 1.5, 3, 10, 8, 7.5, 0.5);
        var rejection = Assert.Single(report.GetProperty("rejectedBusyPeaks").EnumerateArray());
        Assert.Equal("high-busy", rejection.GetProperty("attemptId").GetString());
        Assert.Equal("key-high-busy", rejection.GetProperty("attemptKey").GetString());
        Assert.Equal(12, rejection.GetProperty("busyCores").GetDouble());
        Assert.Equal(reason, rejection.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    [InlineData("null")]
    [InlineData("2147483648")]
    public void HostReport_MalformedWideCpuReadWindowCountIsUnavailableAndKeepsGate(string wideCount)
    {
        WriteStore(Summary("malformed", "", wideCount: wideCount), Summary("measured", "", wideCount: "4"));

        var lines = Lines(Dispatch());
        Assert.StartsWith("attemptId=malformed\t", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("\twide-cpu-read-window-count=unavailable", lines[1], StringComparison.Ordinal);
        Assert.Contains("total-wide-cpu-read-window-count=4", lines);

        using var json = JsonDocument.Parse(Dispatch("--json"));
        var report = json.RootElement;
        Assert.Equal(new[] { "measured", "malformed" }, Attempts(report));
        Assert.Equal(0, report.GetProperty("skipped").GetInt32());
        Assert.Equal(JsonValueKind.Null, report.GetProperty("gates")[1].GetProperty("wideCpuReadWindowCount").ValueKind);
        Assert.Equal(4, report.GetProperty("totalWideCpuReadWindowCount").GetInt64());
    }

    [Fact]
    public void Headroom_DiskAndLatencyEntriesLeavePredictionsAndBindingUnchanged()
    {
        const string predictionResources = """
            "busyMillicores":{"peak":4500,"p95":3000},
            "userTimeTicks":{"peak":1200000000,"p95":1000000000},
            "kernelTimeTicks":{"peak":600000000,"p95":500000000},
            "committedBytes":{"peak":5000000000,"p95":4000000000},
            "peakJobBytes":{"peak":1000000000,"p95":800000000},
            "commitLimitBytes":{"peak":9000000000,"p95":8000000000}
            """;
        WriteStore([.. MinuteSamples("g1"), Summary("g1", predictionResources)]);
        using var before = JsonDocument.Parse(Report(10, "--json"));

        WriteStore([.. MinuteSamples("g1"), Summary("g1", predictionResources + """
            ,"diskQueueDepthMilli":{"peak":1000000,"p95":900000},
            "createP50Ticks":{"peak":5000000,"p95":4000000},
            "createP95Ticks":{"peak":10000000,"p95":9000000},
            "waitP95Ticks":{"peak":20000000,"p95":19000000}
            """)]);
        using var after = JsonDocument.Parse(Report(10, "--json"));
        var gate = Assert.Single(after.RootElement.GetProperty("gates").EnumerateArray());
        Assert.Equal(1000000ul, gate.GetProperty("resources").GetProperty("diskQueueDepthMilli").GetProperty("peak").GetUInt64());
        Assert.Equal(500, gate.GetProperty("createP50Ms").GetProperty("peak").GetDouble());

        var headroom = after.RootElement.GetProperty("headroom");
        Assert.True(JsonElement.DeepEquals(before.RootElement.GetProperty("headroom"), headroom));
        AssertPrediction(headroom.GetProperty("busyCores"), 1.5, 3, 10, 8, 7.5, 0.5);
        AssertPrediction(headroom.GetProperty("committedBytes"), 4000000000, 1000000000, 9000000000,
            7200000000, 6000000000, 1200000000);
        Assert.Equal("busyCores", before.RootElement.GetProperty("binding").GetString());
        Assert.Equal("busyCores", after.RootElement.GetProperty("binding").GetString());
    }

    [Fact]
    public void Headroom_TiedPredictionsUseNewestAndClampBaseline()
    {
        WriteStore([
            .. MinuteSamples("older"),
            Summary("older", """
                "busyMillicores":{"peak":3000,"p95":3000},
                "userTimeTicks":{"peak":600000000,"p95":600000000},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":300,"p95":300},
                "peakJobBytes":{"peak":100,"p95":100}
                """),
            .. MinuteSamples("newer"),
            Summary("newer", """
                "busyMillicores":{"peak":1000,"p95":1000},
                "userTimeTicks":{"peak":1200000000,"p95":1200000000},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":175,"p95":175},
                "peakJobBytes":{"peak":200,"p95":200},
                "commitLimitBytes":{"peak":450,"p95":450}
                """),
            Summary("capacity-only", """
                "commitLimitBytes":{"peak":500,"p95":500}
                """)]);

        var lines = Lines(Report(5));
        Assert.Equal(new[]
        {
            "resource=busyCores\tstatus=available\tB=0\tD=2\tC=5\tlimit=4\tpredictedUsage=4\theadroom=0",
            "resource=committedBytes\tstatus=available\tB=0\tD=200\tC=500\tlimit=400\tpredictedUsage=400\theadroom=0",
            "resource=spawnLatency\tstatus=unavailable",
            "binding=busyCores",
            "skipped=0",
            "total-wide-cpu-read-window-count=unavailable"
        }, lines[3..]);
    }

    [Fact]
    public void Headroom_UnusableInputsKeepTheGateAndReportUnavailable()
    {
        WriteStore(Summary("g1", """
            "busyMillicores":{"peak":-1,"p95":0},
            "userTimeTicks":{"peak":0,"p95":0},
            "kernelTimeTicks":{"peak":0,"p95":0},
            "committedBytes":{"peak":200,"p95":175},
            "peakJobBytes":{"peak":0,"p95":0},
            "commitLimitBytes":{"peak":0,"p95":0}
            """));
        var lines = Lines(Report(10));
        Assert.StartsWith("attemptId=g1\t", lines[0], StringComparison.Ordinal);
        Assert.Equal(EmptyReport, lines[1..]);

        using var json = JsonDocument.Parse(Report(10, "--json"));
        var headroom = json.RootElement.GetProperty("headroom");
        AssertUnavailable(headroom.GetProperty("busyCores"));
        AssertUnavailable(headroom.GetProperty("committedBytes"));
        Assert.Equal("none", json.RootElement.GetProperty("binding").GetString());
    }

    [Fact]
    public void Headroom_ZeroDemandIsEligibleAndNegativeHeadroomIsVisible()
    {
        WriteStore(Summary("g1", """
            "busyMillicores":{"peak":1000,"p95":1000},
            "userTimeTicks":{"peak":0,"p95":0},
            "kernelTimeTicks":{"peak":0,"p95":0},
            "committedBytes":{"peak":500,"p95":400},
            "peakJobBytes":{"peak":0,"p95":0},
            "commitLimitBytes":{"peak":500,"p95":500}
            """, sampleCount: 0));
        Assert.Equal(new[]
        {
            "resource=busyCores\tstatus=unavailable",
            "resource=committedBytes\tstatus=available\tB=500\tD=0\tC=500\tlimit=400\tpredictedUsage=500\theadroom=-100",
            "resource=spawnLatency\tstatus=unavailable",
            "binding=committedBytes",
            "skipped=0",
            "total-wide-cpu-read-window-count=unavailable"
        }, Lines(Report(10))[1..]);
    }

    [Fact]
    public void MissingAndEmptyStore_SucceedWithoutCreatingTheMissingPath()
    {
        string[] args = ["gate-stats", "host"];
        Assert.Equal(CliCommandCapability.QueryOnly, CliCommandCapabilities.Classify(args));
        Assert.True(CliReadOnlyCommandRunner.IsReadOnlyCommand(args));
        Assert.Equal(EmptyReport, Lines(Dispatch()));
        Assert.False(Directory.Exists(root));

        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        Assert.Equal(EmptyReport, Lines(Dispatch()));
        Assert.False(File.Exists(StorePath));

        WriteStore();
        Assert.Equal(EmptyReport, Lines(Dispatch()));
        Assert.Equal(0, new FileInfo(StorePath).Length);
    }

    [Fact]
    public void LastWindow_CountsStoreErrorsAndUsesReverseAppendOrder()
    {
        var summaries = Enumerable.Range(1, 12).Select(index =>
            Summary($"g{index}", "", observedDay: 13 - index, wideCount: index switch
            {
                11 or 12 => "2147483647",
                9 => "1",
                _ => null
            }));
        WriteStore([
            "[]", .. summaries, Summary("future", "", version: 2),
            """{"kind":"unknown"}""",
            """{"kind":"summary","version":1,"gateAttemptId":"invalid","outcome":"completed","sampleCount":1,"launchesPerSecond":null,"resources":{"bad":{"peak":1,"p95":"2"}}}""",
            """{"version":99,"kind":"sample","incomplete":"""
        ]);

        using var limited = JsonDocument.Parse(Dispatch("--json", "--last", "3"));
        Assert.Equal(new[] { "g12", "g11", "g10" }, Attempts(limited.RootElement));
        Assert.Equal(4, limited.RootElement.GetProperty("skipped").GetInt32());
        Assert.Equal(4294967294L, limited.RootElement.GetProperty("totalWideCpuReadWindowCount").GetInt64());

        using var defaults = JsonDocument.Parse(Dispatch("--json"));
        Assert.Equal(new[] { "g12", "g11", "g10", "g9", "g8", "g7", "g6", "g5", "g4", "g3" },
            Attempts(defaults.RootElement));
        Assert.Equal(4, defaults.RootElement.GetProperty("skipped").GetInt32());
        Assert.Equal(4294967295L, defaults.RootElement.GetProperty("totalWideCpuReadWindowCount").GetInt64());
    }

    [Fact]
    public void Help_ListsTheHostForm()
    {
        Assert.Contains("gate-stats host [--last <n>] [--json]", CliCommandHelp.GateStatsUsage, StringComparison.Ordinal);
        Assert.Contains(CliCommandHelp.GateStatsUsage,
            CaptureConsole(() => Assert.True(CliCommandHelp.TryPrintStartupHelp(["gate-stats", "--help"]))),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--top", "1")]
    [InlineData("--last")]
    [InlineData("--last", "0")]
    [InlineData("--last", "-1")]
    [InlineData("--last", "NaN")]
    [InlineData("--last", "2147483648")]
    [InlineData("--last", "1", "--last", "2")]
    [InlineData("--json", "--json")]
    [InlineData("stray")]
    public void InvalidArguments_ThrowSharedUsage(params string[] flags)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var error = Assert.Throws<ArgumentException>(() =>
            CliGateStatsQueryCommand.Execute(["gate-stats", "host", .. flags], workspace));
        Assert.Equal(CliCommandHelp.GateStatsUsage, error.Message);
    }

    private string[] WriteFromLedger()
    {
        var lines = new List<string>();
        var ledger = new GateHostSampleLedger(StorePath, TimeProvider.System, (path, batch) =>
        {
            Assert.Equal(StorePath, path);
            lines.AddRange(batch);
        });
        var gate = ledger.BeginGate("g1");
        var sample = new GateHostSampleRow(gate.AttemptKey, DateTimeOffset.UnixEpoch, 0,
            GateHostSampleFlags.JobUnavailable | GateHostSampleFlags.JobMemoryUnavailable |
                GateHostSampleFlags.LaunchTimingUnavailable | GateHostSampleFlags.DiskQueueUnavailable,
            1250, 150, 1000, default, default);
        gate.Rows.Add(sample);
        ledger.Complete(gate, sample, "completed", null, TimeSpan.FromSeconds(5));
        Assert.Collection(lines,
            line => Assert.StartsWith("""{"kind":"sample",""", line, StringComparison.Ordinal),
            line => Assert.StartsWith("""{"kind":"summary",""", line, StringComparison.Ordinal));
        return lines.ToArray();
    }

    private static GateHostSampleRow TakeDiskSample(GateHostSampler.Observation observation, SampleClock clock,
        FakeDiskNative native)
    {
        clock.Advance();
        return observation.TakeSample(clock, native.ReadHost(), clock.GetTimestamp(), clock.GetUtcNow(), null, false);
    }

    private sealed class SampleClock : TimeProvider
    {
        internal const long IntervalTicks = 5 * TimeSpan.TicksPerSecond;
        private long _timestamp;

        internal void Advance() => _timestamp += IntervalTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_timestamp);
    }

    private sealed class FakeDiskNative(SampleClock clock, ulong?[] cumulative) : GateHostSampler.INativeReader
    {
        private int _read;

        public GateHostSampler.HostReading ReadHost()
        {
            var timestamp = clock.GetTimestamp();
            return new((ulong)(_read * 2 * SampleClock.IntervalTicks), true, 150, 1000, cumulative[_read++],
                CpuReadStartedTimestamp: timestamp, CpuReadEndedTimestamp: timestamp);
        }

        public GateHostSampler.IJobReader OpenJob(string? name) => new FakeJob();

        private sealed class FakeJob : GateHostSampler.IJobReader
        {
            public GateHostSampler.JobReading Read() => default;
            public void Dispose() { }
        }
    }

    private string Dispatch(params string[] flags)
    {
        string[] args = ["gate-stats", "host", .. flags];
        CliCommandHelp.ThrowIfInvalidFlags(args);
        return CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, OrchestratorWorkspace.ForDirectory(root)));
    }

    private string Report(int processorCount, params string[] flags)
    {
        using var output = new StringWriter();
        CliGateStatsHostCommand.Execute(["gate-stats", "host", .. flags], StorePath, output, processorCount);
        return output.ToString();
    }

    private static string Summary(string attempt, string resources, string outcome = "completed",
        int sampleCount = 12, string launchRate = "null", int observedDay = 1, int version = 1, string? wideCount = null)
    {
        var wideCountProperty = wideCount is null ? "" : $",\"wideCpuReadWindowCount\":{wideCount}";
        return FormattableString.Invariant($$"""
            {"kind":"summary","version":{{version}},"attemptKey":"key-{{attempt}}","gateAttemptId":"{{attempt}}","observedAt":"2026-01-{{observedDay:00}}T00:00:00Z","outcome":"{{outcome}}","sampleCount":{{sampleCount}},"launchesPerSecond":{{launchRate}},"resources":{ {{resources}} }{{wideCountProperty}} }
            """).ReplaceLineEndings("");
    }

    private void WriteBusyPeakStore(int busyMillicores) => WriteStore([
        .. MinuteSamples("valid"),
        Summary("valid", """
            "busyMillicores":{"peak":4500,"p95":3000},
            "userTimeTicks":{"peak":1200000000,"p95":1000000000},
            "kernelTimeTicks":{"peak":600000000,"p95":500000000}
            """),
        .. MinuteSamples("high-busy"),
        Summary("high-busy", FormattableString.Invariant($$"""
            "busyMillicores":{"peak":{{busyMillicores}},"p95":8000},
            "userTimeTicks":{"peak":600000000,"p95":600000000},
            "kernelTimeTicks":{"peak":0,"p95":0},
            "committedBytes":{"peak":200,"p95":175},
            "peakJobBytes":{"peak":40,"p95":35},
            "commitLimitBytes":{"peak":1000,"p95":1000}
            """))]);

    private static string Sample(string attemptKey, string observedAt) =>
        $$"""{"kind":"sample","version":1,"attemptKey":"{{attemptKey}}","observedAt":"{{observedAt}}"}""";

    private static string[] MinuteSamples(string attempt) =>
    [
        Sample($"key-{attempt}", "2025-12-31T23:58:00Z"),
        Sample($"key-{attempt}", "2025-12-31T23:59:00Z")
    ];

    private void WriteStore(params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        File.WriteAllLines(StorePath, lines);
    }

    private static void AssertGate(JsonElement gate, string attempt, string outcome, int sampleCount, double? launchRate,
        params (string Name, ulong Peak, ulong P95)[] expected)
    {
        Assert.Equal(attempt, gate.GetProperty("attemptId").GetString());
        Assert.Equal(outcome, gate.GetProperty("outcome").GetString());
        Assert.Equal(sampleCount, gate.GetProperty("sampleCount").GetInt32());
        var rate = gate.GetProperty("launchesPerSecond");
        if (launchRate is { } value) Assert.Equal(value, rate.GetDouble());
        else Assert.Equal(JsonValueKind.Null, rate.ValueKind);

        var resources = gate.GetProperty("resources");
        Assert.Equal(expected.Select(resource => resource.Name),
            resources.EnumerateObject().Select(resource => resource.Name));
        foreach (var (name, peak, p95) in expected)
        {
            var resource = resources.GetProperty(name);
            Assert.Equal(peak, resource.GetProperty("peak").GetUInt64());
            Assert.Equal(p95, resource.GetProperty("p95").GetUInt64());
        }
    }

    private static void AssertPrediction(JsonElement row, double baseline, double demand, double capacity,
        double limit, double predictedUsage, double headroom)
    {
        Assert.Equal("available", row.GetProperty("status").GetString());
        Assert.Equal(baseline, row.GetProperty("B").GetDouble());
        Assert.Equal(demand, row.GetProperty("D").GetDouble());
        Assert.Equal(capacity, row.GetProperty("C").GetDouble());
        Assert.Equal(limit, row.GetProperty("limit").GetDouble());
        Assert.Equal(predictedUsage, row.GetProperty("predictedUsage").GetDouble());
        Assert.Equal(headroom, row.GetProperty("headroom").GetDouble());
    }

    private static void AssertUnavailable(JsonElement row)
    {
        var status = Assert.Single(row.EnumerateObject());
        Assert.Equal("status", status.Name);
        Assert.Equal("unavailable", status.Value.GetString());
    }

    private static IEnumerable<string?> Attempts(JsonElement report) =>
        report.GetProperty("gates").EnumerateArray().Select(gate => gate.GetProperty("attemptId").GetString());

    private static string[] Lines(string output) =>
        output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith("window=", StringComparison.Ordinal)).ToArray();

    private static void AssertUnavailableOwnerWindow(JsonElement window, string gate)
    {
        Assert.Equal(gate, window.GetProperty("id").GetString());
        Assert.Equal("gate", window.GetProperty("kind").GetString());
        AssertUnavailable(window.GetProperty("split"));
    }

    private static readonly string[] EmptyReport =
    [
        "resource=busyCores\tstatus=unavailable",
        "resource=committedBytes\tstatus=unavailable",
        "resource=spawnLatency\tstatus=unavailable",
        "binding=none",
        "skipped=0",
        "total-wide-cpu-read-window-count=unavailable"
    ];

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
