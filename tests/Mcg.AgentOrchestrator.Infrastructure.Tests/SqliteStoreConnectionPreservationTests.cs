using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its database and observes only its own absolute path.
public sealed class SqliteStoreConnectionPreservationTests : IDisposable
{
    private const SqliteOpenMode Create = SqliteOpenMode.ReadWriteCreate;
    private const SqliteOpenMode ReadWrite = SqliteOpenMode.ReadWrite;
    private const SqliteOpenMode ReadOnly = SqliteOpenMode.ReadOnly;
    private const SqliteCacheMode Shared = SqliteCacheMode.Shared;
    private readonly string _root = Directory.CreateTempSubdirectory("sqlite-policy-preservation-").FullName;
    private string DatabasePath => Path.Combine(_root, "store.db");

    [Fact]
    public void Cohort_setup_and_store_keep_shared_cache_and_five_second_timeout()
    {
        using var opened = new ConnectionObservations(DatabasePath);

        var store = new CohortAcceptanceStore(DatabasePath);
        Assert.Null(store.TryReadReceipt("missing"));

        opened.AssertSettings("CohortAcceptanceStoreSetup.Setup", Expected(5_000, 1, Create, Shared));
        opened.AssertSettings("CohortAcceptanceStore.Open", Expected(5_000, 1, Create, Shared));
    }

    [Fact]
    public void Merge_train_keeps_its_writable_and_read_only_settings()
    {
        using var opened = new ConnectionObservations(DatabasePath);

        var store = new MergeTrainAcceptanceStore(DatabasePath);
        Assert.Null(store.TryReadReceipt("missing"));
        _ = MergeTrainAcceptanceStore.OpenReadOnly(DatabasePath);

        opened.AssertSettings("MergeTrainAcceptanceStore.OpenConnection",
            Expected(5_000, 1, Create, Shared), // setup
            Expected(5_000, 1, Create, Shared), // store operation
            Expected(5_000, 1, ReadOnly));
    }

    [Fact]
    public void Recheck_cache_keeps_five_second_timeout_and_requires_an_existing_database()
    {
        using var fixture = new MergeTrainMemberRecheckFixture();
        using var opened = new ConnectionObservations(DatabasePath);

        var cache = new MergeTrainMemberRecheckOutcomeCache(DatabasePath);
        Assert.Null(cache.Read(fixture.Receipt));

        opened.AssertSettings("MergeTrainMemberRecheckOutcomeCache.Open",
            Expected(5_000, ProviderForeignKeys(), ReadWrite));
    }

    [Fact]
    public async Task Dogfood_setup_and_both_store_modes_keep_thirty_second_timeout()
    {
        using var opened = new ConnectionObservations(DatabasePath);

        var writable = new DogfoodLogStore(DatabasePath);
        var readOnly = DogfoodLogStore.OpenReadOnly(DatabasePath);
        Assert.Empty(await writable.ListRecentAsync());
        Assert.Empty(await readOnly.ListRecentAsync());

        var foreignKeys = ProviderForeignKeys();
        opened.AssertSettings("DogfoodLogStore.Setup", Expected(30_000, foreignKeys, Create));
        opened.AssertSettings("DogfoodLogStore.OpenConnection",
            Expected(30_000, foreignKeys, Create), Expected(30_000, foreignKeys, ReadOnly));
    }

    [Fact]
    public async Task Epic_plan_keeps_foreign_keys_in_both_modes()
    {
        var portfolio = new PortfolioStore(DatabasePath);
        var epic = await portfolio.AddEpicAsync("Preserve connection settings");
        using var opened = new ConnectionObservations(DatabasePath);

        var writable = new EpicPlanStore(DatabasePath);
        await writable.AddStepAsync(epic.Id, "Verify database settings");
        var readOnly = EpicPlanStore.OpenReadOnly(DatabasePath);
        Assert.Single((await readOnly.LoadAsync(epic.Id)).Items);

        opened.AssertSettings("EpicPlanStore.Open",
            Expected(30_000, 1, ReadOnly), // writable constructor checks the schema read-only
            Expected(30_000, 1, ReadWrite),
            Expected(30_000, 1, ReadOnly));
    }

    [Fact]
    public void Author_claim_setup_keeps_thirty_second_timeout_and_provider_foreign_keys()
    {
        using var opened = new ConnectionObservations(DatabasePath);

        AuthorClaimStoreSetup.Setup(DatabasePath);

        opened.AssertSettings("AuthorClaimStoreSetup.Setup", Expected(30_000, ProviderForeignKeys(), Create));
    }

