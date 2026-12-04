using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each test uses the harness's private temporary database and kernel.
public sealed class BoardFillDraftRoundCacheTests
{
    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void SecondTickDecodesZeroPayloadsWithoutAWrite()
    {
        using var h = new BoardFillTestHarness();
        h.Policy = h.Policy with { BoardFillTargetActiveGoals = 1 };
        h.Kernel.CreateGoal("Active goal fills the board");
        var round = h.Store.Begin(h.Items[0], h.Clock.UtcNow);
        h.Store.Finish(round, h.Draft() with { Kind = "failed" }, h.Clock.UtcNow);
        h.Store.Assess(round.Id, Assessment());
        h.Store.MarkReported(round.Id);

        using var observer = h.Store.OpenRead();
        using (var writer = OpenWriter(h.StorePath))
        using (var transaction = writer.BeginTransaction())
        {
            var complete = Assert.Single(h.Store.ReadAll());
            for (var i = 1; i < 800; i++) Insert(writer, transaction, complete with { Id = $"seed-{i:D4}" });
            transaction.Commit();
        }

        using var version = observer.CreateCommand();
        version.CommandText = "PRAGMA data_version";
        var before = version.ExecuteScalar();
        h.Host.ServiceTick(h.Kernel);
        var firstTickDecodes = h.Host.Rounds.DecodedPayloads;
        Assert.Equal(800L, firstTickDecodes);
        Assert.Equal(before, version.ExecuteScalar());

        h.Host.ServiceTick(h.Kernel);

        Assert.Equal(before, version.ExecuteScalar());
        Assert.Equal(0L, h.Host.Rounds.DecodedPayloads - firstTickDecodes);
        Assert.Null(h.Host.CurrentRound);
    }

    [Theory]
    [InlineData("Begin")]
    [InlineData("Finish")]
    [InlineData("Assess")]
    [InlineData("MarkReported")]
    [InlineData("SecondStore")]
    public void NextReadMatchesFreshContentsAndOrdering(string write)
    {
        using var h = new BoardFillTestHarness();
        var round = h.Store.Begin(h.Items[0], h.Clock.UtcNow);
        using (var writer = OpenWriter(h.StorePath))
        {
            Insert(writer, null, round with { Id = "z-first" });
            Insert(writer, null, round with { Id = "a-second" });
        }
        if (write is "Assess" or "MarkReported") h.Store.Finish(round, h.Draft(), h.Clock.UtcNow);
        var cache = new BoardFillDraftRoundCache(h.Store);
        var before = Payloads(cache.Read());
        Assert.False(Payloads(h.Store.ReadAll()).Reverse().SequenceEqual(Payloads(h.Store.ReadAll(newestFirst: true))));

        switch (write)
        {
            case "Begin": h.Store.Begin(h.Items[0], h.Clock.UtcNow); break;
            case "Finish": h.Store.Finish(round, h.Draft(), h.Clock.UtcNow); break;
            case "Assess": h.Store.Assess(round.Id, Assessment()); break;
            case "MarkReported": h.Store.MarkReported(round.Id); break;
            case "SecondStore": new ConductorBoardFillDraftStore(h.StorePath).Begin(h.Items[0], h.Clock.UtcNow); break;
            default: throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }

        var fresh = Payloads(h.Store.ReadAll());
        Assert.False(before.SequenceEqual(fresh));
        Assert.Equal(fresh, Payloads(cache.Read()));
        Assert.Equal(Payloads(h.Store.ReadAll(newestFirst: true)), Payloads(cache.ReadNewestWithHistory().Rounds));
    }

    [Fact]
    public void ReadsWalCommitFromAnotherConnectionAndReusesUnchangedRows()
    {
        using var h = new BoardFillTestHarness();
        var round = h.Store.Begin(h.Items[0], h.Clock.UtcNow);
        using var writer = OpenWriter(h.StorePath);
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL";
        Assert.Equal("wal", command.ExecuteScalar());
        var cache = new BoardFillDraftRoundCache(h.Store);
        Assert.Null(Assert.Single(cache.Read()).Failure);

        var updated = round with { Failure = "written in WAL" };
        command.CommandText = "UPDATE board_fill_rounds SET payload=$payload WHERE round_id=$id";
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(updated));
        command.Parameters.AddWithValue("$id", round.Id);
        Assert.Equal(1, command.ExecuteNonQuery());

