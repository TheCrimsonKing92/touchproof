using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its SQLite files and connections.
public sealed class BoardFillEpicMembershipReuseTests
{
    private static readonly BacklogItem First = BoardFillReadyItemSelectorTests.Item('a');
    private static readonly BacklogItem Second = BoardFillReadyItemSelectorTests.Item('b');

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unchanged_store_and_ids_open_the_store_once(bool hasWal)
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First, keepWalOpen: hasWal);
        Assert.Equal(hasWal, File.Exists(store.Path + "-wal"));
        var reuse = store.CreateReuse();

        var firstRead = reuse.Read([First, Second]);
        var secondRead = reuse.Read([First, Second]);
        var reorderedRead = reuse.Read([Second, First, Second]);

        Assert.Equal(First.Id, Assert.Single(firstRead));
        Assert.True(firstRead.SetEquals(secondRead));
        Assert.True(firstRead.SetEquals(reorderedRead));
        Assert.Equal(1, store.Opens);
    }

    [Fact]
    public async Task Recent_stamp_is_retried_until_the_timestamp_window_has_passed()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First, keepWalOpen: false);
        var now = File.GetLastWriteTimeUtc(store.Path);
        var reuse = store.CreateReuse(utcNow: () => now);

        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(2, store.Opens);

        now = now.AddSeconds(3);
        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(3, store.Opens);
    }

    [Fact]
    public async Task Added_membership_is_visible_on_next_read()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First);
        var reuse = store.CreateReuse();

        Assert.Equal(First.Id, Assert.Single(reuse.Read([First, Second])));
        await store.AssignAsync(Second);

        Assert.True(reuse.Read([First, Second]).SetEquals([First.Id, Second.Id]));
        Assert.Equal(2, store.Opens);
    }

    [Fact]
    public async Task Removed_membership_is_visible_on_next_read()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First);
        var reuse = store.CreateReuse();

        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(1, store.RemoveMembership());

        Assert.Empty(reuse.Read([First]));
        Assert.Equal(2, store.Opens);
    }

    [Fact]
    public async Task Changed_item_id_set_reads_the_store_again()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First);
        var reuse = store.CreateReuse();
        var items = new[] { First };

        Assert.Equal(First.Id, Assert.Single(reuse.Read(items)));
        items[0] = Second;

        Assert.Empty(reuse.Read(items));
        Assert.Equal(2, store.Opens);
    }

    [Fact]
    public async Task Write_during_read_is_visible_on_next_call()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First);
        var reuse = store.CreateReuse(items =>
        {
            var members = store.ReadMemberships(items);
            if (store.Opens == 1) Assert.Equal(1, store.RemoveMembership());
            return members;
        });

        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));

        Assert.Empty(reuse.Read([First]));
        Assert.Equal(2, store.Opens);
    }

    [Fact]
    public async Task Thrown_read_is_reported_and_invalidates_the_previous_entry()
    {
        using var store = new StoreFixture();
        await store.InitializeAsync(First);
        var reuse = store.CreateReuse(items => store.ReadMemberships(items, () =>
        {
            if (store.Opens == 2) throw new IOException("membership unreadable");
        }));
        var question = new BoardFillEpicMissingQuestion(reuse.Read, new(store.EventsPath));

        Assert.Equal(First.Id, Assert.Single(question.Read([First], DateTimeOffset.UnixEpoch)!));
        Assert.Null(question.Read([Second], DateTimeOffset.UnixEpoch));
        Assert.Equal(First.Id, Assert.Single(question.Read([First], DateTimeOffset.UnixEpoch)!));
        Assert.Equal(3, store.Opens);
        Assert.Contains("IOException: membership unreadable", Assert.Single(store.Failures()));
    }

    [Fact]
    public void Noncurrent_schema_is_reported_and_retried()
    {
        using var store = new StoreFixture();
        store.CreateUnversionedDatabase();
        var question = new BoardFillEpicMissingQuestion(store.CreateReuse().Read, new(store.EventsPath));

        Assert.Null(question.Read([First], DateTimeOffset.UnixEpoch));
        Assert.Null(question.Read([First], DateTimeOffset.UnixEpoch));
        Assert.Equal(2, store.Opens);
        Assert.Contains("Portfolio membership schema is", Assert.Single(store.Failures()));
    }

    [Fact]
    public async Task Missing_store_is_retried_and_creation_is_visible()
    {
        using var store = new StoreFixture();
        var reads = 0;
        var reuse = store.CreateReuse(items =>
        {
            reads++;
            return store.ReadMemberships(items);
        });

        Assert.Empty(reuse.Read([First]));
        Assert.Empty(reuse.Read([First]));
        Assert.Equal(2, reads);
        Assert.Equal(0, store.Opens);

        await store.InitializeAsync(First);
        Assert.Equal(First.Id, Assert.Single(reuse.Read([First])));
        Assert.Equal(1, store.Opens);
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("epic-membership-reuse-");
        private SqliteConnection? _walConnection;
        private string _epicId = "";

        internal string Path => System.IO.Path.Combine(_directory.FullName, "portfolio.db");
        internal string EventsPath => System.IO.Path.Combine(_directory.FullName, "events.jsonl");
        internal int Opens { get; private set; }

        internal async Task InitializeAsync(BacklogItem item, bool keepWalOpen = true)
        {
            _epicId = (await new PortfolioStore(Path).AddEpicAsync("Work")).Id;
            await AssignAsync(item);

            var connection = new SqliteConnection(ConnectionString());
            if (keepWalOpen)
            {
                // Keep the WAL present and let writes append frames across membership reads.
                _walConnection = connection;
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT count(*) FROM backlog_epic_memberships";
                command.ExecuteScalar();
            }
            else
            {
                using (connection)
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "PRAGMA journal_mode = DELETE";
                    command.ExecuteScalar();
                }
            }
        }

        internal Task AssignAsync(BacklogItem item) => new PortfolioStore(Path).AssignBacklogItemToEpicAsync(item.Id, _epicId);

        internal int RemoveMembership()
        {
            using var command = _walConnection!.CreateCommand();
            command.CommandText = "DELETE FROM backlog_epic_memberships";
            return command.ExecuteNonQuery();
        }

        internal void CreateUnversionedDatabase()
        {
            using var connection = new SqliteConnection(ConnectionString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE other (id INTEGER PRIMARY KEY)";
            command.ExecuteNonQuery();
        }

        internal string[] Failures() => BoardFillEpicMissingHostTests.Details(EventsPath, "BOARD_FILL_EPIC_READ_FAILED");

        internal BoardFillEpicMembershipReuse CreateReuse(
            Func<IReadOnlyList<BacklogItem>, IReadOnlySet<string>>? read = null, Func<DateTime>? utcNow = null) =>
            // Use a fixed sample time beyond the files' write times, including writes made inside the reader.
            new(Path, read ?? (items => ReadMemberships(items)),
                utcNow ?? (() => new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        internal IReadOnlySet<string> ReadMemberships(IReadOnlyList<BacklogItem> items, Action? afterOpen = null) =>
            BoardFillEpicMissingQuestion.ReadMemberships(Path, items, (_, _) =>
            {
                Opens++;
                afterOpen?.Invoke();
            });

        private string ConnectionString() => new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString();

        public void Dispose()
        {
            _walConnection?.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
