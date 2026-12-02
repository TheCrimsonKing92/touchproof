using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: every filesystem/database identity is fixture-local.
internal sealed class SelectedExecutionBackstopFixture : IDisposable
{
    internal string Home { get; } = Path.Combine(Path.GetTempPath(), "mcg-backstop-tests", Guid.NewGuid().ToString("N"));
    internal string RunEventsPath => Path.Combine(Home, "run-events.db");
    internal SqliteRunEventStore Events { get; }
    internal SelectedExecutionBackstopStore Store { get; }
    internal CollaborationItemStore Items { get; }
    internal ConcurrentQueue<SelectedExecutionBackstopRequest> Calls { get; } = new();
    internal ConcurrentQueue<string> Lines { get; } = new();
    internal DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    internal SelectedExecutionBackstopCoordinator Coordinator { get; }

    internal SelectedExecutionBackstopFixture()
    {
        Directory.CreateDirectory(Home);
        Events = new(RunEventsPath);
        Store = new(Events);
        Items = CollaborationItemStore.ForDirectory(Home);
        Coordinator = CreateCoordinator();
    }

    internal SelectedExecutionBackstopStore CreateCountingStore(Action<RunEventRecord> recordMaterialized) =>
        new(new SqliteRunEventStore(RunEventsPath, ensureSchema: false) { RecordMaterialized = recordMaterialized });

    internal SelectedExecutionBackstopCoordinator CreateCoordinator(Action<string>? progress = null,
        SelectedExecutionBackstopStore? store = null) =>
        new(store ?? Store, Items, Home, () => Now, line => { Lines.Enqueue(line); progress?.Invoke(line); });

    internal Task<IReadOnlyList<RunEventRecord>> ReadSnapshotsAsync(long afterSequence = 0) =>
        Events.ReadByTypeSinceAsync(SelectedExecutionBackstopStore.EventType, afterSequence: afterSequence, maxCount: 5_000);

    internal Task<IReadOnlyList<RunEventRecord>> ReadRecordsAsync(long afterSequence = 0) =>
        Events.ReadByTypeSinceAsync(SelectedExecutionBackstopStore.RecordEventType, afterSequence: afterSequence, maxCount: 5_000);

    internal async Task<RunEventRecord[]> ReadBackstopRowsAsync(long afterSequence = 0) =>
        (await ReadSnapshotsAsync(afterSequence)).Concat(await ReadRecordsAsync(afterSequence))
            .OrderBy(row => row.Sequence).ToArray();

    internal async Task SeedHistoryAsync(int count)
    {
        await using var connection = new SqliteConnection($"Data Source={RunEventsPath};Mode=ReadWrite;Pooling=False;");
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO run_events (event_id, occurred_at, event_type, operation, status, payload_json)
            VALUES ($id, $at, $type, 'landing', 'landing', $payload)
            """;
        command.Parameters.AddWithValue("$at", Now.ToString("O"));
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

    internal static AcceptanceSelectedExecutionRecord Applied => AcceptanceSelectedExecutionFixture.Observe(
        AcceptanceSelectedExecutionFixture.Session(AcceptanceSelectedExecutionMode.Enforce)).SelectedExecution!;
    internal Task Land(string goal = "goal-1", string commit = "main-1", AcceptanceSelectedExecutionRecord? record = null) =>
        Coordinator.NoteLandingAsync(goal, commit, record ?? Applied, "main-0");
    internal Task Service() => Coordinator.ServiceAsync();
    internal Task<SelectedExecutionGateMissDetector.Detection> DetectMiss() =>
        new SelectedExecutionGateMissDetector(Coordinator).ObserveAsync("gate-goal",
            Arm(FindingEvidenceArm.Candidate), Arm(FindingEvidenceArm.Baseline));

    private static FindingEvidenceArmReceipt Arm(FindingEvidenceArm arm) =>
        new(arm, "gate-sha", FindingEvidenceArmDisposition.Red,
            Accepted: true, Passed: false, Summary: "synthetic gate failure",
            FailingTestIdentities: ["Candidate.X.Missed"], TestResultPaths: []);
    public void Dispose() => Directory.Delete(Home, recursive: true);
}
