namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class TreeBuildOutputStoreBudgetTests
{
    [Theory]
    [InlineData(null, TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("   ", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("-1", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("abc", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("1.5", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("1e3", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("1,024", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData("9223372036854775808", TreeBuildOutputStoreBudget.DefaultMaxBytes)]
    [InlineData(" +1048576 ", 1048576L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("0", 0L)]
    public void Resolve_UsesNonNegativeInt64OrDefault(string? setting, long expected)
    {
        var result = TreeBuildOutputStoreBudget.Resolve(name =>
        {
            Assert.Equal("MCG_TREE_OUTPUT_STORE_MAX_BYTES", name);
            return setting;
        });

        Assert.Equal(expected, result);
    }
}
