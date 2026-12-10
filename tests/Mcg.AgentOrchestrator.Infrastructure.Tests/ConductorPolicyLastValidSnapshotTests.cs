// Parallel-safe: each test owns its temporary directory.
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core.Conductor;

public sealed class ConductorPolicyLastValidSnapshotTests
{
    [Fact]
    public void Write_PublishesOnlyTheSnapshotAndSkipsAnUnchangedPolicy()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var snapshotDirectory = Path.Combine(root.FullName, ".orchestrator");
            var snapshotPath = ConductorPolicyLastValidSnapshot.PathFor(snapshotDirectory);
            var policy = ConductorAutonomyPolicy.Conservative with { Name = "Snapshot regression" };

            Assert.Null(ConductorPolicyLastValidSnapshot.Write(snapshotDirectory, policy));
            Assert.Equal(snapshotPath, Assert.Single(Directory.GetFileSystemEntries(snapshotDirectory)));
            var originalBytes = File.ReadAllBytes(snapshotPath);
            var originalWriteTime = File.GetLastWriteTimeUtc(snapshotPath);

            File.SetLastWriteTimeUtc(snapshotPath, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var sentinelWriteTime = File.GetLastWriteTimeUtc(snapshotPath);
            Assert.NotEqual(originalWriteTime, sentinelWriteTime);

            Assert.Null(ConductorPolicyLastValidSnapshot.Write(snapshotDirectory, policy));
            Assert.Equal(sentinelWriteTime, File.GetLastWriteTimeUtc(snapshotPath));
            Assert.Equal(originalBytes, File.ReadAllBytes(snapshotPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
