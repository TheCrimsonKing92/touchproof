using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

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
        await fixture.SeedHistoryAsync(snapshotCount - 1);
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
    public async Task FreshReadMaterializesOnlyNewestSnapshotAndItsTail()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.SeedHistoryAsync(5_000);
        await fixture.Store.WriteAsync("range-reset", new("main-0"), fixture.Now, "latest-range");
        await fixture.Land();
        var miss = Assert.Single((await fixture.DetectMiss()).Misses);
        Assert.True(await fixture.Items.TryResolveAsync(miss.CorrelationKey, "operator verified fix"));
        await fixture.Service();

        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);
        var state = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());

        Assert.Equal("latest-range", reads[0].EventId);
        Assert.Equal(new long[] { 5_001, 5_002, 5_003, 5_004 }, reads.Select(row => row.Sequence));
        Assert.Equal(SelectedExecutionBackstopStore.EventType, reads[0].EventType);
        Assert.All(reads.Skip(1), row => Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, row.EventType));
        Assert.Equal(new[] { "range-reset", "landing", "gate-miss", "miss-resolved" }, reads.Select(row => row.Operation));
        Assert.Equal("main-1", Assert.Single(state.RangeLandings).Commit);
        Assert.Null(state.OpenMiss);

        reads.Clear();
        Assert.Same(state, await store.ReadAsync());
        Assert.Empty(reads);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task FreshReadFoldsOnlyRecordsInCurrentRange()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        async Task<SelectedExecutionBackstopState> ReadCurrentRangeAsync(int expectedRecords)
        {
            var reads = new List<RunEventRecord>();
            var store = fixture.CreateCountingStore(reads.Add);
            var state = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
            var snapshot = (await fixture.ReadSnapshotsAsync())[^1];
            Assert.Equal(snapshot.Sequence, reads[0].Sequence);
            var records = await fixture.ReadRecordsAsync(snapshot.Sequence);
            Assert.Equal(expectedRecords, records.Count);
            Assert.Equal(records.Select(row => row.Sequence), reads.Skip(1).Select(row => row.Sequence));
            return state;
        }

        await fixture.Land();
        Assert.True(Assert.Single((await ReadCurrentRangeAsync(1)).RangeLandings).Applied);

        await fixture.Coordinator.NoteLandingAsync("unreadable", "main-2", record: null, previousMain: "main-1");
        var unreadable = await ReadCurrentRangeAsync(2);
        Assert.True(Assert.Single(unreadable.RangeLandings, landing => landing.Commit == "main-2").RecordUnreadable);

        var cached = fixture.CreateCountingStore(_ => { });
        Assert.Equivalent(unreadable, await cached.ReadAsync(), strict: true);
        await fixture.Store.WriteAsync("range-reset",
            new("main-2", CoveredCommit: "main-2", LastLandingOrdinal: unreadable.LastLandingOrdinal), fixture.Now);
        var reset = await ReadCurrentRangeAsync(0);
        Assert.Equal("main-2", reset.RangeStartCommit);
        Assert.Empty(reset.RangeLandings);

        await fixture.Land(goal: "selected", commit: "main-3");
        Assert.Equal("main-3", Assert.Single((await ReadCurrentRangeAsync(1)).RangeLandings).Commit);
        Assert.Equal("main-3", Assert.Single((await cached.ReadAsync())!.RangeLandings).Commit);

        await fixture.DetectMiss();
        var miss = Assert.IsType<SelectedExecutionBackstopMissRecord>((await ReadCurrentRangeAsync(2)).OpenMiss);
        Assert.True(await fixture.Items.TryResolveAsync(miss.CorrelationKey, "operator verified fix"));
        await fixture.Service();
        Assert.Null((await ReadCurrentRangeAsync(3)).OpenMiss);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SecondReadMaterializesOnlyNewerRecords()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);

        Assert.Null(await store.ReadAsync());
        Assert.Empty(reads);

        await fixture.Land();
        var first = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal("main-1", Assert.Single(first.RangeLandings).Commit);
        Assert.Equal(2, reads.Count);
        var firstSequence = reads[^1].Sequence;
        reads.Clear();

        await fixture.Land(goal: "goal-2", commit: "main-2");
        await fixture.Land(goal: "goal-3", commit: "main-3");
        var second = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal(new[] { "main-1", "main-2", "main-3" }, second.RangeLandings.Select(landing => landing.Commit));
        Assert.Equal(new[] { firstSequence + 1, firstSequence + 2 }, reads.Select(row => row.Sequence));
        Assert.Equal(new[] { SelectedExecutionBackstopStore.LandingId("goal-2", "main-2"),
            SelectedExecutionBackstopStore.LandingId("goal-3", "main-3") }, reads.Select(row => row.EventId));
        Assert.All(reads, row => Assert.Equal(SelectedExecutionBackstopStore.RecordEventType, row.EventType));
        reads.Clear();

        Assert.Same(second, await store.ReadAsync());
        Assert.Empty(reads);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task WarmReadSkipsSupersededSnapshotsAndRecords()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        await fixture.Land();
        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);
        var initial = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal("main-1", Assert.Single(initial.RangeLandings).Commit);
        reads.Clear();

        await fixture.Store.WriteAsync("range-reset", new("main-1", "main-1", 1), fixture.Now, "superseded-range");
        await fixture.Land("goal-2", "main-2");
        await fixture.Store.WriteAsync("range-reset", new("main-2", "main-2", 2), fixture.Now, "current-range");
        await fixture.Land("goal-3", "main-3");
        await fixture.Land("goal-4", "main-4");

        var refreshed = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());

        Assert.Equal("main-2", refreshed.RangeStartCommit);
        Assert.Equal(new[] { "main-3", "main-4" }, refreshed.RangeLandings.Select(landing => landing.Commit));
        Assert.Equal(new[] { "current-range", SelectedExecutionBackstopStore.LandingId("goal-3", "main-3"),
            SelectedExecutionBackstopStore.LandingId("goal-4", "main-4") }, reads.Select(row => row.EventId));
    }

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(null, "latest-type")]
    [InlineData("landing", "latest-operation")]
    public async Task LatestLookupPreservesDefaultAndSkipsMaterializationAtOrPastNewest(
        string? operation, string expectedEventId)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        const string eventType = SelectedExecutionBackstopStore.EventType;
        var older = await fixture.Events.AppendAsync(new(eventType, null, "landing", null, null,
            """{"CoveredCommit":"older"}""", fixture.Now, "older"));
        await fixture.Events.AppendAsync(new(eventType, null, "landing", null, null,
            """{"CoveredCommit":"latest-operation"}""", fixture.Now, "latest-operation"));
        await fixture.Events.AppendAsync(new(eventType, null, "range-reset", null, null,
            """{"CoveredCommit":"latest-type"}""", fixture.Now, "latest-type"));
        var unrelated = await fixture.Events.AppendAsync(new("unrelated", null, "landing", null, null,
            "null", fixture.Now));
        var reads = new List<RunEventRecord>();
        var reader = new SqliteRunEventStore(fixture.RunEventsPath, ensureSchema: false) { RecordMaterialized = reads.Add };

        var latest = Assert.IsType<RunEventRecord>(await reader.ReadLatestAsync(eventType, operation));
        Assert.Equal(expectedEventId, latest.EventId);
        Assert.Equal(latest, Assert.Single(reads));

        reads.Clear();
        Assert.Equal(latest, await reader.ReadLatestAsync(eventType, operation, afterSequence: older.Sequence));
        Assert.Equal(latest, Assert.Single(reads));

        reads.Clear();
        Assert.Null(await reader.ReadLatestAsync(eventType, operation, afterSequence: latest.Sequence));
        Assert.Empty(reads);

        Assert.Null(await reader.ReadLatestAsync(eventType, operation, afterSequence: unrelated.Sequence));
        Assert.Empty(reads);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task RecordsWithoutASnapshotFoldIntoAnEmptyState()
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        const string payload = """
            {"Kind":"landing","Landing":{"Ordinal":1,"GoalId":"goal","Commit":"commit"},"RecordedAt":"2026-01-01T00:00:00Z"}
            """;
        var record = await fixture.Events.AppendAsync(new(SelectedExecutionBackstopStore.RecordEventType,
            null, "landing", "landing", null, payload, fixture.Now));
        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);

        var state = Assert.IsType<SelectedExecutionBackstopState>(await store.ReadAsync());
        Assert.Equal(string.Empty, state.RangeStartCommit);
        Assert.Equal("commit", Assert.Single(state.RangeLandings).Commit);
        Assert.Equal(fixture.Now, Assert.Single(state.RecordedLandingInstants).RecordedAt);
        Assert.Equal(record.Sequence, Assert.Single(reads).Sequence);
        reads.Clear();
        Assert.Same(state, await store.ReadAsync());
        Assert.Empty(reads);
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

    [Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Kind\":\"unknown\"}")]
    [InlineData("{\"Kind\":\"landing\"}")]
    [InlineData("{\"Kind\":\"open-miss-set\",\"OpenMiss\":{}}")]
    public async Task UnreadableTailFailsWithoutAdvancingCursor(string? payload)
    {
        using var fixture = new SelectedExecutionBackstopFixture();
        var reads = new List<RunEventRecord>();
        var store = fixture.CreateCountingStore(reads.Add);
        await fixture.Land();
        Assert.NotNull(await store.ReadAsync());
        await fixture.Land("goal-2", "main-2");
        var badRow = await fixture.Events.AppendAsync(new(SelectedExecutionBackstopStore.RecordEventType,
            null, null, null, null, payload, fixture.Now));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            reads.Clear();
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync());
            Assert.Equal("Backstop state is unreadable.", error.Message);
            Assert.Equal(new[] { badRow.Sequence - 1, badRow.Sequence }, reads.Select(row => row.Sequence));
        }
    }
}
