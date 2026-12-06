using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each test owns its workspace and stores.
public sealed class StandingRulingActivityLogTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AppendedRecords_RoundTripThroughWorkspacePath()
    {
        using var fixture = new WorkspaceFixture();
        var path = fixture.Workspace.StandingRulingActivityPath;
        Assert.Equal(Path.Combine(fixture.Workspace.OrchestratorDirectory, "standing-ruling-activity.json"), path);
        var applied = StandingRulingActivity.Applied("goal-a", "ruling-a", "fork-a", "Author answer.");
        var corrected = new StandingRulingActivity(StandingRulingActivityKind.Corrected,
            "goal-a", "ruling-a", "fork-a", default, "Use a different key.\nRetain the old key for display.");
        await fixture.AppendAsync(applied);
        var later = Cutoff.AddMinutes(1);
        var appended = await new StandingRulingActivityLog(path, () => later).AppendAsync([corrected]);
        Assert.True(appended.Succeeded, appended.Failure);

        var records = await new StandingRulingActivityLog(path).ListAllAsync();
        Assert.Equal(new[] { applied with { RecordedAt = Cutoff }, corrected with { RecordedAt = later } }, records);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal("Applied", json.RootElement[0].GetProperty("Kind").GetString());
        Assert.Equal("Corrected", json.RootElement[1].GetProperty("Kind").GetString());
    }

    [Fact]
    public async Task RecordRulingCorrectionAsync_AppendsOneNullKeyCorrectionForMatchingApplications()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.AppendAsync(
            StandingRulingActivity.Applied("GOAL-A", "ruling-a", null, "First fork."),
            StandingRulingActivity.Applied("goal-a", "ruling-a", null, "Second fork."));

        var result = await fixture.Log.RecordRulingCorrectionAsync("goal-a", "ruling-a", " Use Paddle = monthly ");

        Assert.True(result.Succeeded, result.Failure);
        var correction = Assert.Single(await fixture.Log.ListAllAsync(), entry => entry.Kind == StandingRulingActivityKind.Corrected);
        Assert.Equal(new StandingRulingActivity(
            StandingRulingActivityKind.Corrected, "goal-a", "ruling-a", null, Cutoff, " Use Paddle = monthly "), correction);
    }

    [Fact]
    public async Task RecordRulingCorrectionAsync_RejectsHistoryWithoutAnExactRefinerApplication()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.AppendAsync(
            StandingRulingActivity.Applied("goal-b", "ruling-a", null, "Other goal."),
            StandingRulingActivity.Applied("goal-a", "RULING-A", null, "Other ruling."),
            StandingRulingActivity.Applied("goal-a", "ruling-a", "fork-a", "Clarification."),
            new(StandingRulingActivityKind.Corrected, "goal-a", "ruling-a", null, default, "Earlier correction."));
        var original = await fixture.Log.ListAllAsync();

        var result = await fixture.Log.RecordRulingCorrectionAsync("goal-a", "ruling-a", "Use Paddle.");

        Assert.False(result.Succeeded);
        Assert.Contains("Goal goal-a has no refiner-applied entry for standing ruling ruling-a", result.Failure, StringComparison.Ordinal);
        Assert.Equal(original, await fixture.Log.ListAllAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid JSON")]
    [InlineData("{}")]
    [InlineData("[null]")]
    public async Task MissingOrMalformedFile_ReadsAsEmpty(string? fileContents)
    {
        using var fixture = new WorkspaceFixture();
        var path = fixture.Workspace.StandingRulingActivityPath;
        if (fileContents is not null)
        {
            Directory.CreateDirectory(fixture.Workspace.OrchestratorDirectory);
            await File.WriteAllTextAsync(path, fileContents);
        }

        Assert.Empty(await fixture.Log.ListAllAsync());

        if (fileContents is not null)
        {
            var append = await fixture.Log.AppendAsync([StandingRulingActivity.Applied("goal", "ruling", null, "Fork.")]);
            Assert.False(append.Succeeded);
            Assert.Equal(fileContents, await File.ReadAllTextAsync(path));
        }
    }

    [Fact]
    public async Task ActivityCommand_ReportsCountsInTextAndJson()
    {
        using var fixture = new WorkspaceFixture();
        var store = new StandingRulingStore(fixture.Workspace.StandingRulingsPath, () => Cutoff.AddDays(2));
        var first = new StandingRuling("ruling-a", "cache", "Use file identity.", new(["runtime"], null, "Cache"),
            "answer-a", "origin", "owner", Cutoff);
        Assert.True((await store.RecordAsync(first)).Succeeded);
        Assert.True((await store.RecordAsync(first with { Id = "ruling-b", RecordedAt = Cutoff.AddDays(1) })).Succeeded);
        Assert.True((await store.RetireAsync(first.Id, "Retired.")).Succeeded);

        await fixture.RaiseAtAsync("before", "goal-a", Cutoff.AddTicks(-1), resolved: true);
        await fixture.RaiseAtAsync("boundary", "goal-a", Cutoff);
        await fixture.RaiseAtAsync("later", "goal-c", Cutoff.AddDays(1));
        await fixture.RaiseAtAsync("notice", "goal-notice", Cutoff, type: CollaborationItemType.Notice);
        await fixture.AppendAsync(
            StandingRulingActivity.Applied("goal-a", "ruling-a", "boundary", "Submitted."),
            StandingRulingActivity.Applied("goal-a", "ruling-b", "boundary", "Submitted."),
            new(StandingRulingActivityKind.Corrected, "goal-a", "ruling-a", "boundary", default, "Corrected."),
            new(StandingRulingActivityKind.Corrected, "goal-b", "ruling-historical", "historical", default, "Corrected."));

        var text = fixture.Run("--activity");
        Assert.Equal(new[]
        {
            $"firstRulingRecordedAt={Cutoff:O}",
            "goalId=goal-a | clarificationsBefore=1 | clarificationsAfter=1 | applied=2 | corrected=1",
            "goalId=goal-b | clarificationsBefore=0 | clarificationsAfter=0 | applied=0 | corrected=1",
            "goalId=goal-c | clarificationsBefore=0 | clarificationsAfter=1 | applied=0 | corrected=0",
            "rulingId=ruling-a | corrected=1",
            "rulingId=ruling-b | corrected=0",
            "rulingId=ruling-historical | corrected=1"
        }, text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(text, fixture.Run("--activity", "--all"));

        using var json = JsonDocument.Parse(fixture.Run("--activity", "--json"));
        var report = json.RootElement;
        Assert.Equal(Cutoff, report.GetProperty("firstRulingRecordedAt").GetDateTimeOffset());
        Assert.Collection(report.GetProperty("goals").EnumerateArray(),
            row => AssertGoal(row, "goal-a", before: 1, after: 1, applied: 2, corrected: 1),
            row => AssertGoal(row, "goal-b", before: 0, after: 0, applied: 0, corrected: 1),
            row => AssertGoal(row, "goal-c", before: 0, after: 1, applied: 0, corrected: 0));
        Assert.Collection(report.GetProperty("rulings").EnumerateArray(),
            row => AssertRuling(row, "ruling-a", corrected: 1),
            row => AssertRuling(row, "ruling-b", corrected: 0),
            row => AssertRuling(row, "ruling-historical", corrected: 1));
    }

    [Fact]
    public async Task ActivityCommand_WithoutRulings_CountsAllClarificationsBefore()
    {
        using var fixture = new WorkspaceFixture();
        await fixture.RaiseAtAsync("first", "goal-a", Cutoff);
        await fixture.AppendAsync(StandingRulingActivity.Applied("goal-a", "ruling-historical", "first", "Submitted."));

        using var json = JsonDocument.Parse(fixture.Run("--activity", "--json"));
        var report = json.RootElement;
        Assert.Equal(JsonValueKind.Null, report.GetProperty("firstRulingRecordedAt").ValueKind);
        AssertGoal(Assert.Single(report.GetProperty("goals").EnumerateArray()), "goal-a",
            before: 1, after: 0, applied: 1, corrected: 0);
        AssertRuling(Assert.Single(report.GetProperty("rulings").EnumerateArray()), "ruling-historical", corrected: 0);
    }

    private static void AssertGoal(JsonElement row, string id, int before, int after, int applied, int corrected)
    {
        Assert.Equal(id, row.GetProperty("goalId").GetString());
        Assert.Equal(before, row.GetProperty("clarificationsBefore").GetInt32());
        Assert.Equal(after, row.GetProperty("clarificationsAfter").GetInt32());
        Assert.Equal(applied, row.GetProperty("applied").GetInt32());
        Assert.Equal(corrected, row.GetProperty("corrected").GetInt32());
    }

    private static void AssertRuling(JsonElement row, string id, int corrected)
    {
        Assert.Equal(id, row.GetProperty("rulingId").GetString());
        Assert.Equal(corrected, row.GetProperty("corrected").GetInt32());
    }

    private sealed class WorkspaceFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("standing-ruling-activity-");
        public OrchestratorWorkspace Workspace { get; }
        public StandingRulingActivityLog Log { get; }

        public WorkspaceFixture()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root.FullName);
            Log = new StandingRulingActivityLog(Workspace.StandingRulingActivityPath, () => Cutoff);
        }

        public async Task AppendAsync(params StandingRulingActivity[] entries)
        {
            var result = await Log.AppendAsync(entries);
            Assert.True(result.Succeeded, result.Failure);
        }

        public async Task RaiseAtAsync(string key, string goalId, DateTimeOffset raisedAt, bool resolved = false,
            CollaborationItemType type = CollaborationItemType.Clarification)
        {
            var store = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
            var item = await store.RaiseAsync(type, goalId, key, key, key);
            if (resolved)
                Assert.True(await store.TryResolveAsync(key, "Resolved."));

            // The store stamps RaisedAt itself. Set the fixture's timestamps without waiting on the clock.
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(Workspace.OrchestratorDirectory, "collaboration-items.db"), Pooling = false
            }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE collaboration_items SET raised_at = $raised_at WHERE id = $id";
            command.Parameters.AddWithValue("$raised_at", raisedAt.ToString("O"));
            command.Parameters.AddWithValue("$id", item.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public string Run(params string[] flags)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exitCode = CliStandingRulingCommands.Run(["standing-rulings", .. flags], Workspace, output, error);
            Assert.True(exitCode == 0, error.ToString());
            Assert.Equal(string.Empty, error.ToString());
            return output.ToString();
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
