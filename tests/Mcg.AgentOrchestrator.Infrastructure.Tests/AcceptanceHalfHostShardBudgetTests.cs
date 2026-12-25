using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceHalfHostShardBudgetTests
{
    [Fact]
    public void PolicyDefaultsOffAndRoundTrips()
    {
        const string key = "acceptanceHalfHostLaneConcurrency";
        Assert.Contains(key, ConductorPolicyBooleanFlags.Names);
        Assert.False(ConductorAutonomyPolicy.Default.AcceptanceHalfHostLaneConcurrency);
        Assert.False(ConductorAutonomyPolicy.Conservative.AcceptanceHalfHostLaneConcurrency);
        foreach (var enabled in new[] { false, true })
        {
            var json = (ConductorAutonomyPolicy.Default with { AcceptanceHalfHostLaneConcurrency = enabled }).ToJson();
            Assert.Equal(enabled, JsonNode.Parse(json)![key]!.GetValue<bool>());
            Assert.Equal(enabled, ConductorAutonomyPolicy.ParseJson(json).AcceptanceHalfHostLaneConcurrency);
        }

        var legacy = JsonNode.Parse(ConductorAutonomyPolicy.Default.ToJson())!.AsObject();
        legacy.Remove(key);
        Assert.False(ConductorAutonomyPolicy.ParseJson(legacy.ToJsonString()).AcceptanceHalfHostLaneConcurrency);
        legacy[key] = null;
        Assert.False(ConductorAutonomyPolicy.ParseJson(legacy.ToJsonString()).AcceptanceHalfHostLaneConcurrency);
        legacy[key] = "true";
        Assert.Throws<FormatException>(() => ConductorAutonomyPolicy.ParseJson(legacy.ToJsonString()));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 6, 1)]
    [InlineData(1, 12, 1)]
    [InlineData(2, 1, 1)]
    [InlineData(2, 6, 1)]
    [InlineData(2, 12, 1)]
    [InlineData(5, 1, 1)]
    [InlineData(5, 6, 3)]
    [InlineData(5, 12, 3)]
    [InlineData(5, 3, 2)]
    [InlineData(5, 0, 1)]
    public void WidthUsesEffectiveBudget(int width, int cores, int expectedHeld)
    {
        Assert.Equal(Math.Min(width, cores), AcceptanceShardConcurrencyBudget.Resolve(width, cores, false));
        Assert.Equal(expectedHeld, AcceptanceShardConcurrencyBudget.Resolve(width, cores, true));
    }
}
