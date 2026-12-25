using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: isolated policy and experiment store, scoped CLI output capture.
public sealed class HalfHostGateWidthExperimentSpecTests
{
    [Fact]
    public async Task SubmittedSpecReadsZeroOfTwentyGatesOverEarlierLedgerGates()
    {
        using var fixture = new ExperimentFlagTestFixture();
        string Execute(string[] args) => CaptureConsole(() =>
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? current = null;
            Assert.False(CliCommandDispatcher.ExecuteCommand(args, new AgentOrchestratorKernel(), fixture.Workspace,
                ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current));
        });

        var ledger = GateLaneTimeLedger.ResolveStorePath(fixture.Workspace.ExecutionDirectory);
        var beforeRegistration = DateTimeOffset.UtcNow;
        for (var i = 1; i <= 38; i++)
        {
            var observed = beforeRegistration.AddMinutes(-i);
            GateLaneTimeLedger.Append(ledger, new(observed, $"attempt-{i}", "earlier-goal", "completed", 1000, 1000, 0, 0));
        }

        var path = Path.Combine(FindRepositoryRoot(), "docs", "experiments", "half-host-gate-width.json");
        Execute(["experiment-add", "--spec", path]);
        var record = Assert.Single(await fixture.Experiments.ListOpenAsync());
        var shown = Execute(["experiment-show", record.Id, "--as-of", record.CreatedAt.AddMinutes(5).ToString("O")]);
        Assert.Contains("stop rule: 0 of 20 gates (not met)", shown);
    }

    [Fact]
    public async Task SubmittedSpecSupportsAlternatingReadingAndBothArmStamps()
    {
        using var fixture = new ExperimentFlagTestFixture();
        string Execute(string[] args) => CaptureConsole(() =>
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? current = null;
            Assert.False(CliCommandDispatcher.ExecuteCommand(args, new AgentOrchestratorKernel(), fixture.Workspace,
                ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current));
        });

        var path = Path.Combine(FindRepositoryRoot(), "docs", "experiments", "half-host-gate-width.json");
        var output = Execute(["experiment-add", "--spec", path]);
        Assert.StartsWith("experiment: ", output);
        var id = output.Trim()["experiment: ".Length..];
        var record = Assert.Single(await fixture.Experiments.ListOpenAsync());
        Assert.Equal(id, record.Id);
        var spec = record.Spec;
        Assert.Contains("1.5", spec.Hypothesis);
        Assert.Contains("10 held and 10 unheld", spec.Hypothesis);
        Assert.Contains("gate-stats host", spec.Hypothesis);
        Assert.Contains("13 or fewer", spec.Hypothesis);
        Assert.Contains("inconclusive", spec.Hypothesis);
        Assert.Equal(ExperimentBaselineKind.AlternatingGates, spec.Baseline.Kind);
        Assert.Equal(ExperimentInterventionKind.ConfigFlag, spec.Intervention.Kind);
        Assert.Equal(new ExperimentFlagTarget(ExperimentFlagFileKind.ConductorPolicy,
            "acceptanceHalfHostLaneConcurrency", true), spec.Intervention.FlagTarget);
        Assert.Equal("gate-seconds", Assert.Single(spec.Metrics));
        Assert.Equal("tick-cpu-ms", spec.Guardrail.Metric);
        Assert.Equal(new ExperimentCondition("tick-cpu-ms", ">", 25), spec.Guardrail.BreachIf);
        Assert.Equal(new ExperimentStopRule(20, ExperimentStopUnit.Gates), spec.StopRule);
        Assert.Equal(new ExperimentCondition("gate-seconds", "<=", 50), Assert.Single(spec.DecisionRule.KeepIf));
        Assert.Equal(new ExperimentCondition("gate-seconds", ">", 50), Assert.Single(spec.DecisionRule.RevertIf));

        var shown = Execute(["experiment-show", id, "--as-of", "2026-12-25T00:00:00Z"]);
        Assert.Contains("reading: inconclusive", shown);
        foreach (var enabled in new[] { true, false })
        {
            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceHalfHostLaneConcurrency = enabled };
            File.WriteAllText(fixture.PolicyPath, policy.ToJson());
            Assert.Equal(enabled ? "on" : "off", ExperimentArmStamp.Resolve(fixture.Root)![id]);
        }
    }
}
