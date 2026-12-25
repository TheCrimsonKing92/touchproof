using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class ProviderHoldFactStoreTests
{
    private static JsonSerializerOptions Options => SqliteOrchestratorStateRepository.HistorySerializerOptions;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Seed_FactWriteFails_RollsBackEvidenceAndStampBeforeRetry()
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var ids = await InsertAsync(db, [Snapshot(1), Snapshot(2)]);
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, [ids[0]], Options, Token);
        var stamp = ProviderHoldIndexStamp.TryRead(db, Token);
        Assert.True(stamp is { IsValid: true });
        Assert.Single((await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts);
        Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM provider_hold_seed_evidence"));
        Execute(db, """
            CREATE TEMP TRIGGER reject_fact BEFORE INSERT ON provider_hold_facts
            BEGIN SELECT RAISE(ABORT, 'fixture failure'); END
            """);
        Assert.Single(await ProviderHoldSeedEvidenceStore.ReadAsync(db, [ids[1]], Options, Token));
        Assert.Equal(stamp, ProviderHoldIndexStamp.TryRead(db, Token));
        Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM provider_hold_seed_evidence"));
        Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM provider_hold_facts"));
        Execute(db, "DROP TRIGGER reject_fact");
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        Assert.Equal(2, (await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts.Count);
        Assert.Equal(2L, Scalar(db, "SELECT count(*) FROM provider_hold_seed_evidence"));
        Assert.True(ProviderHoldIndexStamp.TryRead(db, Token)?.Generation > stamp?.Generation);
    }

    [Theory]
    [InlineData("UPDATE goals SET version=version+1")]
    [InlineData("UPDATE provider_hold_facts SET format_version=0")]
    [InlineData("UPDATE provider_hold_facts SET facts_json='{}'")]
    [InlineData("UPDATE provider_hold_facts SET facts_json='bad'")]
    public async Task Read_InvalidRow_ReportsStaleAndResolvesOnlyMisses(string change)
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var ids = await InsertAsync(db, [Snapshot(1)]);
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        Execute(db, change);
        var stored = await ProviderHoldFactStore.ReadAsync(db, ids, Token);
        Assert.Empty(stored.Facts);
        Assert.Equal(ids[0].Value, Assert.Single(stored.Stale));
        var reads = new List<GoalSnapshotReadObservation>();
        var resolved = await ProviderHoldFactStore.ResolveAsync(db, [ids[0], new("absent")], Options, Token, reads.Add);
        Assert.Equal("absent", Assert.Single(resolved.Missing));
        Assert.Equal(ids[0].Value, Assert.Single(resolved.Stale));
        Assert.Single(resolved.Facts[ids[0].Value].Exhaustions);
        Assert.Contains(reads, read => read.GoalId == ids[0].Value);
    }

    [Fact]
    public async Task Backfill_InterruptedSecondBatch_ResumesOneProjectionAtATime()
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var ids = await InsertAsync(db, [Snapshot(1), Snapshot(2), Snapshot(3), Snapshot(4)]);
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        Execute(db, "DELETE FROM provider_hold_facts");
        Execute(db, $"""
            CREATE TEMP TRIGGER interrupt_batch BEFORE INSERT ON provider_hold_facts
            WHEN NEW.goal_id = '{ids[3].Value}' BEGIN SELECT RAISE(ABORT, 'interrupted'); END
            """);
        var error = await Assert.ThrowsAsync<SqliteException>(() =>
            ProviderHoldFactStore.BackfillAsync(db, Options, Token, batchSize: 2));
        Assert.Contains("interrupted", error.Message);
        Assert.Equal(ids.Take(2).Select(id => id.Value),
            (await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts.Keys.Order());
        Execute(db, "DROP TRIGGER interrupt_batch");
        var active = new HashSet<string>();
        var visits = new List<string>();
        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token, batchSize: 2,
            materializing: (id, entering) =>
            {
                if (entering)
                {
                    Assert.Empty(active);
                    active.Add(id);
                    visits.Add(id);
                }
                else Assert.True(active.Remove(id));
            }));
        Assert.Empty(active);
        Assert.Equal(ids.Skip(2).Select(id => id.Value), visits);
        Assert.Equal(4L, Scalar(db, "SELECT count(*) FROM provider_hold_facts"));
        var before = Scalar(db, "SELECT group_concat(facts_json) FROM provider_hold_facts ORDER BY goal_id");
        var stamp = ProviderHoldIndexStamp.TryRead(db, Token);
        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token,
            materializing: (_, _) => Assert.Fail("Usable fact was projected again")));
        Assert.Equal(before, Scalar(db, "SELECT group_concat(facts_json) FROM provider_hold_facts ORDER BY goal_id"));
        Assert.Equal(stamp, ProviderHoldIndexStamp.TryRead(db, Token));
    }

    [Fact]
    public async Task Backfill_RevisionChangesBeforePublish_LeavesMissForNextPass()
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var ids = await InsertAsync(db, [Snapshot(1)]);
        var missing = await ProviderHoldFactStore.BackfillAsync(db, Options, Token,
            materializing: (_, entering) =>
            {
                if (!entering) Execute(db, "UPDATE goals SET version=version+1");
            });
        Assert.Equal(ids[0].Value, Assert.Single(missing));
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM provider_hold_facts"));
        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token));
        Assert.Single((await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts);
    }

    [Fact]
    public async Task Backfill_StrippedDiagnostic_RestoresMultiProviderHistoryFromSnapshot()
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        GoalSnapshot[] snapshots = [Snapshot(1), Snapshot(2, true), Snapshot(3), Snapshot(4, true),
            Snapshot(5), Snapshot(6, true)];
        var ids = await InsertAsync(db, snapshots);
        var rows = await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        Execute(db, "DELETE FROM provider_hold_facts");
        var first = rows.Single(row => row.GoalId == ids[0].Value);
        var task = first.Tasks.Single();
        var stripped = task.VerificationHistory.Single() with { StandardError = "", AuthoritativeStandardError = null };
        var compact = first with { Tasks = [task with { LastVerification = stripped, VerificationHistory = [stripped] }] };
        Assert.Empty(ProviderHoldFactExtractor.Extract(compact).Exhaustions);
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE provider_hold_seed_evidence SET evidence_json=$json WHERE goal_id=$id";
        update.Parameters.AddWithValue("$json", GoalSnapshotArchiveCodec.Encode(
            JsonSerializer.SerializeToUtf8Bytes(compact, Options), System.IO.Compression.CompressionLevel.Fastest));
        update.Parameters.AddWithValue("$id", first.GoalId);
        Assert.Equal(1, await update.ExecuteNonQueryAsync(Token));

        var reads = new List<GoalSnapshotReadObservation>();
        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token, observer: reads.Add));
        Assert.Equal(first.GoalId, Assert.Single(reads, r => r.Operation == "provider-seed-snapshot-decode").GoalId);
        var stored = await ProviderHoldFactStore.ReadAsync(db, ids, Token);
        var facts = ids.Select(id => stored.Facts[id.Value]).ToArray();
        var goals = AgentOrchestratorKernel.FromSnapshot(new(snapshots, [])).Goals.OrderBy(g => g.Id.Value).ToArray();
        var expected = ProviderHoldHistory.ExhaustedBindings(goals);
        Assert.Equal(3, expected.Count);
        Assert.Equal(expected, ProviderHoldFactExtractor.MergeBindings(facts));
        Assert.Equal(goals.SelectMany(goal => ProviderHoldHistory.SeedAttempts(goal)),
            facts.SelectMany(row => row.SeedAttempts));
        Assert.Equal(goals.SelectMany(goal => ProviderHoldHistory.SeedRecoveryAttempts(goal)),
            facts.SelectMany(row => row.RecoveryAttempts));
        Assert.Equal(3, facts.Sum(row => row.RecoveryAttempts.Length));
        Assert.Single(facts[0].Exhaustions);
    }

    [Fact]
    public async Task Resolve_VersionOne_RebuildsScheduleAndBackfillsOnce()
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var snapshot = Snapshot(1);
        var ids = await InsertAsync(db, [snapshot]);
        var id = Assert.Single(ids).Value;
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        var goal = Assert.Single(AgentOrchestratorKernel.FromSnapshot(new([snapshot], [])).Goals);
        var expected = JsonSerializer.Serialize(ProviderHoldFactExtractor.Extract(goal));
        Execute(db, """
            UPDATE provider_hold_facts SET format_version=1, facts_json=json_remove(facts_json, '$.Schedule')
            """);
        var read = await ProviderHoldFactStore.ReadAsync(db, ids, Token);
        Assert.Equal(id, Assert.Single(read.Stale));
        Assert.Empty(read.Facts);
        var reads = new List<GoalSnapshotReadObservation>();
        var resolved = await ProviderHoldFactStore.ResolveAsync(db, ids, Options, Token, reads.Add);
        Assert.Contains(reads, item => item.GoalId == id);
        Assert.Equal(expected, JsonSerializer.Serialize(resolved.Facts[id]));
        Assert.Single(resolved.Facts[id].Schedule.Observations);

        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token));
        Assert.Equal(2L, Scalar(db, "SELECT format_version FROM provider_hold_facts"));
        Assert.Equal(expected, Scalar(db, "SELECT facts_json FROM provider_hold_facts"));
        var stamp = ProviderHoldIndexStamp.TryRead(db, Token);
        var before = Scalar(db, "SELECT marker || format_version || facts_json FROM provider_hold_facts");
        Assert.Empty(await ProviderHoldFactStore.BackfillAsync(db, Options, Token,
            materializing: (_, _) => Assert.Fail("Version two facts were projected again")));
        Assert.Equal(before, Scalar(db, "SELECT marker || format_version || facts_json FROM provider_hold_facts"));
        Assert.Equal(stamp, ProviderHoldIndexStamp.TryRead(db, Token));
        Assert.Single((await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts);
    }

    [Theory]
    [InlineData("$.Schedule.Notes")]
    [InlineData("$.Schedule.Observations")]
    [InlineData("$.Schedule.Supersessions")]
    [InlineData("$.Schedule.Dispatches")]
    [InlineData("$.Schedule.Recoveries")]
    public async Task Read_IncompleteSchedule_RejectsVersionTwo(string path)
    {
        using var fixture = new ProviderHoldSeedFixture();
        using var db = Open(fixture);
        var ids = await InsertAsync(db, [Snapshot(1)]);
        await ProviderHoldSeedEvidenceStore.ReadAsync(db, ids, Options, Token);
        Assert.Single((await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Facts);
        Execute(db, $"UPDATE provider_hold_facts SET facts_json=json_remove(facts_json, '{path}')");
        Assert.Equal(ids[0].Value, Assert.Single((await ProviderHoldFactStore.ReadAsync(db, ids, Token)).Stale));
    }

    private static SqliteConnection Open(ProviderHoldSeedFixture fixture) =>
        StateDbConnectionFactory.Open(fixture.Database, StateDbConnectionProfile.ReadWrite);

    private static GoalSnapshot Snapshot(int index, bool success = false)
    {
        var id = ProviderHoldSeedFixture.Id(index);
        var at = ProviderHoldSeedFixture.At.AddDays(index);
        var provider = index <= 2 ? "xAI" : index <= 4 ? "OpenAI" : "Anthropic";
        var dispatch = new TaskDispatchSnapshot("fixture", "run", ".", at, ProviderName: provider);
        var receipt = new TaskVerificationSnapshot("run", ".", success ? 0 : 1, "",
            success ? "" : "ERROR: weekly usage limit reached", at.AddMinutes(1),
            DispatchStartedAt: at, DispatchAttemptAt: at, CompletionVerdictVerifiedSuccess: success);
        var task = new TaskSnapshot(id, "Receipt", AgentRole.Tester, WorkTaskStatus.Completed, "tester",
            null, receipt, [receipt], dispatch, null, DispatchHistory: [dispatch], WorkerBuildInvocations: []);
        return new(id, "History", GoalStatus.Completed, [task], []);
    }

    private static async Task<GoalId[]> InsertAsync(SqliteConnection db, GoalSnapshot[] goals)
    {
        foreach (var goal in goals)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                INSERT INTO goals(id,status,objective,snapshot_json,version,updated_at)
                VALUES ($id,'Completed','History',$json,1,$at)
                """;
            command.Parameters.AddWithValue("$id", goal.Id);
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(goal, Options));
            command.Parameters.AddWithValue("$at", ProviderHoldSeedFixture.At.ToString("O"));
            await command.ExecuteNonQueryAsync(Token);
        }
        return goals.Select(goal => new GoalId(goal.Id)).ToArray();
    }

    private static object Scalar(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
