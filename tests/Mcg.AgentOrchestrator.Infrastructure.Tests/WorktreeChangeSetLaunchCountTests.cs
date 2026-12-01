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

        AssertDigestLaunches(fixture, clean, "ls-tree");
        AssertDigestLaunches(fixture, clean);

        File.WriteAllText(Path.Combine(fixture.Repo, "tracked.txt"), "dirty with an unchanged HEAD\n");
        var dirty = fixture.OriginalDigest();
        Assert.NotEqual(clean, dirty);
        AssertDigestLaunches(fixture, dirty);
    }

    private static void AssertDigestLaunches(WorktreeTreeDigestFixture fixture, string digest, params string[] expected)
    {
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(digest, fixture.Compute());
        Assert.Equal(expected, fixture.Launches.Select(launch => launch.Arguments[0]));
        if (OperatingSystem.IsWindows()) Assert.Equal((long)expected.Length, capture.Snapshot().Launches);
    }
}
