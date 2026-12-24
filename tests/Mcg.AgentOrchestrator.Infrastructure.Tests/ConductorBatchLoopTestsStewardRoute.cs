using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopTestsStewardRoute : ConductorBatchLoopTests
{
    public ConductorBatchLoopTestsStewardRoute(ITestOutputHelper output) : base(output) { }

    [Xunit.Theory]
    [Xunit.InlineData("A", "NewTestFinding", "reversible")]
    [Xunit.InlineData("B", "ContractClarification", "reversible-with-cost")]
    [Xunit.InlineData("C", "NewTestFinding", "reversible")]
    public async Task Three_recovery_triggers_submit_agent_adjudication_and_record_decision(
        string caseLetter, string cause, string reversibility)
    {
        using var harness = new StewardHarness(caseLetter);
        harness.Seed(caseLetter);
        var output = JsonSerializer.Serialize(new
        {
            kind = "route",
            targetTaskId = harness.Task.Id.Value,
            cause,
            text = "Named failure diagnosis",
            instruction = "Apply the named repair and check the evidence",
            evidenceReferences = new[] { "worker-output=receipt-1" },
            reversibility,
            precedent = "model-proposed-example"
        });
        harness.Model.Reply(output);
        var ticks = new List<BatchTickSummary>();
        var roundCompleted = false;
        void CompleteModelRound()
        {
            if (roundCompleted) return;
            Xunit.Assert.NotNull(harness.Host.CurrentRound);
            harness.Model.Started.Task.GetAwaiter().GetResult();
            harness.Host.CurrentRound!.GetAwaiter().GetResult();
            // Complete the producer between boundaries, after the tick's persistence. Harvest
            // queues the route; only the next captured batch may apply it (same two-tick budget).
            harness.Host.ServiceTick(harness.Kernel);
            Xunit.Assert.Equal(OperatorIntentStatus.Pending,
                Xunit.Assert.Single(harness.Intents.ListForGoalAsync(harness.Goal.Id.Value)
                    .GetAwaiter().GetResult()).Status);
            roundCompleted = true;
        }
        var stopPath = Path.Combine(harness.Root, "stop.signal");
        var summary = new ConductorBatchLoop(operatorIntents: harness.Coordinator)
            .WithSteward(harness.Host).Run(
                harness.Kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative,
                stopPath, maxIterations: 2,
                watchInterval: TimeSpan.FromMilliseconds(1),
                sleepFunc: _ =>
                {
                    if (harness.Task.Status == WorkTaskStatus.Assigned) return true;
                    CompleteModelRound();
                    return false;
                },
                keepAliveWhenIdle: true, persistGoalTick: (_, _) => { },
                onTick: tick =>
                {
                    ticks.Add(tick);
                    if (harness.Task.Status == WorkTaskStatus.Assigned)
                        File.WriteAllText(stopPath, "stop");
                    else
                        CompleteModelRound();
                });
        Xunit.Assert.InRange(summary.Ticks, 1, 2);
        Xunit.Assert.Equal(1, harness.Model.Calls);
        var intent = (await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value)).Single();
        Xunit.Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        Xunit.Assert.Equal(OperatorActorKind.Agent, intent.ActorKind);
        Xunit.Assert.Equal(OperatorIntentAdjudication.StewardAssurance, intent.AuthenticationAssurance);
        Xunit.Assert.Equal(OperatorIntentStatus.Applied, intent.Status);
        Xunit.Assert.Equal(WorkTaskStatus.Assigned, harness.Task.Status);
        Xunit.Assert.Equal(Enum.Parse<RetryCause>(cause), harness.Task.PendingRetryCause);
        Xunit.Assert.Contains("Named failure diagnosis", harness.Task.AcceptedRetryFeedback?.Message);
        Xunit.Assert.Contains("Current refined acceptance criteria", harness.Task.AcceptedRetryFeedback?.Message);
        Xunit.Assert.Contains("Decision procedure", harness.Task.AcceptedRetryFeedback?.Message);
        var decision = await harness.Decisions.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Xunit.Assert.NotNull(decision?.Receipt);
        Xunit.Assert.Equal(reversibility == "reversible" ? DecisionReversibility.Reversible :
            DecisionReversibility.ReversibleWithCost, decision.Receipt.Reversibility);
        Xunit.Assert.Contains($"steward-case={caseLetter}", decision.Receipt.PrecedentRef);
        Xunit.Assert.Contains("trigger=", decision.Receipt.PrecedentRef);
        Xunit.Assert.Equal(EffectReceiptStatus.Applied, decision.Effect?.Status);
    }
}
