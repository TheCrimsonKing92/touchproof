using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class TreeBuildOutputStoreBudgetTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("null", null)]
    [InlineData("1048576", 1048576L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("0", 0L)]
    public void Policy_RoundTripsTheTypedBudgetAndDefaultsWhenOmitted(string? setting, long? expected)
    {
        var policy = ConductorAutonomyPolicy.ParseJson(PolicyJson(setting));
        Assert.Equal(expected, policy.TreeOutputStoreMaxBytes);
        Assert.Equal(expected, ConductorAutonomyPolicy.ParseJson(policy.ToJson()).TreeOutputStoreMaxBytes);
        Assert.Equal(expected ?? TreeBuildOutputStoreBudget.DefaultMaxBytes,
            TreeBuildOutputStoreBudget.Resolve(policy.TreeOutputStoreMaxBytes));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("\"abc\"")]
    [InlineData("\"1024\"")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1e3")]
    [InlineData("9223372036854775808")]
    public void Policy_RejectsInvalidExplicitBudgets(string setting) =>
        Assert.Contains("treeOutputStoreMaxBytes",
            Assert.Throws<FormatException>(() => ConductorAutonomyPolicy.ParseJson(PolicyJson(setting))).Message);

    private static string PolicyJson(string? setting)
    {
        var defaults = ConductorAutonomyPolicy.Default.ToJson();
        return setting is null ? defaults : defaults.Insert(1, $"\"treeOutputStoreMaxBytes\": {setting},");
    }
}
