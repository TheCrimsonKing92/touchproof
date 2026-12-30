using Mcg.AgentOrchestrator.Core;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class SelectedGoalSummaryReader(GoalTaskHistoryStore history, Action<GoalSnapshotReadObservation>? readObserver)
{
    internal bool RequiresFullLoad { get; private set; }

    internal async Task<GoalSnapshot> HydrateAsync(SqliteConnection connection, GoalSnapshot snapshot,
        GoalTaskHistoryStore.DocumentMarkers markers, CancellationToken token)
    {
        if (snapshot.IsMetadataOnly)
        {
            var (json, utf8Bytes) = await GoalSnapshotArchive.ReadDocumentAsync(connection, snapshot.Id, token);
            if (json is null) return snapshot;

            readObserver?.Invoke(new("archive-attempt", snapshot.Id, json.Length));
            markers = new GoalTaskHistoryStore.DocumentMarkers();
            snapshot = history.DecodeDocument(json, markers, utf8Bytes)
                ?? throw new InvalidDataException($"Invalid archive for goal '{snapshot.Id}': deserialized goal snapshot was null.");
            readObserver?.Invoke(new("archive-deserialized", snapshot.Id, json.Length));
        }

        // Kernel restoration consults the timeline to repair orphaned live waits.
        if (snapshot.Status is not (GoalStatus.Parked or GoalStatus.Completed or GoalStatus.Failed or
            GoalStatus.Cancelled or GoalStatus.Superseded) &&
            snapshot.Tasks?.Any(task => task?.Status == WorkTaskStatus.WaitingForHuman) == true)
        {
            RequiresFullLoad = true;
            return snapshot;
        }

        // Keep the task markers from the same document, including archived histories.
        markers.Timeline = default;
        readObserver?.Invoke(new("summary-task-history-hydrate", snapshot.Id));
        var hydrated = (await history.HydrateDecodedAsync(connection, snapshot, markers,
            hotDocumentWasStub: false, token, readObserver))!;
        return hydrated.Timeline is null ? hydrated with { Timeline = [] } : hydrated;
    }
}
