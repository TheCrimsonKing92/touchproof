using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: each test owns its databases, event log and evaluation clock.
public sealed class JudgePanelDeliveryBarTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("judge-panel-delivery-");
    private OrchestratorWorkspace Workspace => OrchestratorWorkspace.ForDirectory(_root.FullName);
    private string StorePath => Path.Combine(Workspace.OrchestratorDirectory, "judge-panel.db");

    [Fact]
    public void OverdueSuspensions_ReportEveryOverdueJudgeEvenWithDelivery()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedSuspension("judge-z", Now.AddHours(-5));
        SeedSuspension("judge-a", Now.AddHours(-6));
        SeedSuspension("judge-within-cap", Now.AddHours(-1));
        SeedCase("delivered", Now, Now, terminal: "completed", secondProvider: "claude-cli");

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Breached, result.State);
        Assert.Contains("overdueJudges=[judge-a suspensionAge=06:00:00, judge-z suspensionAge=05:00:00]", result.Evidence);
        Assert.Contains("suspensionCooldownCap=04:00:00", result.Evidence);
        Assert.Contains("arrivedCases=1 completedCases=1", result.Evidence);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void SuspensionsWithinOrAtCooldownCap_Clear(int hours)
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedSuspension("judge-suspended", Now.AddHours(-hours));

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Clear, result.State);
        Assert.Contains("no overdue judges", result.Evidence);
    }

    [Theory]
    [InlineData(-12, "completed", "claude-cli", 1)]
    [InlineData(0, "completed", "claude-cli", 1)]
    [InlineData(-13, "completed", "claude-cli", 0)]
    [InlineData(1, "completed", "claude-cli", 0)]
    [InlineData(-1, "completed", null, 0)]
    [InlineData(-1, "completed", "codex-cli", 0)]
    [InlineData(-1, "superseded", "claude-cli", 1)]
    public void ArrivalsRequireACompletedJudgmentInTheWindow(int completionHours, string terminal,
        string? secondProvider, int completed)
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedCase("arrived", Now.AddHours(-12).ToOffset(TimeSpan.FromHours(4)));
        SeedCase("judged", Now.AddHours(-13), Now.AddHours(completionHours).ToOffset(TimeSpan.FromHours(-5)),
            terminal, secondProvider);
        SeedCase("future-arrival", Now.AddTicks(1));

        var result = Evaluate();

        Assert.Equal(completed == 0 ? CapabilityBarState.Breached : CapabilityBarState.Clear, result.State);
        Assert.Contains($"deliveryWindow=12h arrivedCases=1 completedCases={completed}", result.Evidence);
    }

    [Fact]
    public void SupersededCasesWithCompleteJudgments_CountAsDeliveredAndClear()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedCase("superseded-a", Now.AddHours(-2), Now.AddHours(-1), "superseded", "claude-cli");
        SeedCase("superseded-b", Now.AddHours(-2), Now.AddHours(-1), "superseded", "claude-cli");

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Clear, result.State);
        Assert.EndsWith("arrivedCases=2 completedCases=2 supersededAfterJudgment=2", result.Evidence);
    }

    [Fact]
    public void ArrivalsWithoutACompleteJudgment_BreachEvenWhenSuperseded()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedCase("superseded-partial", Now.AddHours(-2), Now.AddHours(-1), "superseded");
        SeedCase("pending", Now.AddHours(-1));

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Breached, result.State);
        Assert.EndsWith("arrivedCases=2 completedCases=0 supersededAfterJudgment=0", result.Evidence);
    }

    [Fact]
    public void SupersededAfterJudgment_IsCountedSeparatelyFromCompletedCases()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedCase("completed", Now.AddHours(-2), Now.AddHours(-1), "completed", "claude-cli");
        SeedCase("superseded", Now.AddHours(-2), Now.AddHours(-1), "superseded", "claude-cli");

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Clear, result.State);
        Assert.EndsWith("arrivedCases=2 completedCases=2 supersededAfterJudgment=1", result.Evidence);
    }

    [Fact]
    public void LegacyRowsWithoutTimestamps_ClearWithoutCountingTheirClaimsOrJudgments()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedCase("legacy-pending", null);
        SeedCase("legacy-terminal", null, terminal: "completed", secondProvider: "claude-cli");
        using var connection = OpenStore();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE panel_cases SET claimed_at = $now WHERE case_id = 'legacy-pending'";
        command.Parameters.AddWithValue("$now", Timestamp(Now));
        command.ExecuteNonQuery();

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Clear, result.State);
        Assert.Contains("arrivedCases=0 completedCases=0", result.Evidence);
    }

    [Fact]
    public void MissingStore_IsUnevaluableAndIsNotCreated()
    {
        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Unevaluable, result.State);
        Assert.Contains("judge panel store is missing", result.Evidence);
        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public void IncompatibleStore_IsUnevaluable()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        using var connection = OpenStore();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE panel_calls";
        command.ExecuteNonQuery();

        Assert.Equal(CapabilityBarState.Unevaluable, Evaluate().State);
    }

    [Fact]
    public void SuspendedJudgeWithoutTimestamp_IsUnevaluable()
    {
        JudgePanelStoreSetup.Setup(StorePath);
        SeedSuspension("judge-missing-time", null);

        var result = Evaluate();

        Assert.Equal(CapabilityBarState.Unevaluable, result.State);
        Assert.Contains("judge-missing-time", result.Evidence);
    }

    [Fact]
    public async Task RegisteredBar_RaisesOneDecisionAndEventAndRestoresItOnDelivery()
    {
        var bar = Assert.Single(CapabilityBars.Declare(Workspace, _ => { }), item => item.Capability == "judge-panel");
        Assert.Equal(TimeSpan.FromMinutes(10), bar.EvaluationInterval);
        var store = new ConductorJudgePanelCaseStore(StorePath);
        store.Start(Now.AddDays(-2), [new("goal", Now.AddDays(-1))]);
        var arrived = store.Enqueue(new("goal", "candidate", "base", "criteria", "trigger", "test", "packet"));
        using var connection = OpenStore(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT admitted_at FROM panel_cases WHERE case_id = $id";
        command.Parameters.AddWithValue("$id", arrived.Id);
        var admittedAt = DateTimeOffset.Parse(Assert.IsType<string>(command.ExecuteScalar()), CultureInfo.InvariantCulture);
        Assert.Equal(TimeSpan.Zero, admittedAt.Offset);

        var now = admittedAt;
        var eventsPath = Path.Combine(_root.FullName, "conduct-events.jsonl");
        var items = CollaborationItemStore.ForDirectory(_root.FullName);
        var monitor = new CapabilityHealthMonitor([bar], () => items, new ConductEventLogWriter(eventsPath),
            () => now, failure => throw new InvalidOperationException(failure));

        now += bar.EvaluationInterval;
        Assert.Equal(1, monitor.Evaluate());
        now += bar.EvaluationInterval;
        Assert.Equal(0, monitor.Evaluate());
        var raised = Assert.Single(await items.ListAsync());
        Assert.Equal(CollaborationItemType.Decision, raised.Type);
        Assert.Equal(CollaborationItemStatus.Raised, raised.Status);
        Assert.Equal("capability-health:judge-panel", raised.CorrelationKey);
        Assert.StartsWith("CAPABILITY_DEGRADED capability=judge-panel ", Assert.Single(ReadEvents(eventsPath)).Detail);

        var claim = Assert.IsType<PanelCase>(store.ClaimNext(now));
        var first = ValidResult("first", "codex-cli");
        var second = ValidResult("second", "claude-cli");
        foreach (var result in new[] { first, second })
        {
            Assert.True(store.ReserveCall(claim, result.Judge, workerProfileName: result.WorkerProfileName));
            store.RecordResult(claim, result);
        }
        store.Complete(claim, PanelCaseTerminal.Completed, PanelJudgmentCompleteness.Evaluate([first, second]).Reason,
            now.ToOffset(TimeSpan.FromHours(-5)));
        command.CommandText = "SELECT completed_at FROM panel_cases WHERE case_id = $id";
        Assert.Equal(Timestamp(now), Assert.IsType<string>(command.ExecuteScalar()));
        now += bar.EvaluationInterval;

        Assert.Equal(1, monitor.Evaluate());
        now += bar.EvaluationInterval;
        Assert.Equal(0, monitor.Evaluate());
        var resolved = Assert.Single(await items.ListAsync());
        Assert.Equal(raised.Id, resolved.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Collection(ReadEvents(eventsPath),
            degraded => Assert.StartsWith("CAPABILITY_DEGRADED capability=judge-panel ", degraded.Detail),
            restored => Assert.StartsWith("CAPABILITY_RESTORED capability=judge-panel ", restored.Detail));
    }

    private CapabilityBarResult Evaluate() => JudgePanelDeliveryBar.Create(Workspace).Evaluate(Now);

    private void SeedSuspension(string judge, DateTimeOffset? at)
    {
        using var connection = OpenStore();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO panel_judge_health(judge, consecutive_failures, state, suspended_at)
            VALUES ($judge, 2, 'suspended', $at)
            """;
        command.Parameters.AddWithValue("$judge", judge);
        command.Parameters.AddWithValue("$at", (object?)Timestamp(at) ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void SeedCase(string id, DateTimeOffset? admittedAt, DateTimeOffset? completedAt = null,
        string? terminal = null, string? secondProvider = null)
    {
        using var connection = OpenStore();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO panel_cases(case_id, goal_id, candidate_sha, base_sha, criteria_version, trigger_id,
                key_json, packet_hash, admitted, status, terminal, admitted_at, completed_at)
            VALUES ($id, 'goal', 'candidate', 'base', 'criteria', $id, '{}', 'hash', 1, $status, $terminal, $admitted, $completed)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$status", terminal is null ? "pending" : "terminal");
        command.Parameters.AddWithValue("$terminal", (object?)terminal ?? DBNull.Value);
        command.Parameters.AddWithValue("$admitted", (object?)Timestamp(admittedAt) ?? DBNull.Value);
        command.Parameters.AddWithValue("$completed", (object?)Timestamp(completedAt) ?? DBNull.Value);
        command.ExecuteNonQuery();

        if (terminal is not null)
            SeedCall(connection, id, ValidResult("first", "codex-cli"));
        if (secondProvider is not null)
            SeedCall(connection, id, ValidResult("second", secondProvider));
    }

    private static void SeedCall(SqliteConnection connection, string id, PanelJudgeResult result)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO panel_calls(case_id, judge, launched, outcome, result_json)
            VALUES ($id, $judge, 1, 'valid', $result)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$judge", result.Judge);
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(result));
        command.ExecuteNonQuery();
    }

    private static PanelJudgeResult ValidResult(string judge, string profile) =>
        new(judge, PanelJudgeOutcome.Valid, 0, "", "", WorkerProfileName: profile);

    private static string? Timestamp(DateTimeOffset? at) => at?.ToString("O", CultureInfo.InvariantCulture);

    private static IEnumerable<ConductEventRecord> ReadEvents(string path) =>
        File.ReadLines(path).Select(line => JsonSerializer.Deserialize<ConductEventRecord>(
            line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);

    private SqliteConnection OpenStore(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = StorePath, Mode = mode, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
