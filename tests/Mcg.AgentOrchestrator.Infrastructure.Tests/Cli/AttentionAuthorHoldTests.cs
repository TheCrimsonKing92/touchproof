using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Each case owns its workspace and uses the task-local console router.
public sealed class AttentionAuthorHoldTests : CliTaskQueryTestSupport
{
    [Fact]
    public void Reader_matches_identity_and_expires_at_the_boundary_without_renewal()
    {
        using var fixture = new Fixture();
        var item = fixture.Item;
        var now = new FixedTime(fixture.Start);
        var missing = new ConductorAuthorHoldReader(fixture.DirectoryPath, now);
        Assert.False(missing.Read(item.GoalId, item.TargetKind, item.TargetId).Held);
        Assert.False(File.Exists(fixture.PathToClaims));
        var store = fixture.Claims;
        Assert.True(store.TryClaim(item, fixture.Start));
        var expiry = fixture.Start + ConductorAuthorHoldReader.ClaimHoldWindow;
        var reader = new ConductorAuthorHoldReader(fixture.DirectoryPath, new FixedTime(expiry.AddTicks(-1)));
        Assert.False(reader.Read("other", item.TargetKind, item.TargetId).Held);
        Assert.False(reader.Read(item.GoalId, OperatorAnswerTargetKind.Clarification, item.TargetId).Held);
        Assert.False(reader.Read(item.GoalId, item.TargetKind, "other").Held);
        Assert.True(reader.Read(item.GoalId, item.TargetKind, item.TargetId).Held);
        store.Preserve(item, "pending");
        Assert.True(reader.Read(item.GoalId, item.TargetKind, item.TargetId).Held);
        store.Complete(item.Identity, "retryable");
        Assert.True(reader.Read(item.GoalId, item.TargetKind, item.TargetId).Held);
        var boundary = new ConductorAuthorHoldReader(fixture.DirectoryPath, new FixedTime(expiry));
        Assert.Equal(new AuthorHold(false), boundary.Read(item.GoalId, item.TargetKind, item.TargetId));
        Assert.Equal("retryable", fixture.Scalar("SELECT outcome FROM author_claims"));
        Assert.Equal(fixture.Start.ToString("O"), fixture.Scalar("SELECT claimed_at FROM author_claims"));
    }

