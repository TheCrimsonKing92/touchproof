using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns a private directory and disables SQLite connection pooling.
public sealed class SoloInheritedReceiptStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "solo-receipts-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_root, "solo-inherited-receipts.db");
    private string LegacyDb => Path.Combine(_root, "cohort-acceptance.db");

    private const string LegacySchema = """
        CREATE TABLE solo_inherited_receipts(
            sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            goal_id TEXT NOT NULL,
            candidate_revision TEXT NOT NULL,
            observed_main_revision TEXT NOT NULL,
            merge_base_revision TEXT NOT NULL,
            inherited_tests_json TEXT NOT NULL,
            changed_paths_json TEXT NOT NULL,
            UNIQUE(goal_id, candidate_revision, observed_main_revision));
        CREATE INDEX ix_solo_inherited_receipts_main
            ON solo_inherited_receipts(observed_main_revision, sequence);
        """;

    private const string FirstTwoLegacyRows = """
        INSERT INTO solo_inherited_receipts VALUES
            (3, '22222222', 'second-candidate', 'main', 'MAIN', '[ "Suite.B", "Suite.B" ]', '[ "a.cs" ]'),
            (9, '11111111', 'first-candidate', 'main', 'main', '["Suite.A"]', '[]');
        """;

    private const string LaterLegacyRow = """
        INSERT INTO solo_inherited_receipts VALUES
            (14, '33333333', 'later-candidate', 'main', 'main', '["Suite.C"]', '[]');
        """;

    [Fact]
    public void Record_TwoReceipts_ReadReturnsFieldsWithLegacyFiltering()
    {
        var store = new SoloInheritedReceiptStore(Db);
        var first = Receipt("22222222", "earlier") with
        {
            MergeBaseRevision = "MAIN",
            InheritedTests = ["Suite.B", "Suite.A", "Suite.B"],
            ChangedPaths = ["Src/B.cs", "Src/A.cs"]
        };
        var second = Receipt("11111111", "later");
        store.Record(first);
        store.Record(second);
        store.Record(Receipt("33333333", "other-main", "older-main"));
        store.Record(Receipt("99999999", "other-candidate"));
        store.Record(Receipt("44444444", "excluded-candidate"));

        Assert.Collection(Read(new SoloInheritedReceiptStore(Db)),
            actual => AssertReceipt(first, actual),
            actual => AssertReceipt(second, actual));
    }

    [Fact]
    public void Record_InvalidReceipt_Throws()
    {
        var store = new SoloInheritedReceiptStore(Db);
        var valid = Receipt("11111111", "candidate");
        Assert.Throws<ArgumentException>(() => store.Record(valid with { InheritedTests = [] }));
        Assert.Throws<ArgumentException>(() => store.Record(valid with { MergeBaseRevision = "different" }));
        Assert.Empty(Read(store));
    }

    [Fact]
    public void Record_DuplicateKey_IsIgnored()
    {
        var store = new SoloInheritedReceiptStore(Db);
        var original = Receipt("11111111", "candidate");
        store.Record(original);
        store.Record(original with { InheritedTests = ["Suite.Different"], ChangedPaths = ["different.cs"] });
        AssertReceipt(original, Assert.Single(Read(store)));
    }

    [Fact]
    public void FirstOpen_CopiesEveryLegacyRowOnce_SecondOpenCopiesNothing()
    {
        Execute(LegacyDb, LegacySchema + FirstTwoLegacyRows);
        var expected = ReadRaw(LegacyDb);
        Assert.Equal(new long[] { 3, 9 }, expected.Select(row => row.Sequence));
        SoloInheritedReceiptStore.Setup(Db);
        Assert.Empty(ReadRaw(Db));

        var imported = Read(new SoloInheritedReceiptStore(Db));
        Assert.Collection(imported,
            row => AssertReceipt(Receipt("22222222", "second-candidate") with
            {
                MergeBaseRevision = "MAIN", InheritedTests = ["Suite.B", "Suite.B"], ChangedPaths = ["a.cs"]
            }, row),
            row => AssertReceipt(Receipt("11111111", "first-candidate") with { ChangedPaths = [] }, row));
        Assert.Equal(expected, ReadRaw(Db));
        Assert.Equal(expected, ReadRaw(LegacyDb));

        Execute(LegacyDb, LaterLegacyRow);
        Assert.Equal(2, Read(new SoloInheritedReceiptStore(Db)).Count);
        Assert.Equal(expected, ReadRaw(Db));

        Execute(Db, "DELETE FROM solo_inherited_receipts;");
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
        Assert.Equal(3, ReadRaw(LegacyDb).Length);
    }

    [Fact]
    public void NoCohortStore_OpensEmpty_CreatesNoCohortFile()
    {
        Assert.False(File.Exists(LegacyDb));
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
        Assert.True(File.Exists(Db));
        Assert.False(File.Exists(LegacyDb));
        Execute(LegacyDb, LegacySchema + FirstTwoLegacyRows);
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
    }

    [Fact]
    public void CohortStoreWithoutLegacyTable_OpensEmpty()
    {
        Execute(LegacyDb, "CREATE TABLE cohort_receipts(id INTEGER PRIMARY KEY);");
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
        Execute(LegacyDb, LegacySchema + FirstTwoLegacyRows);
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
    }

    [Fact]
    public void EmptyLegacyThenLaterRows_NeverCopied()
    {
        Execute(LegacyDb, LegacySchema);
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
        Execute(LegacyDb, LaterLegacyRow);
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
    }

    [Fact]
    public void NonEmptyDestination_SkipsCopy()
    {
        SoloInheritedReceiptStore.Setup(Db);
        Execute(Db, FirstTwoLegacyRows);
        Execute(LegacyDb, "CREATE TABLE solo_inherited_receipts(broken TEXT);");
        var expected = ReadRaw(Db);

        Assert.Equal(2, Read(new SoloInheritedReceiptStore(Db)).Count);
        Assert.Equal(expected, ReadRaw(Db));

        Execute(Db, "DELETE FROM solo_inherited_receipts;");
        Assert.Empty(Read(new SoloInheritedReceiptStore(Db)));
    }

    [Fact]
    public void BrokenLegacyShape_FailsWithoutPartialImport_RetrySucceeds()
    {
        // The malformed legacy schema admits a null on the second row, after the first can be copied.
        Execute(LegacyDb, LegacySchema.Replace("changed_paths_json TEXT NOT NULL", "changed_paths_json TEXT",
            StringComparison.Ordinal) + FirstTwoLegacyRows +
            "UPDATE solo_inherited_receipts SET changed_paths_json = NULL WHERE sequence = 9;");
        var store = new SoloInheritedReceiptStore(Db);

        var error = Assert.Throws<SqliteException>(() => Read(store));
        Assert.Equal(19, error.SqliteErrorCode);
        Assert.Contains("changed_paths_json", error.Message);
        Assert.Empty(ReadRaw(Db));

        Execute(LegacyDb, "UPDATE solo_inherited_receipts SET changed_paths_json = '[]' WHERE sequence = 9;");
        Assert.Equal(2, Read(store).Count);
        Assert.Equal(ReadRaw(LegacyDb), ReadRaw(Db));
    }

    private static SoloInheritedReceipt Receipt(string goal, string candidate, string main = "main") =>
        new(new GoalId(goal), candidate, main, main, ["Suite.A"], ["a.cs"]);

    private static IReadOnlyList<SoloInheritedReceipt> Read(SoloInheritedReceiptStore store) =>
        store.Read("main", new GoalId("99999999"), "excluded-candidate");

    private static void AssertReceipt(SoloInheritedReceipt expected, SoloInheritedReceipt actual)
    {
        Assert.Equal(expected.GoalId, actual.GoalId);
        Assert.Equal(expected.CandidateRevision, actual.CandidateRevision);
        Assert.Equal(expected.ObservedMainRevision, actual.ObservedMainRevision);
        Assert.Equal(expected.MergeBaseRevision, actual.MergeBaseRevision);
        Assert.Equal(expected.InheritedTests.ToArray(), actual.InheritedTests.ToArray());
        Assert.Equal(expected.ChangedPaths.ToArray(), actual.ChangedPaths.ToArray());
    }

    private void Execute(string path, string sql)
    {
        Directory.CreateDirectory(_root);
        using var connection = Open(path, SqliteOpenMode.ReadWriteCreate);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed record RawReceipt(long Sequence, string Goal, string Candidate, string Main,
        string Baseline, string TestsJson, string PathsJson);

    private static RawReceipt[] ReadRaw(string path)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM solo_inherited_receipts ORDER BY sequence;";
        using var reader = command.ExecuteReader();
        var rows = new List<RawReceipt>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        return rows.ToArray();
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
}
