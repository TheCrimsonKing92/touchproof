using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns its workspace, policy and intent database.
public sealed class ExperimentDecideFlagRestoreTests
{
    [Theory]
    [InlineData(true, "inconclusive")]
    [InlineData(true, "refuted")]
    [InlineData(false, "inconclusive")]
    [InlineData(false, "refuted")]
    public void BothPathsQueueAttributedRestoreBeforeDecision(bool cli, string outcome)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = Applied(fixture);
        Decide(fixture, record.Id, cli, outcome);
        var restore = Assert.Single(Restores(fixture));
        Assert.Equal($"experiment-revert-flag:{record.Id}", restore.IdempotencyKey);
        Assert.Equal(OperatorIntentStatus.Pending, restore.Status);
        Assert.Equal(cli ? "operator" : "reviewer", restore.Actor);
        Assert.Equal(cli ? "cli" : "owner-console", restore.Channel);
        Assert.Equal("local-process", restore.AuthenticationAssurance);
        Assert.Equal(OperatorActorKind.Human, restore.ActorKind);
        Assert.Equal(record.Id, JsonSerializer.Deserialize<ExperimentRevertFlagOperatorIntentPayload>(
            restore.PayloadJson, OperatorIntentJson.Options)!.ExperimentId);
        Assert.True(Enabled(fixture));
        fixture.Tick();
        Assert.Equal(OperatorIntentStatus.Applied, fixture.Result(restore).Status);
        Assert.False(Enabled(fixture));
    }

    [Theory]
    [InlineData(true, "confirmed", true, true)]
    [InlineData(false, "confirmed", true, true)]
    [InlineData(true, "refuted", false, true)]
    [InlineData(false, "inconclusive", true, false)]
    public void IneligibleDecisionsLeaveFlagAlone(bool cli, string outcome, bool alternating, bool applied)
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = applied ? Applied(fixture, alternating) : fixture.Add(Alternating());
        Decide(fixture, record.Id, cli, outcome);
        Assert.Empty(Restores(fixture));
        Assert.Equal(applied, Enabled(fixture));
    }

    [Fact]
    public void ReusesConductorRestoreAfterInterruptedDecision()
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = Applied(fixture);
        var existing = fixture.Submit(record.Id, true, OperatorIntentAdjudication.StewardAssurance,
            $"experiment-revert-flag:{record.Id}", "conductor", "conductor-experiment-revert", OperatorActorKind.Agent);
        Decide(fixture, record.Id, false, "inconclusive");
        var restore = Assert.Single(Restores(fixture));
        Assert.Equal(existing.Id, restore.Id);
        Assert.Equal("conductor", restore.Actor);
        fixture.Tick();
        Assert.False(Enabled(fixture));
    }

    [Fact]
    public void RejectedRestoreAbortsDecision()
    {
        using var fixture = new ExperimentFlagTestFixture();
        var record = Applied(fixture);
        var rejected = fixture.Submit(record.Id, true, "unverified", $"experiment-revert-flag:{record.Id}");
        fixture.Tick();
        Assert.Equal(OperatorIntentStatus.Rejected, fixture.Result(rejected).Status);
        Assert.Throws<InvalidOperationException>(() => Decide(fixture, record.Id, false, "refuted"));
        Assert.Equal(ExperimentOutcomeState.Open, fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!.Outcome);
        Assert.True(Enabled(fixture));
    }

    private static ExperimentSpec Alternating() => ExperimentFlagTestFixture.Spec() with
    {
        Baseline = new(ExperimentBaselineKind.AlternatingGates)
    };

    private static ExperimentRecord Applied(ExperimentFlagTestFixture fixture, bool alternating = true)
    {
        var record = fixture.Add(alternating ? Alternating() : ExperimentFlagTestFixture.Spec());
        fixture.Submit(record.Id);
        fixture.Tick();
        Assert.True(Enabled(fixture));
        return fixture.Experiments.ResolveAsync(record.Id).GetAwaiter().GetResult()!;
    }

    private static bool Enabled(ExperimentFlagTestFixture fixture) =>
        ConductorAutonomyPolicy.ParseJson(File.ReadAllText(fixture.PolicyPath)).BuildGcConserveMemory;

    private static IEnumerable<OperatorIntentRecord> Restores(ExperimentFlagTestFixture fixture) =>
        fixture.Intents.ListForGoalAsync(OperatorIntentScopes.Workspace).GetAwaiter().GetResult()
            .Where(intent => intent.Verb == OperatorIntentVerbs.ExperimentRevertFlag);

    private static void Decide(ExperimentFlagTestFixture fixture, string id, bool cli, string outcome)
    {
        if (cli)
        {
            var context = new CliExecutionContext(new AgentOrchestratorKernel(), fixture.Workspace,
                new InMemoryModelProviderRegistry([]), AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), null);
            Assert.False(CliExperimentCommands.TryExecute("experiment-decide", ["experiment-decide", id,
                "--outcome", outcome, "--evidence", "receipt", "--action", "close"], context));
        }
        else
        {
            var payload = new ExperimentDecideOperatorIntentPayload(id, outcome, "receipt", "close");
            var intent = new OperatorIntentRecord(Guid.NewGuid().ToString("n"), "decide", OperatorIntentVerbs.ExperimentDecide,
                OperatorIntentScopes.Workspace, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options),
                [], "reviewer", "owner-console", "local-process", ExperimentFlagTestFixture.Now);
            new ExperimentDecideIntentHandler(fixture.Workspace.ExperimentStorePath, () => fixture.Intents).Apply(intent);
        }
        var decision = fixture.Experiments.ResolveAsync(id).GetAwaiter().GetResult()!.Decision!;
        Assert.Equal(ExperimentDecisionApplier.ParseOutcome(outcome), decision.Outcome);
        Assert.Equal("receipt", decision.Evidence);
        Assert.Equal("close", decision.Action);
    }
}
