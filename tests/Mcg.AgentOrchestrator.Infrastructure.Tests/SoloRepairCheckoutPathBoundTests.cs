// Parallel-safe: reads the test checkout's Git index and measures paths without creating them.
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

[LiveTreeStructural]
public sealed class SoloRepairCheckoutPathBoundTests
{
    private const string RepresentativeRoot = @"C:\example\workspaces\checkout-path-test";
    private const string StatePath = RepresentativeRoot + @"\.orchestrator\state.db";
    private const string RepairKey = "solo-repair-check";

    [Fact]
    public void Local_and_remote_checkouts_fit_the_longest_tracked_path()
    {
        Assert.Equal(259, SoloRepairCheckoutLayout.MaxFullPathLength);
        var longestPath = ReadLongestTrackedPath();
        var localPurposeDirectory = Path.Combine(OrchestratorTempRoot.GetRoot(RepresentativeRoot), "tmp",
            SoloRepairCheckoutLayout.LocalPurpose);
        var local = SoloRepairCheckoutLayout.LocalPath(localPurposeDirectory, StatePath, RepairKey);
        var remote = SoloRepairCheckoutLayout.RemotePath(RepresentativeRoot, StatePath, RepairKey);
        var shortKey = SoloBaselineRepairStore.Key(StatePath, RepairKey)[..8];

        Assert.Equal(shortKey, Path.GetFileName(local));
        Assert.Equal("solo-repair-" + shortKey, Path.GetFileName(remote));
        AssertFits(Path.Combine(local, longestPath));
        AssertFits(Path.Combine(remote, longestPath));
    }

    [Fact]
    public void Historical_remote_checkout_exceeds_the_bound()
    {
        var longestPath = ReadLongestTrackedPath();
        var fullKey = SoloBaselineRepairStore.Key(StatePath, RepairKey);
        Assert.Equal(64, fullKey.Length);
        var historicalPath = Path.Combine(RepresentativeRoot, GoalWorktrees.DirectoryName,
            "solo-repair-" + fullKey, longestPath);

        Assert.True(historicalPath.Length > SoloRepairCheckoutLayout.MaxFullPathLength,
            $"Expected the historical path to exceed {SoloRepairCheckoutLayout.MaxFullPathLength} characters, " +
            $"but it has {historicalPath.Length}: {historicalPath}");
    }

    private static string ReadLongestTrackedPath()
    {
        Assert.Equal(40, RepresentativeRoot.Length);
        var root = VerifiedRepositoryRoot.Find();
        string[] arguments = ["ls-files", "-z", "--cached", "--deduplicate"];
        var result = InfrastructureTestSupport.RunFixtureGit(root, arguments,
            () => GitCli.RunWithRawUtf8Output(root, arguments));
        Assert.True(result.Succeeded && !result.DrainTimedOut,
            $"git ls-files exited {result.ExitCode}, drain timeout {result.DrainTimedOut}: {result.Error}");
        Assert.EndsWith("\0", result.Output);

        var paths = result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(paths);
        return paths.MaxBy(path => path.Length)!.Replace('/', Path.DirectorySeparatorChar);
    }

    private static void AssertFits(string path) =>
        Assert.True(path.Length <= SoloRepairCheckoutLayout.MaxFullPathLength,
            $"Path has {path.Length} characters, exceeding {SoloRepairCheckoutLayout.MaxFullPathLength}: {path}");
}
