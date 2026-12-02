using Mcg.AgentOrchestrator.App.Orchestration;

public sealed class FixtureRootedStorageHealthWriterTests
{
    [Fact]
    public void RetentionSweepMeasuresOnlyRootsInsideFixture()
    {
        using var fixture = new RetentionReclaimFixture();
        var measurements = new List<(IReadOnlyList<string> Roots, StorageHealthMeasurement.Report Report)>();
        var storage = new FixtureRootedStorageHealthWriter(fixture.ExecutionDirectory,
            (roots, report) => measurements.Add((roots, report)));
        var expectedPatterns = OrchestratorArtifactRegistry.ForStorageHealth(null)
            .Where(entry => entry.ExternalRoot is not null)
            .Select(entry => entry.Pattern)
            .ToArray();
        Assert.NotEmpty(expectedPatterns);

        var fixturePrefix = Path.GetFullPath(fixture.ExecutionDirectory) + Path.DirectorySeparatorChar;
        var expectedRoots = new List<string>();
        for (var index = 0; index < expectedPatterns.Length; index++)
        {
            var entry = Assert.Single(storage.Entries, entry => entry.Pattern == expectedPatterns[index]);
            Assert.NotNull(entry.ExternalRoot);
            var root = entry.ExternalRoot();
            Assert.StartsWith(fixturePrefix, root, StringComparison.Ordinal);
            Assert.DoesNotContain(root, expectedRoots);
            expectedRoots.Add(root);
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "payload.bin"), new byte[index + 1]);
        }

        var result = StorageRetentionMaintenance.Run(fixture.LogDirectory, fixture.OrchestratorDirectory,
            fixture.ExecutionDirectory, [], RetentionReclaimFixture.Now,
            mtpResultsRoot: Path.Combine(fixture.ExecutionDirectory, "empty-mtp"),
            storageHealthSnapshotWriter: storage.Writer,
            hostSharedCacheOwnership: new(false, null));

        Assert.False(result.Failed);
        Assert.DoesNotContain(result.Decisions, decision => decision.Reason == "storage-health-snapshot-failed");
        Assert.True(File.Exists(Path.Combine(fixture.OrchestratorDirectory, StorageHealthSnapshotWriter.FileName)));
        var measurement = Assert.Single(measurements);
        Assert.Equal<string>(expectedRoots, measurement.Roots);
        Assert.All(measurement.Roots, root => Assert.StartsWith(fixturePrefix, root, StringComparison.Ordinal));

        for (var index = 0; index < expectedPatterns.Length; index++)
        {
            var row = Assert.Single(measurement.Report.Classes, row => row.Pattern == expectedPatterns[index]);
            Assert.Equal(1L, row.Files);
            Assert.Equal(index + 1L, row.Bytes);
        }
    }

    [Fact]
    public void GuardRejectsExternalRootOutsideFixture()
    {
        using var fixture = new RetentionReclaimFixture();
        var entry = OrchestratorArtifactRegistry.ForStorageHealth(null).First(entry => entry.ExternalRoot is not null);
        var fixtureRoot = fixture.ExecutionDirectory;
        var sibling = fixtureRoot + "-sibling";
        string[] escapingRoots = [sibling, Path.Combine(fixtureRoot, "..", Path.GetFileName(sibling)), fixtureRoot];

        foreach (var root in escapingRoots)
        {
            var exception = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                FixtureRootedStorageHealthWriter.AssertExternalRootsInside(fixtureRoot,
                    [entry with { ExternalRoot = () => root }]));
            Assert.Contains($"External root '{root}' is outside its fixture", exception.Message, StringComparison.Ordinal);
        }
    }
}
