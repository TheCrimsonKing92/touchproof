using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// The sweep state, database, and filesystem roots belong to this test.
public sealed class TerminalGoalSweepForeignRowReconcileTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("owned-root-sweep-reconcile-");

    [Fact]
    public void Sweep_reports_one_reconciliation_then_zero_and_preserves_the_live_root()
    {
        var dbPath = Path.Combine(_temp.FullName, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        var registry = new OwnedRunRootRegistry(dbPath);
        var storage = new DotnetBuildStorageRoot(Path.Combine(_temp.FullName, "storage"));
        var foreign = Path.Combine(storage.RootPath + "-legacy", "runs", "gone");
        var live = Directory.CreateDirectory(Path.Combine(storage.RootPath, "runs", "live")).FullName;
        var marker = Path.Combine(live, "marker.txt");
        File.WriteAllText(marker, "live contents");
        var clock = new SweepClock();
        var now = clock.GetUtcNow();
        var goneOwner = new SpawnProcessIdentity(int.MaxValue, now, "dotnet");
        using var currentProcess = Process.GetCurrentProcess();
        Assert.True(SpawnProcessIdentityReader.TryRead(currentProcess, out var liveOwner));
        var inspector = new SystemOwnedRunRootProcessInspector();
        Assert.Equal(OwnedRunRootOwnerLiveness.Live, inspector.Inspect(liveOwner).Liveness);
        Assert.Equal(OwnedRunRootOwnerLiveness.Gone, inspector.Inspect(goneOwner).Liveness);

        registry.Register(foreign, OwnedRunRootPurpose.RunAttempt, goneOwner, null, null, now);
        registry.Release(foreign, OwnedRunRootReleaseOutcome.Failed, now);
        registry.MarkCleanupFailure(foreign, "legacy foreign root", now.AddDays(1), now);
        registry.Register(live, OwnedRunRootPurpose.RunAttempt, liveOwner, null, null, now);
        var liveBefore = Assert.Single(registry.ReadBatch(0, 2, now, storage));
        Assert.Equal(OwnedRunRootCleanupState.Pending, liveBefore.CleanupState);
        Assert.Null(liveBefore.ReleasedAt);
        Assert.False(Directory.Exists(foreign));
        AssertRows(OwnedRunRootCleanupState.Blocked);

        var sweepState = new TerminalGoalSweep.OwnedRootSweepState();
        var first = Sweep();

        Assert.Equal(1, first.ForeignRowsReconciledCount);
        Assert.Contains(first.ObserveOnlyReports, line => line.StartsWith(
            "owned-root-reap roots_examined=1 roots_removed=0 foreign_rows_reconciled=1 ", StringComparison.Ordinal));
        AssertRows(OwnedRunRootCleanupState.Removed);

        clock.AdvanceOneSecond();
        var second = Sweep();

        Assert.Equal(0, second.ForeignRowsReconciledCount);
        Assert.Contains(second.ObserveOnlyReports, line => line.StartsWith(
            "owned-root-reap roots_examined=1 roots_removed=0 foreign_rows_reconciled=0 ", StringComparison.Ordinal));
        AssertRows(OwnedRunRootCleanupState.Removed);

        TerminalGoalSweepOwnedRootResult Sweep() => TerminalGoalSweep.ReapOwnedBuildRoots(
            dbPath, reclaimGoalRoots: false, tempRoot: Path.Combine(_temp.FullName, "temp"), clock: clock,
            sweepState: sweepState, storageRoot: storage,
            orchestratorTempParent: Path.Combine(_temp.FullName, "orchestrator-temp"),
            buildRootReapIntervalSeconds: 1,
            reapCore: () => TerminalGoalSweep.ReapOwnedBuildRootsCore(dbPath, storage, sweepState,
                canonicalRepoRoot: _temp.FullName, reclaimGoalRoots: false, timeProvider: clock));

        void AssertRows(OwnedRunRootCleanupState foreignState)
        {
            using var connection = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False;");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM owned_roots";
            Assert.Equal(2L, Assert.IsType<long>(command.ExecuteScalar()));
            command.CommandText = "SELECT cleanup_state FROM owned_roots WHERE canonical_path = $path";
            command.Parameters.AddWithValue("$path", foreign);
            Assert.Equal(foreignState.ToString(), Assert.IsType<string>(command.ExecuteScalar()));

            var liveAfter = Assert.Single(registry.ReadBatch(0, 2, clock.GetUtcNow(), storage));
            Assert.Equal(liveBefore, liveAfter with
            {
                LastUsedAt = liveBefore.LastUsedAt,
                LastCleanupHolder = liveBefore.LastCleanupHolder
            });
            Assert.True(Directory.Exists(live));
            Assert.Equal("live contents", File.ReadAllText(marker));
        }
    }

    public void Dispose() => _temp.Delete(recursive: true);

    private sealed class SweepClock : TimeProvider
    {
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 9, 21, 12, 0, 0, TimeSpan.Zero) + _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public void AdvanceOneSecond() => _elapsed += TimeSpan.FromSeconds(1);
    }
}
