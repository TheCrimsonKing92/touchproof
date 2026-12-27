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

    [Fact]
    public void DefaultBudgetRetainsObservedDay()
    {
        const int entriesPerDay = 26;
        const long meanBytes = (long)(2.55m * 1024 * 1024 * 1024);
        var entries = Enumerable.Range(0, entriesPerDay)
            .Select(index => (new DirectoryInfo($"entry-{index}"), meanBytes)).ToArray();
        var budget = TreeBuildOutputStoreBudget.Resolve(null);

        Assert.Equal(85899345920L, budget);
        Assert.True(entriesPerDay <= TreeBuildOutputStore.EntryLimit);
        Assert.Empty(TreeBuildOutputStore.OverBudget(entries, null, budget));
        var evicted = TreeBuildOutputStore.OverBudget(entries, null, 20L << 30).ToArray();
        Assert.Equal(entries.Take(19).Select(entry => entry.Item1), evicted);
    }

    private static string PolicyJson(string? setting)
    {
        var defaults = ConductorAutonomyPolicy.Default.ToJson();
        return setting is null ? defaults : defaults.Insert(1, $"\"treeOutputStoreMaxBytes\": {setting},");
    }
}