        Assert.Equal(updated.Failure, Assert.Single(cache.Read()).Failure);
        Assert.Equal(Payloads(h.Store.ReadAll(newestFirst: true)), Payloads(cache.ReadNewestWithHistory().Rounds));
        Assert.Equal(2L, cache.DecodedPayloads);
    }

    [Fact]
    public void NestedCollectionsCannotPoisonLaterReads()
    {
        using var h = new BoardFillTestHarness();
        var round = h.Store.Begin(h.Items[0], h.Clock.UtcNow);
        h.Store.Finish(round, h.Draft(), h.Clock.UtcNow);
        h.Store.Assess(round.Id, Assessment());
        var cache = new BoardFillDraftRoundCache(h.Store);
        var cached = Assert.Single(cache.Read());

        var checks = Assert.IsAssignableFrom<IList<AuthorBriefDraftCheck>>(cached.Checks);
        Assert.Throws<NotSupportedException>(() => checks.Clear());
        var reasons = Assert.IsAssignableFrom<IList<string>>(cached.Assessment!.FailingReasons);
        Assert.Throws<NotSupportedException>(() => reasons.Clear());
        Assert.Equal(Payloads(h.Store.ReadAll()), Payloads(cache.Read()));
    }

    [Fact]
    public void AppendedRoundsRegroupOnlyTheAppendedRounds()
    {
        using var h = new BoardFillTestHarness();
        var first = h.Items[0];
        var second = BoardFillReadyItemSelectorTests.Item('b');
        BacklogItem[] items = [first, second];
        var seed = h.Store.Begin(second, h.Clock.UtcNow);
        h.Store.Finish(seed, h.Draft(), h.Clock.UtcNow);
        using (var writer = OpenWriter(h.StorePath))
        {
            // Begin's GUIDs sort before this row, even though they are inserted after it.
            Insert(writer, null, seed with { Id = "z-seed", BacklogItemId = first.Id, Outcome = "stale", MainHead = h.MainHead });
        }

        var cache = new BoardFillDraftRoundCache(h.Store);
        var (_, original) = cache.ReadNewestWithHistory();
        Assert.Equal(2L, cache.History.GroupedRounds);
        Assert.Contains(first.Id, ConductorBoardFillDraftStore.AlreadyDrafted(items, h.MainHead, original));
        var history = original;
        foreach (var item in new[] { first, second, first })
        {
            var before = cache.History.GroupedRounds;
            var appended = h.Store.Begin(item, h.Clock.UtcNow);
            var snapshot = cache.ReadNewestWithHistory();
            history = snapshot.History;
            Assert.Equal(appended.Id, snapshot.Rounds[0].Id);
            Assert.Equal(1L, cache.History.GroupedRounds - before);
        }

        var afterAppends = cache.History.GroupedRounds;
        Assert.Same(history, cache.ReadNewestWithHistory().History);
        Assert.Equal(0L, cache.History.GroupedRounds - afterAppends);
        Assert.Equal(second.Id, Assert.Single(AssertExclusionsMatch(h, items, history)));
        Assert.Contains(first.Id, ConductorBoardFillDraftStore.AlreadyDrafted(items, h.MainHead, original));
    }

    [Fact]
    public void InPlaceUpdateAndShrinkRebuildHistory()
    {
        using var h = new BoardFillTestHarness();
        var first = h.Items[0];
        var second = BoardFillReadyItemSelectorTests.Item('b');
        BacklogItem[] items = [first, second];
        var draft = h.Store.Begin(first, h.Clock.UtcNow);
        h.Store.Finish(draft, h.Draft(), h.Clock.UtcNow);
        var pending = h.Store.Begin(second, h.Clock.UtcNow);
        var cache = new BoardFillDraftRoundCache(h.Store);
        var (_, original) = cache.ReadNewestWithHistory();
        Assert.Equal(first.Id, Assert.Single(AssertExclusionsMatch(h, items, original)));

        var beforeUpdate = cache.History.GroupedRounds;
        h.Store.Finish(pending, h.Draft(), h.Clock.UtcNow);
        var updated = cache.ReadNewestWithHistory();
        Assert.Equal(2L, cache.History.GroupedRounds - beforeUpdate);
        Assert.True(AssertExclusionsMatch(h, items, updated.History).SetEquals([first.Id, second.Id]));

        var beforeShrink = cache.History.GroupedRounds;
        using (var writer = OpenWriter(h.StorePath))
        using (var delete = writer.CreateCommand())
        {
            delete.CommandText = "DELETE FROM board_fill_rounds WHERE round_id=$id";
            delete.Parameters.AddWithValue("$id", pending.Id);
            Assert.Equal(1, delete.ExecuteNonQuery());
        }

        var shrunk = cache.ReadNewestWithHistory();
        Assert.Equal(1L, cache.History.GroupedRounds - beforeShrink);
        Assert.Equal(first.Id, Assert.Single(AssertExclusionsMatch(h, items, shrunk.History)));
    }

    [Fact]
    public void InPlaceUpdateWithAppendRebuildsHistory()
    {
        using var h = new BoardFillTestHarness();
        var first = h.Items[0];
        var second = BoardFillReadyItemSelectorTests.Item('b');
        BacklogItem[] items = [first, second];
        var pending = h.Store.Begin(first, h.Clock.UtcNow);
        var cache = new BoardFillDraftRoundCache(h.Store);
        var (_, original) = cache.ReadNewestWithHistory();
        Assert.Empty(AssertExclusionsMatch(h, items, original));
        var beforeWrites = cache.History.GroupedRounds;

        h.Store.Finish(pending, h.Draft(), h.Clock.UtcNow);
        h.Store.Begin(second, h.Clock.UtcNow);

        var updated = cache.ReadNewestWithHistory();
        Assert.Equal(2L, cache.History.GroupedRounds - beforeWrites);
        Assert.Equal(first.Id, Assert.Single(AssertExclusionsMatch(h, items, updated.History)));
    }

    private static HashSet<string> AssertExclusionsMatch(BoardFillTestHarness h, BacklogItem[] items,
        BoardFillItemRoundHistory.Snapshot history)
    {
        var actual = ConductorBoardFillDraftStore.AlreadyDrafted(items, h.MainHead, history);
        var expected = ConductorBoardFillDraftStoreTests.FullGrouping(items, h.MainHead, h.Store.ReadAll(newestFirst: true));
        Assert.True(actual.SetEquals(expected));
        return actual;
    }

    private static BoardFillDraftAssessment Assessment() =>
        new(new("unavailable", 0, []), [], new("not-applicable", []), false, ["fixture"]);

    private static string[] Payloads(IReadOnlyList<BoardFillDraftRound> rounds) =>
        rounds.Select(round => JsonSerializer.Serialize(round)).ToArray();

    internal static SqliteConnection OpenWriter(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    internal static void Insert(SqliteConnection writer, SqliteTransaction? transaction, BoardFillDraftRound round)
    {
        using var command = writer.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO board_fill_rounds(round_id, payload) VALUES ($id, $payload)";
        command.Parameters.AddWithValue("$id", round.Id);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(round));
        command.ExecuteNonQuery();
    }
}
