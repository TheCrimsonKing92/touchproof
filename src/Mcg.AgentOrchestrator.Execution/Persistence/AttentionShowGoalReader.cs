using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed partial class SqliteOrchestratorStateRepository
{
    private sealed class AttentionShowGoalReader(Action<GoalSnapshotReadObservation>? readObserver)
    {
        internal async Task<GoalSnapshot> HydrateAsync(SqliteConnection connection, GoalSnapshot snapshot,
            GoalTaskHistoryStore.DocumentMarkers markers, CancellationToken token)
        {
            var wasStub = snapshot.IsMetadataOnly;
            if (wasStub)
                snapshot = await ReadArchiveAsync(connection, snapshot, token);

            // Kernel restoration repairs orphaned task waits from the timeline and task histories.
            var hasLiveTaskWait = snapshot.Status is not (GoalStatus.Parked or GoalStatus.Completed or
                GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded) &&
                snapshot.Tasks?.Any(task => task?.Status == WorkTaskStatus.WaitingForHuman) == true;
            // Accepted feedback stays inline, but delivery classification needs the latest dispatch.
            if (snapshot.Status == GoalStatus.Parked || (!hasLiveTaskWait &&
                snapshot.Tasks?.Any(task => task is { AcceptedRetryFeedback: not null,
                    Status: not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled) }) != true))
            {
                // Snapshots with a table-backed timeline omit the inline property.
                return snapshot.Timeline is null ? snapshot with { Timeline = [] } : snapshot;
            }

            return (await HydrateTaskHistoryAsync(connection, snapshot, markers, wasStub, token, readObserver))!;
        }

        private async Task<GoalSnapshot> ReadArchiveAsync(SqliteConnection connection, GoalSnapshot stub,
            CancellationToken token)
        {
            var (json, utf8Bytes) = await GoalSnapshotArchive.ReadDocumentAsync(connection, stub.Id, token);
            if (json is null) return stub;

            readObserver?.Invoke(new("archive-attempt", stub.Id, json.Length));
            var snapshot = GoalSnapshotByteAccounting.Deserialize<GoalSnapshot>(json, SerializerOptions, utf8Bytes)
                ?? throw new InvalidDataException($"Invalid archive for goal '{stub.Id}': deserialized goal snapshot was null.");

            readObserver?.Invoke(new("archive-deserialized", stub.Id, json.Length));
            return snapshot;
        }
    }
}
