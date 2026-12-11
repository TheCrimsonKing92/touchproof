using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class TerminalGoalAttentionReconciliationTests : IDisposable
{
    private readonly string _directory = SharedTestSupport.CreateTempDirectory();

    [Fact]
    public async Task StartupResolvesOnlyTerminalGoalsAndRecordsOneCountPerRun()
    {
        var dbPath = Path.Combine(_directory, "state.db");
        StateDbMigrations.EnsureUpToDate(dbPath);
        var repository = new SqliteOrchestratorStateRepository(dbPath);
        var kernel = new AgentOrchestratorKernel();
        var completed = kernel.CreateGoal("Completed goal");
        var cancelled = kernel.CreateGoal("Cancelled goal");
        var active = kernel.CreateGoal("Active goal", [new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]);
        var failed = kernel.CreateGoal("Failed goal");
        kernel.ActivateGoal(active.Id, AgentCatalog.Default().Agents);
        var statuses = new Dictionary<string, GoalStatus>
        {
            [completed.Id.Value] = GoalStatus.Completed,
            [cancelled.Id.Value] = GoalStatus.Cancelled,
            [failed.Id.Value] = GoalStatus.Failed
        };
        await repository.SaveGoalSnapshotsAsync(kernel.ExportSnapshot().Goals.Select(goal =>
            statuses.TryGetValue(goal.Id, out var status) ? goal with { Status = status } : goal).ToArray());

        var store = CollaborationItemStore.ForDirectory(_directory);
        var orphan = GoalId.New();
        await using (var connection = store.OpenConnection())
        {
            // These rows model legacy writes made before terminal-goal guards existed.
            foreach (var goal in new[] { completed.Id, cancelled.Id, active.Id, failed.Id, orphan })
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO collaboration_items (id, type, goal_id, status, subject, body, raised_at)
                    VALUES ($id, 'Notice', $id, 'Delivered', 'Legacy notice', 'Details', $raised)
                    """;
                insert.Parameters.AddWithValue("$id", goal.Value);
                insert.Parameters.AddWithValue("$raised", DateTimeOffset.UtcNow.ToString("O"));
                await insert.ExecuteNonQueryAsync();
            }
        }

        var log = Path.Combine(_directory, "conduct-events.jsonl");
        var events = new ConductEventLogWriter(log);
        Assert.Equal(2, TerminalGoalAttentionReconciliation.Run(repository, _directory, events));
        AssertEvent(Assert.Single(File.ReadLines(log)), "resolved=2");
        foreach (var goal in new[] { completed.Id, cancelled.Id })
        {
            var item = Assert.Single(await store.ListAsync(goal.Value));
            Assert.Equal(CollaborationItemStatus.Resolved, item.Status);
            Assert.Contains(statuses[goal.Value].ToString(), item.Resolution);
        }
        foreach (var goal in new[] { active.Id, failed.Id, orphan })
            Assert.Equal(CollaborationItemStatus.Delivered, Assert.Single(await store.ListAsync(goal.Value)).Status);

        Assert.Equal(0, TerminalGoalAttentionReconciliation.Run(repository, _directory, events));
        Assert.Collection(File.ReadLines(log), line => AssertEvent(line, "resolved=2"), line => AssertEvent(line, "resolved=0"));
    }

    private static void AssertEvent(string line, string detail)
    {
        using var document = JsonDocument.Parse(line);
        Assert.Equal(TerminalGoalAttentionReconciliation.EventKind, document.RootElement.GetProperty("eventKind").GetString());
        Assert.Equal(detail, document.RootElement.GetProperty("detail").GetString());
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_directory);
}
