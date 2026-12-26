using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopTestsStewardHarvestVersion
{
    [Xunit.Fact]
    public async Task Unchanged_failed_attempt_uses_harvest_version_after_goal_save()
    {
        using var harness = new StewardHarness("B");
        StewardHarvestFixture.SeedPlannerFailure(harness);
        long version = 7;
        var host = StewardHarvestFixture.CreateHost(harness, _ => version);
        harness.Model.Reply(StewardHarvestFixture.Route(harness));

        host.ServiceTick(harness.Kernel);
        await harness.Model.Started.Task;
        await host.CurrentRound!;
        version = 8;
        host.ServiceTick(harness.Kernel);

        var intent = Xunit.Assert.Single(await harness.Intents.ListForGoalAsync(harness.Goal.Id.Value));
        Xunit.Assert.Equal(OperatorIntentVerbs.Adjudicate, intent.Verb);
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(intent.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Xunit.Assert.Equal(8, payload?.ExpectedGoalStateVersion);
        var decisions = File.ReadAllText(harness.ConductPath);
        Xunit.Assert.Contains("reason=route-submitted", decisions);
        Xunit.Assert.Contains("claimed_goal_version=7 harvest_goal_version=8", decisions);
        Xunit.Assert.DoesNotContain("reason=trigger-superseded", decisions);
    }
}
