namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[Collection(IsolatedProcessSpawningShardCollections.ShardE)]
public sealed class LaunchStrategyBenchmarkSmokeTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Theory(Skip = "Requires Windows native process launches.", SkipUnless = nameof(IsWindows))]
    [InlineData((int)LaunchStrategyBenchmark.Strategy.CurrentLock)]
    [InlineData((int)LaunchStrategyBenchmark.Strategy.SharedParentHelper)]
    [InlineData((int)LaunchStrategyBenchmark.Strategy.PerWorkerParentHelper)]
    [InlineData((int)LaunchStrategyBenchmark.Strategy.CreatorProcesses)]
    public void EachWidthReturnsEveryLaunchWithItsOwnRedirectedOutput(int strategyId)
    {
        var strategy = (LaunchStrategyBenchmark.Strategy)strategyId;
        var cells = LaunchStrategyBenchmark.Run(strategy);
        Assert.Equal(8, cells.Count);
        foreach (var workload in new[] { LaunchStrategyBenchmark.Workload.SmallExe, LaunchStrategyBenchmark.Workload.Git })
        foreach (var width in new[] { 1, 2, 4, 8 })
        {
            var cell = Assert.Single(cells, x => x.Strategy == strategy && x.Workload == workload && x.Width == width);
            Assert.Equal(8, cell.Returns.Length);
            Assert.Equal(8, cell.Returns.Select(launch => launch.Expected).Distinct().Count());
            foreach (var launch in cell.Returns)
            {
                Assert.Equal(0, launch.Result.ExitCode);
                Assert.Empty(launch.Result.Stderr);
                Assert.Equal(launch.Expected + "\n", launch.Result.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal));
            }
        }
    }
}
