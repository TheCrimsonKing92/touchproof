using System.Runtime.CompilerServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    private const string TimelineDeliveryKind = "goal-timeline-save";
    private static readonly ConditionalWeakTable<SqliteConnection, List<Action>> TimelineAcknowledgements = new();

    private static async Task QueueTimelineAsync(SqliteConnection connection,
        IReadOnlyList<ProgressEventSnapshot> additions, Action? acknowledge, CancellationToken token)
    {
        if (additions.Count == 0 && acknowledge is null) return;
        var batch = TimelineAcknowledgements.GetOrCreateValue(connection);
        if (acknowledge is not null) batch.Add(acknowledge);
        if (additions.Count == 0) return;
        var message = new OrchestratorStateOutboxMessage(Guid.NewGuid().ToString("N"), TimelineDeliveryKind,
            JsonSerializer.Serialize(additions, SerializerOptions), DateTimeOffset.UtcNow);
        await InsertOutboxMessageAsync(connection, message, token);
    }

    // The outbox is the durable goal-events copy. JSONL is its replayable projection.
    // A delivery fault after COMMIT must never be reported as a rejected save.
    private static async Task CommitTimelineAsync(SqliteConnection connection, CancellationToken token)
    {
        await RunNonQueryAsync(connection, "COMMIT", token);
        if (TimelineAcknowledgements.TryGetValue(connection, out var batch))
        {
            TimelineAcknowledgements.Remove(connection);
            foreach (var acknowledge in batch) acknowledge();
        }

        try
        {
            DrainTimeline(connection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            Console.Error.WriteLine($"Goal timeline delivery pending for {connection.DataSource}: {ex.Message}");
        }
    }

    private static void DrainTimeline(SqliteConnection connection)
    {
        var directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(connection.DataSource))!, "goal-events");
        using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = "SELECT id, payload_json FROM state_outbox WHERE kind = $kind ORDER BY rowid";
        command.Parameters.AddWithValue("$kind", TimelineDeliveryKind);
        var messages = new List<(string Id, string Json)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) messages.Add((reader.GetString(0), reader.GetString(1)));

        foreach (var (id, json) in messages)
        {
            var entries = JsonSerializer.Deserialize<ProgressEventSnapshot[]>(json, SerializerOptions)!;
            for (var index = 0; index < entries.Length; index++)
                GoalEventsJournal.Deliver(directory, Goal.RestoreProgressEvent(entries[index]), $"{id}/{index}");

            using var remove = connection.CreateCommand();
            remove.CommandTimeout = 1;
            remove.CommandText = "DELETE FROM state_outbox WHERE id = $id AND kind = $kind";
            remove.Parameters.AddWithValue("$id", id);
            remove.Parameters.AddWithValue("$kind", TimelineDeliveryKind);
            remove.ExecuteNonQuery();
        }
    }
}
