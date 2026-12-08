using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each test uses a private registry and local inspection fakes.
public sealed class OwnedRunRootForeignRowReconcilerTests
{
    private static readonly DateTimeOffset RecordedAt = new(2026, 9, 21, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reconcile_requires_all_three_proofs_and_leaves_other_rows_untouched()
    {
        using var fixture = new Fixture();
        fixture.Seed(fixture.Storage.RootPath, "configured-with-all-proofs");
        var eligible = fixture.Seed(fixture.LegacyRoot, "eligible");
        fixture.Registry.MarkCleanupFailure(eligible, "legacy block", RecordedAt.AddDays(1), RecordedAt);
        fixture.Seed(fixture.LegacyRoot, "unreleased", released: false);
        fixture.Seed(fixture.LegacyRoot, "live", liveness: OwnedRunRootOwnerLiveness.Live);
        fixture.Seed(fixture.LegacyRoot, "mismatched", liveness: OwnedRunRootOwnerLiveness.Mismatched);
        fixture.Seed(fixture.LegacyRoot, "unknown-owner", liveness: OwnedRunRootOwnerLiveness.Unknown);
        fixture.Seed(fixture.LegacyRoot, "present", directoryExists: true);
        fixture.Seed(fixture.LegacyRoot, "unverified-directory", directoryExists: null);
        fixture.Seed(fixture.LegacyRoot + "-second", "live", liveness: OwnedRunRootOwnerLiveness.Live);

        var before = fixture.ReadRows();
        Assert.Equal(OwnedRunRootCleanupState.Blocked.ToString(), before[eligible].CleanupState);

        var result = fixture.Reconciler.Reconcile(maxRows: 10);

        var after = fixture.ReadRows();
        Assert.Equal(before.Count - 1, result.ExaminedCount);
        Assert.Equal(1, result.ReconciledCount);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(OwnedRunRootCleanupState.Removed.ToString(), after[eligible].CleanupState);
        foreach (var (path, row) in before)
        {
            if (path != eligible)
                Assert.Equal(row.Values, after[path].Values);
        }
        Assert.Empty(fixture.FileSystem.DeletedPaths);
    }

    [Fact]
    public void Reconcile_bounds_candidates_in_id_order_and_excludes_final_rows()
    {
        using var fixture = new Fixture();
        fixture.Seed(fixture.Storage.RootPath, "configured");
        var finalized = fixture.Seed(fixture.LegacyRoot, "already-final");
        fixture.Registry.MarkRemoved(finalized, RecordedAt);
        var pending = fixture.Seed(fixture.LegacyRoot, "z-unreleased", released: false);
        var eligible = fixture.Seed(fixture.LegacyRoot, "a-eligible");

        Assert.Equal([pending, eligible], fixture.Registry.ReadForeignBatch(fixture.Storage, 2)
            .Select(row => row.CanonicalPath).ToArray());
        Assert.Equal(new OwnedRunRootForeignRowReconcileResult(1, 0), fixture.Reconciler.Reconcile(1));
        Assert.Equal(new OwnedRunRootForeignRowReconcileResult(2, 1), fixture.Reconciler.Reconcile(2));
        Assert.Equal(new OwnedRunRootForeignRowReconcileResult(1, 0), fixture.Reconciler.Reconcile(2));
        Assert.Empty(fixture.FileSystem.DeletedPaths);
    }

    private sealed record RowSnapshot(string CleanupState, string?[] Values);

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("owned-root-reconcile-");
        private readonly Inspector _inspector = new();
        private readonly string _dbPath;

        public Fixture()
        {
            _dbPath = Path.Combine(_temp.FullName, "state.db");
            StateDbMigrations.EnsureUpToDate(_dbPath);
            Storage = new DotnetBuildStorageRoot(Path.Combine(_temp.FullName, "storage"));
            Registry = new OwnedRunRootRegistry(_dbPath);
            Reconciler = new OwnedRunRootForeignRowReconciler(Registry, Storage, new FixedClock(), _inspector, FileSystem);
        }

        public DotnetBuildStorageRoot Storage { get; }
        public string LegacyRoot => Storage.RootPath + "-legacy";
        public OwnedRunRootRegistry Registry { get; }
        public OwnedRunRootForeignRowReconciler Reconciler { get; }
        public RecordingFileSystem FileSystem { get; } = new();

        public string Seed(string root, string name, bool released = true,
            OwnedRunRootOwnerLiveness liveness = OwnedRunRootOwnerLiveness.Gone, bool? directoryExists = false)
        {
            var path = Path.Combine(root, name);
            var pid = _inspector.Owners.Count + 1;
            _inspector.Owners.Add(pid, liveness);
            Registry.Register(path, OwnedRunRootPurpose.RunAttempt,
                new SpawnProcessIdentity(pid, RecordedAt.AddHours(-1), "dotnet"), "goal", "dispatch", RecordedAt);
            if (released)
                Registry.Release(path, OwnedRunRootReleaseOutcome.Failed, RecordedAt);
            if (directoryExists is true)
                FileSystem.ExistingPaths.Add(path);
            if (directoryExists is false)
                FileSystem.AbsentPaths.Add(path);
            return path;
        }

        public Dictionary<string, RowSnapshot> ReadRows()
        {
            using var connection = new SqliteConnection($"Data Source={_dbPath};Mode=ReadOnly;Pooling=False;");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM owned_roots ORDER BY id";
            using var reader = command.ExecuteReader();
            var rows = new Dictionary<string, RowSnapshot>();
            while (reader.Read())
            {
                var values = new string?[reader.FieldCount];
                for (var column = 0; column < values.Length; column++)
                    values[column] = reader.IsDBNull(column) ? null : reader.GetString(column);
                rows.Add(reader.GetString(reader.GetOrdinal("canonical_path")),
                    new RowSnapshot(reader.GetString(reader.GetOrdinal("cleanup_state")), values));
            }
            return rows;
        }

        public void Dispose() => _temp.Delete(recursive: true);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => RecordedAt.AddHours(1);
    }

    private sealed class Inspector : IOwnedRunRootProcessInspector
    {
        public Dictionary<int, OwnedRunRootOwnerLiveness> Owners { get; } = [];

        public OwnedRunRootOwnerInspection Inspect(SpawnProcessIdentity recordedOwner) =>
            new(Owners[recordedOwner.ProcessId], "fixture owner inspection");
    }

    private sealed class RecordingFileSystem : IOwnedRunRootFileSystem
    {
        public HashSet<string> ExistingPaths { get; } = [];
        public HashSet<string> AbsentPaths { get; } = [];
        public List<string> DeletedPaths { get; } = [];

        public bool DirectoryExists(string path) => ExistingPaths.Contains(path);
        public bool IsDirectoryAbsent(string path) => AbsentPaths.Contains(path);

        public void DeleteDirectory(string path)
        {
            DeletedPaths.Add(path);
            throw new InvalidOperationException("Reconciliation must never delete a directory.");
        }
    }
}