    [Fact]
    public void Operator_directive_setup_keeps_thirty_second_timeout_and_provider_foreign_keys()
    {
        using var opened = new ConnectionObservations(DatabasePath);

        OperatorDirectiveStoreSetup.Setup(DatabasePath);

        opened.AssertSettings("OperatorDirectiveStoreSetup.Setup", Expected(30_000, ProviderForeignKeys(), Create));
    }

    [Fact]
    public void Conductor_status_uses_the_prior_settings_for_all_three_readers()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        _ = new SqliteRunEventStore(workspace.RunEventStorePath);
        using var opened = new ConnectionObservations(workspace.RunEventStorePath);

        _ = ConductorStatusSnapshotReader.Read(workspace, owner: null, bootTime: DateTimeOffset.UnixEpoch,
            mainCommit: () => null, now: DateTimeOffset.UnixEpoch, fleetSummaryExpected: false);

        var expected = Expected(0, ProviderForeignKeys(), ReadOnly);
        opened.AssertSettings("ConductorStatusSnapshotReader.ReadLatestTick", expected);
        opened.AssertSettings("ConductorStatusSnapshotReader.ReadAdoption", expected);
        opened.AssertSettings("ConductorStatusSnapshotReader.ReadRecordedSupervisorBuild", expected);
    }

    [Fact]
    public void Owner_activity_keeps_the_one_second_command_timeout()
    {
        Seed(DatabasePath, """
            CREATE TABLE cohort_receipts (receipt_id TEXT, failed_checks_json TEXT,
                gate_test_result_paths_json TEXT, attributed_members_json TEXT);
            INSERT INTO cohort_receipts VALUES ('test-receipt', '[]', '[]', '[]');
            """);
        using var opened = new ConnectionObservations(DatabasePath);

        var evidence = new OwnerActivityEvidenceReader(DatabasePath).Read(
            new OwnerConductEvent(DateTimeOffset.UnixEpoch, "acceptance-cohort", null, "receipt=test-receipt"));

        Assert.NotNull(evidence);
        opened.AssertSettings("OwnerActivityEvidenceReader.Read",
            Expected(0, ProviderForeignKeys(), ReadOnly, defaultTimeout: 1));
    }

    [Fact]
    public void Failure_cluster_source_keeps_the_prior_read_only_settings()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(_root);
        Directory.CreateDirectory(workspace.OrchestratorDirectory);
        var path = Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName);
        Seed(path, "CREATE TABLE operator_intents (goal_id TEXT, task_id TEXT, created_at TEXT, actor TEXT);");
        using var opened = new ConnectionObservations(path);

        var inputs = FailureClusterSourceReader.Read(workspace, DateTimeOffset.UnixEpoch);

        Assert.Empty(inputs.OperatorTouches);
        opened.AssertSettings("FailureClusterSourceReader.ReadTouches", Expected(0, ProviderForeignKeys(), ReadOnly));
    }

    private static Settings Expected(int busyTimeout, long foreignKeys, SqliteOpenMode mode,
        SqliteCacheMode cache = SqliteCacheMode.Default, int defaultTimeout = 30) =>
        new(busyTimeout, foreignKeys, Pooling: false, mode, cache, defaultTimeout, JournalSizeLimit: -1);

    private static long ProviderForeignKeys()
    {
        // These legacy paths left foreign_keys at the SQLite provider's build default.
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        return ReadPragma(connection, "foreign_keys");
    }

    private static void Seed(string path, string sql)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long ReadPragma(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {name}";
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed record Settings(long BusyTimeout, long ForeignKeys, bool Pooling, SqliteOpenMode Mode,
        SqliteCacheMode Cache, int DefaultTimeout, long JournalSizeLimit);

    private sealed class ConnectionObservations : IDisposable
    {
        private readonly string _path;
        private readonly List<(string Tag, Settings Settings)> _opens = [];

        internal ConnectionObservations(string path)
        {
            _path = Path.GetFullPath(path);
            SqliteStoreConnectionPolicy.ConnectionConfiguredForDiagnostics += Observe;
        }

        internal void AssertSettings(string tag, params Settings[] expected)
        {
            var actual = _opens.Where(open => open.Tag == tag).Select(open => open.Settings).ToArray();
            Assert.Equal(expected, actual);
        }

        private void Observe(SqliteConnection connection, string tag, string path)
        {
            if (path != _path)
                return;

            var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
            _opens.Add((tag, new Settings(ReadPragma(connection, "busy_timeout"), ReadPragma(connection, "foreign_keys"),
                builder.Pooling, builder.Mode, builder.Cache, connection.DefaultTimeout,
                ReadPragma(connection, "journal_size_limit"))));
        }

        public void Dispose() => SqliteStoreConnectionPolicy.ConnectionConfiguredForDiagnostics -= Observe;
    }
}
