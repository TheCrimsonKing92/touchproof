using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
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
        Assert.Equal(Payloads(h.Store.ReadAll(newestFirst: true)), Payloads(cache.Read(newestFirst: true)));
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
        Assert.Equal(Payloads(h.Store.ReadAll()), Payloads(cache.Read(newestFirst: true)));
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

    private static BoardFillDraftAssessment Assessment() =>
        new(new("unavailable", 0, []), [], new("not-applicable", []), false, ["fixture"]);

    private static string[] Payloads(IReadOnlyList<BoardFillDraftRound> rounds) =>
        rounds.Select(round => JsonSerializer.Serialize(round)).ToArray();

    private static SqliteConnection OpenWriter(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static void Insert(SqliteConnection writer, SqliteTransaction? transaction, BoardFillDraftRound round)
    {
        using var command = writer.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO board_fill_rounds(round_id, payload) VALUES ($id, $payload)";
        command.Parameters.AddWithValue("$id", round.Id);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(round));
        command.ExecuteNonQuery();
    }
}
