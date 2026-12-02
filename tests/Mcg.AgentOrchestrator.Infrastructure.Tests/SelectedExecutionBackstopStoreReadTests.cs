using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its stores and database paths.
public sealed class SelectedExecutionBackstopStoreReadTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task FreshStoreReadsOnlyNewestOfManySnapshots()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        const int snapshotCount = 5_001;
        var newest = new SelectedExecutionBackstopState("main-0", "newest", snapshotCount);
        const string newestId = "newest-backstop-event";
        await SeedHistoryAsync(fixture, snapshotCount - 1);
        await fixture.Store.WriteAsync("landing", newest, fixture.Now, newestId);
        await fixture.Events.AppendAsync(new("unrelated", null, null, null, null, "null", fixture.Now));

        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);
        var state = await store.ReadAsync();

        Assert.Equivalent(newest, state, strict: true);
        var row = Assert.Single(reads);
        Assert.Equal(newestId, row.EventId);
        Assert.Equal((long)snapshotCount, row.Sequence);
        Assert.Equal(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(newest)),
            reads.Sum(record => Encoding.UTF8.GetByteCount(Assert.IsType<string>(record.PayloadJson))));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task NewestReadMatchesPagingReadAcrossLandingHistory()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        async Task<SelectedExecutionBackstopState> AssertSnapshotMatchesPagingAsync()
        {
            var reads = new List<RunEventRecord>();
            var store = fixture.CreateCountingStore(reads.Add);
            var state = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
            Assert.Equivalent(await ReadWithPagingAsync(fixture.Events), state, strict: true);
            Assert.Single(reads);
            return state;
        }

        await fixture.Land();
        Assert.True(Assert.Single((await AssertSnapshotMatchesPagingAsync()).RangeLandings).Applied);

        await fixture.Coordinator.NoteLandingAsync("unreadable", "main-2", record: null, previousMain: "main-1");
        var unreadable = await AssertSnapshotMatchesPagingAsync();
        Assert.True(Assert.Single(unreadable.RangeLandings, landing => landing.Commit == "main-2").RecordUnreadable);

        await fixture.Store.WriteAsync("range-reset",
            new("main-2", CoveredCommit: "main-2", LastLandingOrdinal: unreadable.LastLandingOrdinal), fixture.Now);
        var reset = await AssertSnapshotMatchesPagingAsync();
        Assert.Equal("main-2", reset.RangeStartCommit);
        Assert.Empty(reset.RangeLandings);

        await fixture.Land(goal: "selected", commit: "main-3");
        Assert.Equal("main-3", Assert.Single((await AssertSnapshotMatchesPagingAsync()).RangeLandings).Commit);

        await fixture.DetectMiss();
        var miss = Assert.IsType<SelectedExecutionBackstopMissRecord>((await AssertSnapshotMatchesPagingAsync()).OpenMiss);
        Assert.True(await fixture.Items.TryResolveAsync(miss.CorrelationKey, "operator verified fix"));
        await fixture.Service();
        Assert.Null((await AssertSnapshotMatchesPagingAsync()).OpenMiss);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SecondReadMaterializesOnlyNewerRow()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);

        Assert.Null(await store.ReadAsync());
        Assert.Empty(reads);

        await fixture.Land();
        var first = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal("main-1", Assert.Single(first.RangeLandings).Commit);
        var firstSequence = Assert.Single(reads).Sequence;
        reads.Clear();

        await fixture.Land(goal: "goal-2", commit: "main-2");
        await fixture.Land(goal: "goal-3", commit: "main-3");
        var second = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal(new[] { "main-1", "main-2", "main-3" }, second.RangeLandings.Select(landing => landing.Commit));
        var newest = Assert.Single(reads);
        Assert.Equal(firstSequence + 2, newest.Sequence);
        Assert.Equal(SelectedExecutionBackstopStore.LandingId("goal-3", "main-3"), newest.EventId);
        reads.Clear();

        Assert.Same(second, await store.ReadAsync());
        Assert.InRange(reads.Count, 0, 1);
        Assert.All(reads, row => Assert.Equal(newest.Sequence, row.Sequence));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData(null)]
    public async Task UnreadableNewestPayloadThrowsWithoutFallback(string? payload)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land();
        var newest = await fixture.Events.AppendAsync(new(SelectedExecutionBackstopStore.EventType,
            null, null, null, null, payload, fixture.Now));

        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync());
        Assert.Equal(newest.Sequence, Assert.Single(reads).Sequence);
        reads.Clear();

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync());
        Assert.Equal(newest.Sequence, Assert.Single(reads).Sequence);
    }

    private static async Task<SelectedExecutionBackstopState?> ReadWithPagingAsync(SqliteRunEventStore events)
    {
        SelectedExecutionBackstopState? latest = null;
        long afterSequence = 0;
        while (true)
        {
            var page = await events.ReadByTypeSinceAsync(SelectedExecutionBackstopStore.EventType,
                afterSequence: afterSequence, maxCount: 5_000);
            if (page.Count == 0)
                return latest;

            latest = JsonSerializer.Deserialize<SelectedExecutionBackstopState>(page[^1].PayloadJson!)
                ?? throw new InvalidDataException("The paging oracle encountered an unreadable snapshot.");
            afterSequence = page[^1].Sequence;
        }
    }

    private static async Task SeedHistoryAsync(SelectedExecutionBackstopFixture fixture, int count)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.RunEventsPath};Mode=ReadWrite;Pooling=False;");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO run_events (event_id, occurred_at, event_type, operation, status, payload_json)
            VALUES ($id, $at, $type, 'landing', 'landing', $payload)
            """;
        command.Parameters.AddWithValue("$at", fixture.Now.ToString("O"));
        command.Parameters.AddWithValue("$type", SelectedExecutionBackstopStore.EventType);
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var payload = command.Parameters.Add("$payload", SqliteType.Text);
        for (var ordinal = 1; ordinal <= count; ordinal++)
        {
            id.Value = $"backstop-{ordinal}";
            payload.Value = JsonSerializer.Serialize(new SelectedExecutionBackstopState("main-0", $"main-{ordinal}", ordinal));
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }
}
