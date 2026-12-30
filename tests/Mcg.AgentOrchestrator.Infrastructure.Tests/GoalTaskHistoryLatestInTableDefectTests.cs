using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using SQLitePCL;

// Parallel-safe: faults are confined to a private database.
public sealed class GoalTaskHistoryLatestInTableDefectTests
{
    [Fact]
    public async Task SummaryRead_TableBackedGoal_MatchesFullLoadHistoriesWithoutTimelineRead()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var goal = GoalTimelineTestSupport.Snapshot();
        var id = new GoalId(goal.Id);
        await fixture.Repository.SaveGoalSnapshotsAsync([goal]);
        using var document = System.Text.Json.JsonDocument.Parse(fixture.RawGoal(goal.Id));
        Assert.Equal(goal.Timeline.Count, document.RootElement.GetProperty("TimelineInTable").GetInt32());
        Assert.All(document.RootElement.GetProperty("Tasks").EnumerateArray(), task =>
        {
            Assert.True(task.TryGetProperty("HistoryInTable", out _));
            Assert.False(task.TryGetProperty("DispatchHistory", out _));
            Assert.False(task.TryGetProperty("VerificationHistory", out _));
        });
        var statements = new List<string>();
        delegate_trace trace = (_, sql) => statements.Add(sql.utf8_to_string());
        void Observe(SqliteConnection connection, string path)
        {
            if (string.Equals(path, fixture.DatabasePath, StringComparison.OrdinalIgnoreCase))
                raw.sqlite3_trace(connection.Handle, trace, null);
        }

