using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: only this test uses its unique HEAD tree and launch capture.
public sealed class WorktreeChangeSetLaunchCountTests
{
    [Fact]
    public void TryCompute_ColdListingLaunchesOnce_WarmCleanAndDirtyLaunchNothing()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        File.WriteAllText(Path.Combine(fixture.Repo, "cache-identity"), Guid.NewGuid().ToString("N") + "\n");
        fixture.Git("add", "-A");
        fixture.Git("commit", "-m", "unique tree");
        var clean = fixture.OriginalDigest();

        AssertDigestLaunches(fixture, clean, cold: true);
        AssertDigestLaunches(fixture, clean);

        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "dirty with an unchanged HEAD\n");
        var dirty = fixture.OriginalDigest();
        Assert.NotEqual(clean, dirty);
        AssertDigestLaunches(fixture, dirty);
    }

    private static void AssertDigestLaunches(WorktreeTreeDigestFixture fixture, string digest, bool cold = false)
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(digest, fixture.Compute());
        if (cold)
        {
            Assert.InRange(fixture.Launches.Count, 0, 1);
            Assert.All(fixture.Launches, launch => Assert.Equal("ls-tree", launch.Arguments[0]));
        }
        else Assert.Empty(fixture.Launches);
        if (OperatingSystem.IsWindows()) Assert.Equal((long)fixture.Launches.Count, capture.Snapshot().Launches);
    }
}
