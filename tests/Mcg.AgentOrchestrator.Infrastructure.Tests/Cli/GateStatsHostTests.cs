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
            "attemptId=g2\toutcome=cancelled\tsampleCount=12\tlaunchesPerSecond=1.25\tcommittedBytes.peak=200\tcommittedBytes.p95=175\tfutureCounter.peak=18446744073709551615\tfutureCounter.p95=9007199254740993\tpeakJobBytes.peak=40\tpeakJobBytes.p95=35",
            "attemptId=g1\toutcome=completed\tsampleCount=1\tlaunchesPerSecond=-\tbusyMillicores.peak=1250\tbusyMillicores.p95=1250\tcommitLimitBytes.peak=1000\tcommitLimitBytes.p95=1000\tcommittedBytes.peak=150\tcommittedBytes.p95=150",
            "resource=busyCores\tstatus=unavailable",
            "resource=committedBytes\tstatus=available\tB=160\tD=40\tC=1000\tlimit=800\tpredictedUsage=240\theadroom=560",
            "binding=committedBytes",
            "skipped=1"
        }, lines);

        using var json = JsonDocument.Parse(Dispatch("--json"));
        var report = json.RootElement;
        Assert.Collection(report.GetProperty("gates").EnumerateArray(),
            gate => AssertGate(gate, "g2", "cancelled", 12, 1.25,
                ("committedBytes", 200, 175), ("futureCounter", ulong.MaxValue, 9007199254740993),
                ("peakJobBytes", 40, 35)),
            gate => AssertGate(gate, "g1", "completed", 1, null,
                ("busyMillicores", 1250, 1250), ("commitLimitBytes", 1000, 1000), ("committedBytes", 150, 150)));
        var headroom = report.GetProperty("headroom");
        AssertUnavailable(headroom.GetProperty("busyCores"));
        AssertPrediction(headroom.GetProperty("committedBytes"), 160, 40, 1000, 800, 240, 560);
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
    public void Headroom_UsesTheWorstCompleteGateForEachResource()
    {
        WriteStore(
            Summary("g1", """
                "busyMillicores":{"peak":4500,"p95":3000},
                "userTimeTicks":{"peak":1200000000,"p95":1000000000},
                "kernelTimeTicks":{"peak":600000000,"p95":500000000},
                "committedBytes":{"peak":5000000000,"p95":4000000000},
                "peakJobBytes":{"peak":1000000000,"p95":800000000},
                "commitLimitBytes":{"peak":9000000000,"p95":8000000000}
                """),
            Summary("g2", """
                "busyMillicores":{"peak":5000,"p95":4500},
                "userTimeTicks":{"peak":600000000,"p95":500000000},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":6000000000,"p95":5000000000},
                "peakJobBytes":{"peak":500000000,"p95":400000000},
                "commitLimitBytes":{"peak":10000000000,"p95":9000000000}
                """));

        Assert.Equal(new[]
        {
            "resource=busyCores\tstatus=available\tB=1.5\tD=3\tC=10\tlimit=8\tpredictedUsage=7.5\theadroom=0.5",
            "resource=committedBytes\tstatus=available\tB=5500000000\tD=500000000\tC=10000000000\tlimit=8000000000\tpredictedUsage=6500000000\theadroom=1500000000",
            "binding=busyCores",
            "skipped=0"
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

    [Fact]
    public void Headroom_TiedPredictionsUseNewestAndClampBaseline()
    {
        WriteStore(
            Summary("older", """
                "busyMillicores":{"peak":3000,"p95":3000},
                "userTimeTicks":{"peak":600000000,"p95":600000000},
                "kernelTimeTicks":{"peak":0,"p95":0},
                "committedBytes":{"peak":300,"p95":300},
                "peakJobBytes":{"peak":100,"p95":100}
                """),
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
                """));

        var lines = Lines(Report(5));
        Assert.Equal(new[]
        {
            "resource=busyCores\tstatus=available\tB=0\tD=2\tC=5\tlimit=4\tpredictedUsage=4\theadroom=0",
            "resource=committedBytes\tstatus=available\tB=0\tD=200\tC=500\tlimit=400\tpredictedUsage=400\theadroom=0",
            "binding=busyCores",
            "skipped=0"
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
            "binding=committedBytes",
            "skipped=0"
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
            Summary($"g{index}", "", observedDay: 13 - index));
        WriteStore([
            "[]", .. summaries, Summary("future", "", version: 2),
            """{"kind":"unknown"}""",
            """{"kind":"summary","version":1,"gateAttemptId":"invalid","outcome":"completed","sampleCount":1,"launchesPerSecond":null,"resources":{"bad":{"peak":1,"p95":"2"}}}""",
            """{"version":99,"kind":"sample","incomplete":"""
        ]);

        using var limited = JsonDocument.Parse(Dispatch("--json", "--last", "3"));
        Assert.Equal(new[] { "g12", "g11", "g10" }, Attempts(limited.RootElement));
        Assert.Equal(4, limited.RootElement.GetProperty("skipped").GetInt32());

        using var defaults = JsonDocument.Parse(Dispatch("--json"));
        Assert.Equal(new[] { "g12", "g11", "g10", "g9", "g8", "g7", "g6", "g5", "g4", "g3" },
            Attempts(defaults.RootElement));
        Assert.Equal(4, defaults.RootElement.GetProperty("skipped").GetInt32());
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
            GateHostSampleFlags.JobUnavailable | GateHostSampleFlags.JobMemoryUnavailable | GateHostSampleFlags.LaunchTimingUnavailable,
            1250, 150, 1000, default, default);
        gate.Rows.Add(sample);
        ledger.Complete(gate, sample, "completed", null, TimeSpan.FromSeconds(5));
        Assert.Collection(lines,
            line => Assert.StartsWith("""{"kind":"sample",""", line, StringComparison.Ordinal),
            line => Assert.StartsWith("""{"kind":"summary",""", line, StringComparison.Ordinal));
        return lines.ToArray();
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
        int sampleCount = 12, string launchRate = "null", int observedDay = 1, int version = 1) =>
        FormattableString.Invariant($$"""
            {"kind":"summary","version":{{version}},"attemptKey":"distinct-key","gateAttemptId":"{{attempt}}","observedAt":"2026-01-{{observedDay:00}}T00:00:00Z","outcome":"{{outcome}}","sampleCount":{{sampleCount}},"launchesPerSecond":{{launchRate}},"resources":{ {{resources}} } }
            """).ReplaceLineEndings("");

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
        "binding=none",
        "skipped=0"
    ];

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