    [Fact]
    public async Task Show_text_and_json_list_held_and_not_held_waits()
    {
        using var fixture = new Fixture();
        var store = fixture.Claims;
        Assert.True(store.TryClaim(fixture.Item, fixture.Start));
        var absent = fixture.AddWait("Absent");
        var released = fixture.AddWait("Released");
        var decided = fixture.AddWait("Decided");
        Assert.True(store.TryClaim(released, fixture.Start));
        Assert.True(store.Release(released.Identity));
        Assert.True(store.TryClaim(decided, fixture.Start));
        store.Complete(decided.Identity, "accepted");

        var (text, rows) = await fixture.ShowAsync();
        var expiry = fixture.Start + TimeSpan.FromMinutes(30);
        var live = rows[fixture.Item.TargetId];
        Assert.True(live.GetProperty("held").GetBoolean());
        Assert.Equal("Author", live.GetProperty("holder").GetString());
        Assert.Equal(fixture.Start, live.GetProperty("claimedAt").GetDateTimeOffset());
        Assert.Equal(expiry, live.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Contains($"{fixture.Item.TargetId} Author hold: held holder=Author claimedAt={fixture.Start:O} expiresAt={expiry:O}", text);
        foreach (var other in new[] { absent, released, decided })
        {
            Assert.Contains($"{other.TargetId} Author hold: not-held", text);
            var row = rows[other.TargetId];
            Assert.False(row.GetProperty("held").GetBoolean());
            foreach (var key in new[] { "holder", "claimedAt", "expiresAt" })
                Assert.Equal(JsonValueKind.Null, row.GetProperty(key).ValueKind);
        }
    }

    [Fact]
    public async Task Answer_on_live_hold_is_refused_before_queueing_and_logged()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Claims.TryClaim(fixture.Item, fixture.Start));
        var error = Assert.Throws<InvalidOperationException>(() => fixture.Answer());
        Assert.Contains("Author", error.Message);
        Assert.Contains(fixture.Start.ToString("O"), error.Message);
        Assert.Contains((fixture.Start + TimeSpan.FromMinutes(30)).ToString("O"), error.Message);
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Item.GoalId));
        var line = Assert.Single(File.ReadAllLines(fixture.Workspace.ConductEventsLogPath),
            value => value.Contains("author-hold-answer-refused", StringComparison.Ordinal));
        Assert.Contains("holder=Author", line);
        Assert.Contains(fixture.Item.TargetId, line);
        Assert.Contains(fixture.Item.GoalId, line);
    }

    [Fact]
    public async Task Answer_refusal_survives_conduct_log_failure()
    {
        using var fixture = new Fixture();
        Assert.True(fixture.Claims.TryClaim(fixture.Item, fixture.Start));
        Directory.CreateDirectory(fixture.Workspace.ConductEventsLogPath);
        var error = Assert.Throws<InvalidOperationException>(() => fixture.Answer());
        Assert.Contains("Author", error.Message);
        Assert.Contains(fixture.Start.ToString("O"), error.Message);
        Assert.Contains((fixture.Start + TimeSpan.FromMinutes(30)).ToString("O"), error.Message);
        Assert.Contains("conduct event could not be recorded:", error.Message);
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Item.GoalId));
    }

    [Theory]
    [InlineData("released")]
    [InlineData("expired")]
    [InlineData("override")]
    public async Task Answer_is_accepted_after_release_expiry_and_with_override(string mode)
    {
        using var fixture = new Fixture();
        var store = fixture.Claims;
        Assert.True(store.TryClaim(fixture.Item, mode == "expired" ? fixture.Start.AddHours(-1) : fixture.Start));
        if (mode == "released") Assert.True(store.Release(fixture.Item.Identity));
        fixture.Answer(mode == "override" ? ["--override-author-hold"] : []);
        var intent = await fixture.SingleAsync();
        using var json = JsonDocument.Parse(intent.PayloadJson);
        Assert.Equal(mode == "override", json.RootElement.TryGetProperty("overrideAuthorHold", out var flag) && flag.GetBoolean());
        fixture.Apply();
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Intents.GetAsync(intent.Id))!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Override_is_recorded_on_payload_and_applied_timeline(bool claimed)
    {
        using var fixture = new Fixture();
        if (claimed) Assert.True(fixture.Claims.TryClaim(fixture.Item, fixture.Start));
        fixture.Answer("--override-author-hold");
        var intent = await fixture.SingleAsync();
        using var json = JsonDocument.Parse(intent.PayloadJson);
        Assert.True(json.RootElement.GetProperty("overrideAuthorHold").GetBoolean());
        Assert.Equal("Replacement", json.RootElement.GetProperty("text").GetString());
        fixture.Apply();
        Assert.Contains("override-author-hold=true", fixture.History(intent.Id));
    }

    [Fact]
    public async Task Supersede_without_hold_is_unchanged()
    {
        using var fixture = new Fixture();
        fixture.Kernel.SubmitHumanInput(new HumanInputRequestId(fixture.Item.TargetId), "Original");
        Assert.True(fixture.Claims.TryClaim(fixture.Item, fixture.Start));
        Assert.Throws<InvalidOperationException>(() => fixture.Answer("--supersede", "--reason", "Correction"));
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Item.GoalId));
        Assert.True(fixture.Claims.Release(fixture.Item.Identity));
        fixture.Answer("--supersede", "--reason", "Correction");
        var intent = await fixture.SingleAsync();
        fixture.Apply();
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Intents.GetAsync(intent.Id))!.Status);
        var request = Assert.Single(fixture.Kernel.HumanInputRequests);
        Assert.Equal(2, request.AnswerHistory.Count);
        Assert.Equal($"Replacement\n\nSupersede reason (operator intent {intent.Id}):\nCorrection", request.AuthoritativeAnswer!.Text);
    }

    [Theory]
    [InlineData("store-unreadable")]
    [InlineData("schema-unsupported")]
    [InlineData("claim-timestamp-invalid")]
    public async Task Unknown_holds_are_visible_and_do_not_prevent_submission(string label)
    {
        using var fixture = new Fixture();
        if (label == "store-unreadable")
            await File.WriteAllTextAsync(fixture.PathToClaims, new string('x', 512));
        else
        {
            Assert.True(fixture.Claims.TryClaim(fixture.Item, fixture.Start));
            fixture.Scalar(label == "schema-unsupported"
                ? "UPDATE store_schema_versions SET version = 2 WHERE store_name = 'author-claims'"
                : "UPDATE author_claims SET claimed_at = 'invalid'");
        }
        var (text, rows) = await fixture.ShowAsync();
        Assert.Contains($"Author hold: unknown ({label})", text);
        var hold = rows[fixture.Item.TargetId];
        Assert.Equal("unknown", hold.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, hold.GetProperty("held").ValueKind);
        Assert.Equal(label, hold.GetProperty("failure").GetString());
        fixture.Answer();
        var intent = await fixture.SingleAsync();
        using var json = JsonDocument.Parse(intent.PayloadJson);
        Assert.Equal(label, json.RootElement.GetProperty("authorHoldUnknown").GetString());
        Assert.Contains(label, await File.ReadAllTextAsync(fixture.Workspace.ConductEventsLogPath));
        fixture.Apply();
        Assert.Contains($"author-hold-unknown={label}", fixture.History(intent.Id));
    }

    private sealed class FixedTime(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    private sealed class Fixture : IDisposable
    {
        internal OrchestratorWorkspace Workspace { get; } = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal Goal Goal { get; }
        internal ConductorAuthorItem Item { get; }
        internal DateTimeOffset Start { get; } = DateTimeOffset.UtcNow.AddMinutes(-1);
        internal string DirectoryPath => Workspace.OrchestratorDirectory;
        internal string PathToClaims => Path.Combine(DirectoryPath, "author-claims.db");
        internal ConductorAuthorClaimStore Claims => new(PathToClaims);
        internal SqliteOperatorIntentStore Intents => SqliteOperatorIntentStore.ForDirectories(DirectoryPath, Workspace.LogDirectory);

        internal Fixture()
        {
            Goal = Kernel.CreateGoal("Author claim", [new TaskSpec(TaskId.New(), "Scope", AgentRole.Planner)]);
            _ = CollaborationItemStore.ForDirectory(DirectoryPath);
            Item = AddWait("Which scope?");
        }

        internal ConductorAuthorItem AddWait(string question)
        {
            var wait = Kernel.RequestHumanInput(Goal.Id, null, question);
            return new(OperatorAnswerTargetKind.HumanInput, wait.Id.Value, Goal.Id.Value, question, null);
        }

        internal object? Scalar(string sql)
        {
            using var connection = new SqliteConnection($"Data Source={PathToClaims};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        internal async Task<(string Text, Dictionary<string, JsonElement> Rows)> ShowAsync()
        {
            StateDbMigrations.EnsureUpToDate(Workspace.SqliteStatePath);
            var repository = new SqliteOrchestratorStateRepository(Workspace.SqliteStatePath);
            await repository.SaveAsync(Kernel);
            var queries = SqliteOrchestratorStateRepository.OpenReadOnly(Workspace.SqliteStatePath);
            var text = CliAttentionShowTextGoalScopedReadTests.ReadAttention(["attention", "show", Goal.Id.Value], queries, Workspace);
            var json = CaptureConsole(() => CliAttentionShowJsonQueryCommand.Execute(
                ["attention", "show", Goal.Id.Value, "--json"], queries, Workspace));
            using var document = JsonDocument.Parse(json);
            var rows = document.RootElement.GetProperty("payload").GetProperty("waits").EnumerateArray()
                .ToDictionary(row => row.GetProperty("id").GetString()!, row => row.GetProperty("authorHold").Clone());
            return (text, rows);
        }

        internal void Answer(params string[] flags)
        {
            string[] args = ["attention", "answer", Item.TargetId, "Replacement", .. flags];
            CliCommandHelp.ThrowIfInvalidFlags(args);
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? current = null;
            CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(CliArgumentParser.NormalizeArgs(args),
                Kernel, Workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current));
        }

        internal async Task<OperatorIntentRecord> SingleAsync() =>
            Assert.Single(await Intents.ListForGoalAsync(Item.GoalId));

        internal void Apply()
        {
            var coordinator = OperatorIntentCoordinator.CreateDefault(Workspace);
            coordinator.ExecutePending(Kernel, Goal);
            coordinator.CompletePersisted([Goal.Id]);
        }

        internal string History(string id) =>
            Assert.Single(Goal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == id).Message;

        public void Dispose() => Directory.Delete(Workspace.RootDirectory, recursive: true);
    }
}
