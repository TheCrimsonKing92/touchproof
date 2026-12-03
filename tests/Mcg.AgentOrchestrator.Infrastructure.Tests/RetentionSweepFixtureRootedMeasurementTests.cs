using Mcg.AgentOrchestrator.App.Orchestration;

// Parallel-safe: each sweep owns its fixture directory and measurement record.
public sealed class RetentionSweepFixtureRootedMeasurementTests
{
    [Xunit.Fact]
    public void SharedFixtureRun_MeasuresOnlyFixtureRoots()
    {
        using var fixture = new RetentionReclaimFixture();
        Assert.Empty(fixture.StorageHealthMeasurements);

        var result = fixture.Run();

        AssertRootedMeasurement(fixture, result);
    }

    [Xunit.Fact]
    public void PassCostRun_MeasuresOnlyFixtureRoots()
    {
        using var fixture = new RetentionReclaimFixture();
        Assert.Empty(fixture.StorageHealthMeasurements);

        var result = RetentionSweepPassCostTests.Run(fixture);

        AssertRootedMeasurement(fixture, result);
    }

    [Xunit.Fact]
    public void ResumeRun_MeasuresOnlyFixtureRoots()
    {
        using var fixture = new RetentionReclaimFixture();
        Assert.Empty(fixture.StorageHealthMeasurements);

        var result = RetentionSweepResumeTests.Run(fixture);

        AssertRootedMeasurement(fixture, result);
    }

    private static void AssertRootedMeasurement(RetentionReclaimFixture fixture, StorageRetentionResult result)
    {
        Assert.False(result.Failed);
        Assert.DoesNotContain(result.Decisions, decision => decision.Reason == "storage-health-snapshot-failed");

        var roots = Assert.Single(fixture.StorageHealthMeasurements);
        Assert.NotEmpty(roots);
        var fixtureRoot = Path.GetFullPath(fixture.ExecutionDirectory);
        Assert.All(roots, root =>
        {
            var relative = Path.GetRelativePath(fixtureRoot, Path.GetFullPath(root));
            Assert.True(relative is not ("." or "..") && !Path.IsPathRooted(relative)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                $"External root '{root}' is outside fixture '{fixtureRoot}'.");
        });
    }
}
