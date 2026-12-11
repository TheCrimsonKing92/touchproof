using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class GateStatsSlotWaitsTests : CliTaskQueryTestSupport, IDisposable
{
    private readonly string _root = CreateTempDirectory();

    [Fact]
    public void SlotWaitReportUsesTerminalWindowOutcomesAndNearestRank()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        var since = DateTimeOffset.Parse("2026-12-10T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var until = since.AddHours(1);
        var observer = BuildSlotWaitConductEvents.CreateObservation(writer, "goal", BuildSlotRequesterKind.WorkerBuild, "worker")!;
        void Record(long wait, BuildSlotWaitOutcome outcome, DateTimeOffset terminal) =>
            observer.Record(new(BuildSlotRequesterKind.WorkerBuild, "worker", wait, outcome, 3, 3, terminal));

        Record(999, BuildSlotWaitOutcome.Acquired, since);
        Record(5000, BuildSlotWaitOutcome.Acquired, since.AddTicks(-1));
        Record(1000, BuildSlotWaitOutcome.Acquired, since);
        Record(2000, BuildSlotWaitOutcome.Acquired, since.AddMinutes(1));
        Record(3000, BuildSlotWaitOutcome.TimedOut, until.AddTicks(-1));
        Record(6000, BuildSlotWaitOutcome.Cancelled, until);
        var args = new[] { "gate-stats", "slot-waits", "--since", since.ToString("O"), "--until", until.ToString("O") };

        var output = CaptureConsole(() => CliGateStatsQueryCommand.Execute([.. args, "--json"], workspace));
        using var json = JsonDocument.Parse(output);
        var report = json.RootElement;
        Assert.Equal(since, report.GetProperty("since").GetDateTimeOffset());
        Assert.Equal(until, report.GetProperty("until").GetDateTimeOffset());
        Assert.Equal(1000, report.GetProperty("minimum_wait_ms").GetInt32());
        var rows = report.GetProperty("rows").EnumerateArray().ToArray();
        JsonElement Row(string kind, string outcome) =>
            Assert.Single(rows.Where(row => row.GetProperty("kind").GetString() == kind &&
                row.GetProperty("outcome").GetString() == outcome));

        var all = Row("worker-build", "all");
        Assert.Equal(3, all.GetProperty("count").GetInt32());
        Assert.Equal(2000, all.GetProperty("p50_ms").GetInt64());
        foreach (var percentile in new[] { "p90_ms", "p95_ms", "p99_ms" })
            Assert.Equal(3000, all.GetProperty(percentile).GetInt64());
        Assert.Equal(1000, Row("worker-build", "acquired").GetProperty("p50_ms").GetInt64());
        Assert.Equal(3000, Row("worker-build", "timed-out").GetProperty("p99_ms").GetInt64());
        Assert.Equal(0, Row("cohort", "all").GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, Row("worker-build", "cancelled").GetProperty("p50_ms").ValueKind);
        var plain = CaptureConsole(() => CliGateStatsQueryCommand.Execute(args, workspace));
        Assert.Contains("shorter waits excluded", plain);
        Assert.Contains("kind=worker-build outcome=all count=3 p50Ms=2000", plain);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
