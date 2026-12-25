using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.ReadModels;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each case owns its ledger directory and SQLite stores.
public sealed class ExperimentHostPreconditionTests
{
    private static readonly ExperimentHostPrecondition Limit = new("busy-cores", "p95", "on", "<=", 13);

    private static ExperimentSpec Trial() => ExperimentFlagTestFixture.Spec() with
    {
        Baseline = new(ExperimentBaselineKind.AlternatingGates, ExperimentFlagTestFixture.Now.AddDays(-2),
            ExperimentFlagTestFixture.Now.AddDays(-1)),
        Metrics = ["gate-seconds"],
        Guardrail = new("tick-cpu-ms", new("tick-cpu-ms", ">", 10)),
        StopRule = new(6, ExperimentStopUnit.Gates),
        DecisionRule = new([new("gate-seconds", "<", -10)], [new("gate-seconds", ">", 10)], [Limit])
    };

    [Theory]
    [InlineData(23100, 3, false, "inconclusive")]
    [InlineData(12000, 3, false, "keep")]
    [InlineData(12000, 2, false, "inconclusive")]
    [InlineData(12000, 0, false, "inconclusive")]
    [InlineData(23100, 3, true, "revert")]
    public void HostEvidenceOnlyGatesKeep(int busy, int count, bool slower, string expected)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = fixture.Add(Trial());
        var reading = Read(fixture, record, busy, count, slower);
        Assert.Equal(expected, reading.Verdict);
        Assert.False(reading.GuardrailBreached);
        if (expected == "inconclusive")
        {
            Assert.Contains("busy-cores p95 arm=on", reading.Reason);
            Assert.Contains("<= 13", reading.Reason);
            Assert.Contains(count switch { 0 => "median=unavailable", 2 => "median=6.5", _ => "median=23.1" }, reading.Reason);
            if (count < 3) Assert.Contains($"over {count} gates", reading.Reason);
        }
    }

    [Theory]
    [InlineData(23100, false)]
    [InlineData(12000, true)]
    public void KeepAtStopRequiresHostEvidence(int busy, bool eligible)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = fixture.Add(Trial());
        fixture.Submit(record.Id);
        fixture.Tick();
        record = fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!;
        Assert.False(record.Spec.Intervention.FlagTarget!.PriorValue);
        var reading = Read(fixture, record, busy, 3, false);
        Assert.True(reading.StopRuleMet);
        var controller = new ConductorExperimentFlagKeepController(fixture.Experiments,
            () => new BacklogStore(fixture.Workspace.BacklogStorePath), fixture.Flags);
        Assert.Equal(eligible, controller.TryKeep(record, reading, record.CreatedAt.AddHours(1)));
        Assert.Equal(eligible, File.Exists(fixture.Workspace.BacklogStorePath));
        Assert.Equal(eligible ? ExperimentOutcomeState.Confirmed : ExperimentOutcomeState.Open,
            fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!.Outcome);
    }

    [Fact]
    public void ValidateHostConditionsAndPreserveLegacyJson()
    {
        var spec = Trial();
        CliExperimentCommands.ValidateExperimentSpec(spec);
        void Reject(ExperimentSpec invalid) => Assert.Contains("decisionRule.hostPreconditions",
            Assert.Throws<ArgumentException>(() => CliExperimentCommands.ValidateExperimentSpec(invalid)).Message);

        Reject(spec with { Baseline = ExperimentFlagTestFixture.Spec().Baseline });
        foreach (var invalid in new[]
        {
            Limit with { Metric = "cpu" }, Limit with { Statistic = "p50" }, Limit with { Arm = "both" },
            Limit with { Op = "==" }, Limit with { Threshold = double.NaN },
            Limit with { Threshold = double.PositiveInfinity }, Limit with { Threshold = double.NegativeInfinity },
            Limit with { Metric = "launches-per-second", Statistic = "mean" }
        })
            Reject(spec with { DecisionRule = spec.DecisionRule with { HostPreconditions = [invalid] } });

        var legacy = spec.DecisionRule with { HostPreconditions = null };
        var expected = JsonSerializer.Serialize(new { legacy.KeepIf, legacy.RevertIf }, ExperimentStore.JsonOptions);
        Assert.Equal(expected, JsonSerializer.Serialize(legacy, ExperimentStore.JsonOptions));
        Assert.Null(JsonSerializer.Deserialize<ExperimentDecisionRule>(expected, ExperimentStore.JsonOptions)!.HostPreconditions);
    }

    private static ExperimentReadingResult Read(ExperimentFlagTestFixture fixture, ExperimentRecord record,
        int busy, int count, bool slower)
    {
        var at = record.CreatedAt.AddMinutes(1);
        var gates = new List<GateLaneTimeLedgerRecord>();
        var ticks = new List<TickCpuLedgerRecord>();
        var path = GateHostSampleLedger.ResolveStorePath(fixture.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, new[] { "{", """{"kind":"sample"}""" });
        foreach (var arm in new[] { "on", "off" })
        {
            var arms = new Dictionary<string, string> { [record.Id] = arm };
            for (var i = 0; i < 3; i++)
            {
                var id = $"{arm}-{i}";
                var ms = arm == "off" ? 1000000 : slower ? 1500000 : 500000;
                gates.Add(new(at, id, null, "completed", ms, ms, 0, 0, Version: 2, ExperimentArms: arms));
                ticks.Add(new(at, i, 100, 100, 0, 0, false, Version: 2, ExperimentArms: arms));
                if (arm == "on" && i >= count) continue;
                var p95 = arm == "off" ? 0 : i == 0 ? 1000 : busy;
                var line = JsonSerializer.Serialize(new { kind = "summary", version = 1, gateAttemptId = id,
                    resources = new { busyMillicores = new { p95, peak = 30000 } } });
                SharedJsonlFile.AppendLine(path, line);
                if (i == 0) SharedJsonlFile.AppendLine(path, line);
            }
        }
        var ledgers = ExperimentHostLedgers.Read(fixture.Root) with { GateLaneTimes = gates, TickCpu = ticks };
        return ExperimentReading.Evaluate(record, [], new Dictionary<string, DateTimeOffset>(), [],
            at.AddMinutes(1), gates.Count, ledgers);
    }
}