        var reads = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.DatabasePath, reads.Add);
        GoalSnapshot full;
        GoalSnapshot summary;
        StateDbConnectionFactory.ConnectionOpenedForDiagnostics += Observe;
        try
        {
            full = (await repository.LoadGoalsAsync([id])).ExportGoalSnapshot(id);
            Assert.Contains(statements, sql => sql.Contains("goal_timeline", StringComparison.OrdinalIgnoreCase));
            statements.Clear();
            reads.Clear();
            summary = (await repository.LoadSummaryGoalsAsync([id])).ExportGoalSnapshot(id);
            Assert.Contains(statements, sql => sql.Contains("goal_task_history", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(statements, sql => sql.Contains("goal_timeline", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= Observe;
            GC.KeepAlive(trace);
        }

        Assert.NotEmpty(full.Timeline);
        Assert.All(full.Tasks, task =>
        {
            Assert.NotEmpty(task.DispatchHistory!);
            Assert.NotEmpty(task.VerificationHistory!);
        });

        Assert.Empty(summary.Timeline);
        Assert.Equal(GoalTaskHistoryTestFixture.Json(full with { Timeline = [] }), GoalTaskHistoryTestFixture.Json(summary));
        Assert.DoesNotContain(reads, read => read.Operation == "engineering-practices");
        Assert.Equal(goal.Id, Assert.Single(reads, read => read.Operation == "summary-task-history-hydrate").GoalId);
    }

    [Fact]
    public async Task ConsoleAdapterForwardsSummaryReadToSqlite()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var goal = GoalTimelineTestSupport.Snapshot();
        var id = new GoalId(goal.Id);
        IOrchestratorStateQueries console = new EmptyOwnerConsoleStateQueries(fixture.DatabasePath);
        await fixture.Repository.SaveGoalSnapshotsAsync([goal]);
        fixture.Execute("DELETE FROM goal_timeline");

        await Assert.ThrowsAsync<InvalidDataException>(() => console.LoadGoalsAsync([id]));
        var summary = (await console.LoadSummaryGoalsAsync([id])).ExportGoalSnapshot(id);
        Assert.Equal(GoalTaskHistoryTestFixture.Json(goal.Tasks), GoalTaskHistoryTestFixture.Json(summary.Tasks));
    }

    [Fact]
    public async Task SummaryRead_LiveTaskWait_TakesFullLoadFallback()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var seed = GoalTimelineTestSupport.Snapshot();
        var id = new GoalId(seed.Id);
        var waiting = seed.Tasks[0] with { Status = WorkTaskStatus.WaitingForHuman };
        var goal = seed with
        {
            Status = GoalStatus.WaitingForHuman,
            Tasks = [waiting, .. seed.Tasks.Skip(1)],
            Timeline = [.. seed.Timeline, new ProgressEventSnapshot(seed.Id, waiting.Id,
                ProgressKind.HumanInputRequested, "Confirm the selection", GoalTimelineTestSupport.At.AddMinutes(1))]
        };
        await fixture.Repository.SaveAsync(AgentOrchestratorKernel.FromSnapshot(new([goal], [])));
        var full = (await fixture.Repository.LoadGoalsAsync([id])).ExportGoalSnapshot(id);
        Assert.Equal(GoalStatus.WaitingForHuman, full.Status);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, full.Tasks[0].Status);
        Assert.Contains(full.Timeline, entry => entry.Kind == ProgressKind.HumanInputRequested);
        var reads = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.DatabasePath, reads.Add);
        var summary = (await repository.LoadSummaryGoalsAsync([id])).ExportGoalSnapshot(id);
        Assert.Equal(GoalTaskHistoryTestFixture.Json(full), GoalTaskHistoryTestFixture.Json(summary));
        Assert.Contains(reads, read => read.Operation == "engineering-practices");

        fixture.Execute("DELETE FROM goal_timeline");
        await Assert.ThrowsAsync<InvalidDataException>(() => repository.LoadSummaryGoalsAsync([id]));
    }

    [Fact]
    public async Task SummaryRead_ArchivedMetadataOnlyGoal_MatchesFullLoad()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var goal = GoalTimelineTestSupport.Snapshot();
        var id = new GoalId(goal.Id);
        await fixture.Repository.SaveGoalSnapshotsAsync([goal]);
        Assert.Equal(1, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(GoalTaskHistoryTestFixture.At.AddDays(1)));
        Assert.Contains("\"IsMetadataOnly\":true", fixture.RawGoal(goal.Id));
        var full = (await fixture.Repository.LoadGoalsAsync([id])).ExportGoalSnapshot(id);
        Assert.False(full.IsMetadataOnly);
        Assert.NotEmpty(full.Tasks);
        fixture.Execute("DELETE FROM goal_timeline");
        var reads = new List<GoalSnapshotReadObservation>();
        var repository = SqliteOrchestratorStateRepository.OpenReadOnly(fixture.DatabasePath, reads.Add);
        var summary = (await repository.LoadSummaryGoalsAsync([id])).ExportGoalSnapshot(id);

        Assert.Equal(GoalTaskHistoryTestFixture.Json(full with { Timeline = [] }), GoalTaskHistoryTestFixture.Json(summary));
        Assert.Equal(goal.Id, Assert.Single(reads, read => read.Operation == "archive-deserialized").GoalId);
        Assert.DoesNotContain(reads, read => read.Operation == "engineering-practices");
    }

    [Theory]
    [InlineData("verification", "zero")]
    [InlineData("verification", "null")]
    [InlineData("verification", "missing")]
    [InlineData("verification", "bad-flag")]
    [InlineData("dispatch", "zero")]
    [InlineData("dispatch", "null")]
    [InlineData("dispatch", "missing")]
    [InlineData("dispatch", "bad-flag")]
    public async Task TrueMarker_InvalidCountOrMissingRow_FailsEveryReader(string kind, string defect)
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var goal = GoalTaskHistoryTestFixture.LatestSnapshot();
        await fixture.Repository.SaveGoalSnapshotsAsync([goal]);
        fixture.MarkStoredLatest(goal.Id);
        var property = kind == "verification" ? "Verification" : "Dispatch";
        if (defect != "bad-flag")
            fixture.Execute($"DELETE FROM goal_task_history WHERE task_id = '{goal.Tasks[0].Id}' AND kind = '{kind}'");
        if (defect is "zero" or "null")
            fixture.Execute($"UPDATE goals SET snapshot_json = json_set(snapshot_json, '$.Tasks[0].HistoryInTable.{property}', {(defect == "zero" ? "0" : "NULL")})");
        if (defect == "bad-flag")
            fixture.Execute($"UPDATE goals SET snapshot_json = json_set(snapshot_json, '$.Tasks[0].HistoryInTable.Latest{property}InTable', 'true')");
        var id = new GoalId(goal.Id);
        using var connection = fixture.Open();
        Func<Task>[] readers =
        [
            async () => { await fixture.Repository.LoadGoalAsync(id); },
            async () => { await fixture.Repository.LoadAsync(); },
            async () => { await fixture.Repository.LoadGoalsAsync([id]); },
            async () => { await fixture.Repository.LoadStatusGoalsAsync([id]); },
            async () => { await fixture.Repository.LoadBoardSnapshotAsync(); },
            async () => { await fixture.Repository.FindGoalSnapshotsByIdPrefixAsync(goal.Id[..8], 1); },
            async () => { await fixture.Repository.FindTaskSnapshotsByIdPrefixAsync(goal.Tasks[0].Id, 1); },
            async () => { await fixture.Repository.TransactGoalAsync(id, (snapshot, _) => Task.FromResult((false, snapshot, true))); },
            async () => { await fixture.Repository.TransactGoalStateAsync(id, (state, _) => Task.FromResult((false, state, true))); },
            async () => { await ProviderHoldSeedEvidenceReader.ReadAsync(connection, [id], GoalTaskHistoryTestFixture.Options, default); },
            async () => { await fixture.Repository.ReadAttentionProjectionAsync(); },
            async () => { await fixture.Repository.ListCompletedGoalSimilarityDocumentsAsync(); }
        ];
        foreach (var read in readers)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(read);
            Assert.Contains(goal.Id, error.Message);
            Assert.Contains(goal.Tasks[0].Id, error.Message);
            Assert.Contains(kind, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(0, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(GoalTaskHistoryTestFixture.At.AddDays(1)));
        Assert.DoesNotContain("\"IsMetadataOnly\":true", fixture.RawGoal(goal.Id));
    }
}
