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

    private static ExperimentSpec WindowTrial(string arm = "after", string op = "<=")
    {
        var spec = Trial();
        return spec with
        {
            Baseline = ExperimentFlagTestFixture.Spec().Baseline with { MinGateSeconds = 200 },
            StopRule = new(3, ExperimentStopUnit.Gates),
            DecisionRule = spec.DecisionRule with { HostPreconditions = [Limit with { Arm = arm, Op = op }] }
        };
    }

    [Fact]
    public void ValidateWindowHostConditionArms()
    {
        CliExperimentCommands.ValidateExperimentSpec(WindowTrial());
        CliExperimentCommands.ValidateExperimentSpec(WindowTrial("before"));
        var spec = Trial();
        foreach (var invalid in new[] { WindowTrial("on"), WindowTrial("off"),
            WindowTrial("before") with { Baseline = spec.Baseline },
            WindowTrial("after") with { Baseline = spec.Baseline } })
        {
            var error = Assert.Throws<ArgumentException>(() => CliExperimentCommands.ValidateExperimentSpec(invalid));
            Assert.Contains("decisionRule.hostPreconditions", error.Message);
            Assert.Contains(invalid.Baseline.Kind == ExperimentBaselineKind.BeforeAfterWindow
                ? "before or after" : "on or off", error.Message);
        }
        foreach (var baseline in new ExperimentBaseline[]
        {
            new(ExperimentBaselineKind.TwinGoal, TwinGoalId: "aaaa", ComparisonGoalId: "cccc"),
            new(ExperimentBaselineKind.GoalCohort, BaselineGoalIds: ["aaaa", "bbbb"], ComparisonGoalIds: ["cccc", "dddd"])
        })
        {
            var error = Assert.Throws<ArgumentException>(() =>
                CliExperimentCommands.ValidateExperimentSpec(spec with { Baseline = baseline }));
            Assert.Contains("decisionRule.hostPreconditions: requires an alternating-gates baseline.", error.Message);
        }
    }

    [Theory]
    [InlineData("after", "<=", 23100, 3, "inconclusive", "median=23.1 over 3 gates")]
    [InlineData("after", "<=", 12000, 3, "keep", "")]
    [InlineData("after", "<=", 12000, 2, "inconclusive", "median=6.5 over 2 gates (insufficient data, need 3)")]
    [InlineData("before", "<=", 23100, 3, "keep", "")]
    [InlineData("before", ">", 12000, 3, "inconclusive", "median=0 over 3 gates")]
    public void WindowHostEvidenceOnlyGatesKeep(string arm, string op, int busy, int count, string expected, string evidence)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var reading = ReadWindow(fixture.Add(WindowTrial(arm, op)), busy, count);
        Assert.False(reading.GuardrailBreached);
        Assert.Equal(expected, reading.Verdict);
        if (expected == "inconclusive")
            Assert.Contains($"busy-cores p95 arm={arm} {evidence}, required {op} 13", reading.Reason);
    }

    [Theory]
    [InlineData(23100, false)]
    [InlineData(12000, true)]
    public void WindowKeepAtStopRequiresHostEvidence(int busy, bool eligible)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = fixture.Add(WindowTrial());
        fixture.Submit(record.Id);
        fixture.Tick();
        record = fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!;
        Assert.False(record.Spec.Intervention.FlagTarget!.PriorValue);
        var reading = ReadWindow(record, busy, 3);
        Assert.True(reading.StopRuleMet);
        var controller = new ConductorExperimentFlagKeepController(fixture.Experiments,
            () => new BacklogStore(fixture.Workspace.BacklogStorePath), fixture.Flags);
        Assert.Equal(eligible, controller.TryKeep(record, reading, record.CreatedAt.AddHours(1)));
        Assert.Equal(eligible, File.Exists(fixture.Workspace.BacklogStorePath));
        Assert.Equal(eligible ? ExperimentOutcomeState.Confirmed : ExperimentOutcomeState.Open,
            fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!.Outcome);
    }

    private static ExperimentReadingResult ReadWindow(ExperimentRecord record, int busy, int count)
    {
        var start = record.Spec.Baseline.Until!.Value;
        var gates = new List<GateLaneTimeLedgerRecord>();
        var ticks = new List<TickCpuLedgerRecord>();
        var summaries = new List<ExperimentGateHostSummary>();
        void AddGate(string id, DateTimeOffset at, int ms, int? p95)
        {
            gates.Add(new(at, id, null, "completed", ms, ms, 0, 0, Version: 2));
            ticks.Add(new(at, ticks.Count, 100, 100, 0, 0, false, Version: 2));
            if (p95 is { } value)
                summaries.Add(new("summary", 1, id, null, new() { ["busyMillicores"] = new(30000, (ulong)value) }));
        }

        for (var i = 0; i < 3; i++)
        {
            AddGate($"before-{i}", start.AddHours(-12), 1000000, 0);
            AddGate($"after-{i}", start.AddHours(1), 500000, i >= count ? null : i == 0 ? 1000 : busy);
        }
        AddGate("below-minimum", start, 100000, 0);
        var asOf = start.AddHours(2);
        AddGate("outside-window", asOf, 500000, 0);
        var ledgers = new ExperimentHostLedgers(gates, ticks, HostSummaries: summaries);
        return ExperimentReading.Evaluate(record, [], new Dictionary<string, DateTimeOffset>(), [],
            asOf, ledgers.CompletedGateCount(start, asOf, record.Spec.Baseline.MinGateSeconds), ledgers);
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
