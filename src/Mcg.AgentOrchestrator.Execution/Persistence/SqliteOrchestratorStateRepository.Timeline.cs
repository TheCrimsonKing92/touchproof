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
        IReadOnlyList<ProgressEventSnapshot> additions, Action? acknowledge, CancellationToken token,
        IReadOnlyList<OrchestratorStateOutboxMessage>? outboxMessages, string? deliveryId)
    {
        // Lifecycle commands already commit one retryable delivery per closure entry.
        // Consume occurrences individually so an equal, unrelated append is still published.
        if (outboxMessages is { Count: > 0 })
        {
            var remaining = additions.ToList();
            foreach (var delivery in outboxMessages)
            {
                if (delivery.TimelineEntry is not { } entry) continue;
                var index = remaining.FindIndex(candidate => candidate.GoalId == entry.GoalId.Value &&
                    candidate.TaskId == entry.TaskId?.Value && candidate.Kind == entry.Kind &&
                    candidate.OccurredAt == entry.OccurredAt && candidate.Message == entry.Message);
                if (index < 0)
                    throw new InvalidOperationException("Lifecycle delivery has no matching timeline addition.");
                remaining.RemoveAt(index);
            }
            additions = remaining;
        }
        if (additions.Count == 0 && acknowledge is null) return;
        var batch = TimelineAcknowledgements.GetOrCreateValue(connection);
        if (acknowledge is not null) batch.Add(acknowledge);
        if (additions.Count == 0) return;
        var message = new OrchestratorStateOutboxMessage(deliveryId ?? Guid.NewGuid().ToString("N"), TimelineDeliveryKind,
            JsonSerializer.Serialize(additions, SerializerOptions), DateTimeOffset.UtcNow);
        await InsertOutboxMessageAsync(connection, message, token);
    }

    // The outbox is the durable goal-events copy. JSONL is its replayable projection.
    // A delivery fault after COMMIT must never be reported as a rejected save.
    public Action<GoalLifecycleCommit>? TimelineCommitted { get; init; }

    private async Task CommitTimelineAsync(SqliteConnection connection, CancellationToken token,
        bool deferProjection = false, Action<string, Exception>? deliveryFailed = null)
    {
        await RunNonQueryAsync(connection, "COMMIT", token);
        if (TimelineAcknowledgements.TryGetValue(connection, out var batch))
        {
            TimelineAcknowledgements.Remove(connection);
            foreach (var acknowledge in batch) acknowledge();
        }

        if (deferProjection) return;

        try
        {
            DrainTimeline(connection, deliveryFailed: deliveryFailed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            Console.Error.WriteLine($"Goal timeline delivery pending for {connection.DataSource}: {ex.Message}");
        }
    }

    private void DrainTimeline(SqliteConnection connection, string? deliveryId = null,
        Action<string, Exception>? deliveryFailed = null)
    {
        var directory = GoalEventFilePaths.EventsDirectory(Path.GetDirectoryName(Path.GetFullPath(connection.DataSource))!);
        using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = "SELECT id, payload_json FROM state_outbox WHERE kind = $kind ORDER BY rowid";
        if (deliveryId is not null)
        {
            command.CommandText = "SELECT id, payload_json FROM state_outbox WHERE kind = $kind AND id = $id";
            command.Parameters.AddWithValue("$id", deliveryId);
        }
        command.Parameters.AddWithValue("$kind", TimelineDeliveryKind);
        var messages = new List<(string Id, string Json)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) messages.Add((reader.GetString(0), reader.GetString(1)));

        foreach (var (id, json) in messages)
        {
            var entries = JsonSerializer.Deserialize<ProgressEventSnapshot[]>(json, SerializerOptions)!;
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                try
                {
                    GoalEventsJournal.Deliver(directory, Goal.RestoreProgressEvent(entry), $"{id}/{index}", TimelineCommitted);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    deliveryFailed?.Invoke(entry.GoalId, ex);
                    throw;
                }
            }

            using var remove = connection.CreateCommand();
            remove.CommandTimeout = 1;
            remove.CommandText = "DELETE FROM state_outbox WHERE id = $id AND kind = $kind";
            remove.Parameters.AddWithValue("$id", id);
            remove.Parameters.AddWithValue("$kind", TimelineDeliveryKind);
            remove.ExecuteNonQuery();
        }
    }
}
