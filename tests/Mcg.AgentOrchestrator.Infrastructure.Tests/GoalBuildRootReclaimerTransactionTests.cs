using Mcg.AgentOrchestrator.Infrastructure;
using SQLitePCL;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: each case opens a second connection only to its fixture's state database.
public sealed class GoalBuildRootReclaimerTransactionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Detached_deletion_releases_the_state_writer_and_retires_only_on_success(bool failDeletion)
    {
        using var fixture = new GoalBuildRootFixture();
        var root = fixture.CreateRoot(GoalBuildRootFixture.Id(1), 1001, register: true);
        var row = Assert.Single(fixture.Index.ReadAll(fixture.Storage));
        var reclaimFolder = Path.Combine(fixture.Storage.RootPath, "goal-root-reclaim");
        using var writer = StateDbConnectionFactory.Open(fixture.Db, StateDbConnectionProfile.ReadWrite,
            busyTimeoutMilliseconds: 0);
        var handle = writer.Handle!;
        string? detachedRoot = null;

        var result = new GoalBuildRootReclaimer(fixture.Storage, new OwnedRunRootRegistry(fixture.Db),
            fixture.Repo, (_, _) => new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited"), path =>
            {
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(handle, "BEGIN IMMEDIATE"));
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(handle, "ROLLBACK"));
                Assert.Equal(reclaimFolder, Path.GetDirectoryName(path));
                Assert.False(Directory.Exists(root));
                Assert.Equal("payload", File.ReadAllText(Path.Combine(path, "payload")));
                Assert.Equal(row.Revision, Assert.Single(fixture.Index.ReadAll(fixture.Storage)).Revision);
                detachedRoot = path;
                if (failDeletion)
                    throw new IOException("fixture recursive deletion failed");
                Directory.Delete(path, recursive: true);
            }).Reclaim(new HashSet<string>(), 1, fixture.Index, [row], SystemGoalBuildRootFileSystem.Instance);

        Assert.NotNull(detachedRoot);
        var target = Assert.Single(result.Targets);
        Assert.False(Directory.Exists(root));
        if (failDeletion)
        {
            Assert.Empty(result.ReclaimedRoots);
            Assert.Contains("fixture recursive deletion failed", Assert.Single(result.Failures));
            Assert.Equal(BuildRootReclaimOutcome.Failed, target.Outcome);
            Assert.Equal("removal-failed", target.Reason);
            Assert.Equal(row.Revision, Assert.Single(fixture.Index.ReadAll(fixture.Storage)).Revision);
            Assert.True(Directory.Exists(detachedRoot));
        }
        else
        {
            Assert.Equal(root, Assert.Single(result.ReclaimedRoots));
            Assert.Empty(result.Failures);
            Assert.Equal(BuildRootReclaimOutcome.Reclaimed, target.Outcome);
            Assert.Empty(fixture.Index.ReadAll(fixture.Storage));
            Assert.False(Directory.Exists(detachedRoot));
        }
    }
}
