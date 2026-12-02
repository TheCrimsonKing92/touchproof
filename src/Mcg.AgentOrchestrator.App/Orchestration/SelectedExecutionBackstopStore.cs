using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Backstop snapshots and records are append-only. Maintenance only prunes
// conductor.tick and goal.operation, so coverage and unresolved misses survive maintenance.
internal sealed class SelectedExecutionBackstopStore(SqliteRunEventStore events)
{
    internal const string EventType = "acceptance.selected-execution-backstop";
    internal const string RecordEventType = "acceptance.selected-execution-backstop.record";
    internal const string UnreadableStateMessage = "Backstop state is unreadable.";
    private const int RecordPageSize = 5000;
    private readonly SemaphoreSlim _projection = new(1, 1);
    private long _snapshotSequence;
    private long _afterSequence;
    private int _landingRecordsSinceSnapshot;
    private SelectedExecutionBackstopState? _latest;

    internal async Task<SelectedExecutionBackstopState?> ReadAsync()
    {
        await _projection.WaitAsync().ConfigureAwait(false);
        try { return await ReadProjectionAsync().ConfigureAwait(false); }
        finally { _projection.Release(); }
    }

    private async Task<SelectedExecutionBackstopState?> ReadProjectionAsync()
    {
        var state = _latest;
        var snapshotSequence = _snapshotSequence;
        var afterSequence = _afterSequence;
        var landingCount = _landingRecordsSinceSnapshot;

        var newest = await events.ReadLatestAsync(EventType, afterSequence: snapshotSequence).ConfigureAwait(false);
        if (newest is not null)
        {
            state = ReadPayload<SelectedExecutionBackstopState>(newest);
            snapshotSequence = afterSequence = newest.Sequence;
            landingCount = 0;
        }

        IReadOnlyList<RunEventRecord> page;
        do
        {
            page = await events.ReadByTypeSinceAsync(RecordEventType, afterSequence: afterSequence, maxCount: RecordPageSize)
                .ConfigureAwait(false);
            foreach (var row in page)
            {
                var record = ReadPayload<SelectedExecutionBackstopRecord>(row);
                state = SelectedExecutionBackstopRecordFold.Apply(state ?? new(string.Empty), record);
                if (record.Kind == SelectedExecutionBackstopRecord.LandingKind)
                    landingCount++;
                afterSequence = row.Sequence;
            }
        } while (page.Count == RecordPageSize);

        // Publish the projection only after all rows have been decoded and folded.
        _latest = state;
        _snapshotSequence = snapshotSequence;
        _afterSequence = afterSequence;
        _landingRecordsSinceSnapshot = landingCount;
        return state;
    }

    private static T ReadPayload<T>(RunEventRecord row) where T : class
    {
        try
        {
            return (row.PayloadJson is { } payload ? JsonSerializer.Deserialize<T>(payload) : null)
                ?? throw new InvalidDataException(UnreadableStateMessage);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(UnreadableStateMessage, ex);
        }
    }

    internal async Task<bool> HasLandingAsync(string goalId, string commit) =>
        await events.ReadByEventIdAsync(LandingId(goalId, commit)).ConfigureAwait(false) is not null;

    internal static string LandingId(string goalId, string commit) => $"selected-execution-backstop:landing:{goalId}:{commit}";

    internal async Task AppendLandingAsync(string previousMain, SelectedExecutionBackstopLanding landing, DateTimeOffset recordedAt)
    {
        await _projection.WaitAsync().ConfigureAwait(false);
        try
        {
            // The coordinator serializes transitions and reads the projection before assigning an ordinal.
            if (_latest is null)
                await CheckpointAsync("range-start", new(previousMain), recordedAt).ConfigureAwait(false);

            await AppendRecordAsync(landing.RecordUnreadable ? "landing-record-unreadable" : "landing",
                new(SelectedExecutionBackstopRecord.LandingKind, landing, recordedAt), recordedAt,
                LandingId(landing.GoalId, landing.Commit)).ConfigureAwait(false);

            // Count from the durable tail so a restart or interrupted checkpoint can still compact it.
            if (_landingRecordsSinceSnapshot + 1 >= SelectedExecutionBackstopRecordFold.MaxRetainedLandings)
            {
                var state = await ReadProjectionAsync().ConfigureAwait(false)
                    ?? throw new InvalidDataException(UnreadableStateMessage);
                if (_landingRecordsSinceSnapshot >= SelectedExecutionBackstopRecordFold.MaxRetainedLandings)
                    await CheckpointAsync("compacted", state, recordedAt).ConfigureAwait(false);
            }
        }
        finally { _projection.Release(); }
    }

    internal Task AppendTransitionAsync(string operation, SelectedExecutionBackstopRecord record, DateTimeOffset now) =>
        AppendRecordAsync(operation, record, now);

    private Task<RunEventRecord> AppendRecordAsync(string operation, SelectedExecutionBackstopRecord record,
        DateTimeOffset now, string? eventId = null) =>
        events.AppendAsync(new(RecordEventType, null, operation, operation, null,
            JsonSerializer.Serialize(record), now, eventId));

    internal Task WriteAsync(string operation, SelectedExecutionBackstopState state, DateTimeOffset now, string? eventId = null) =>
        AppendSnapshotAsync(operation, state, now, eventId);

    private Task<RunEventRecord> AppendSnapshotAsync(string operation, SelectedExecutionBackstopState state,
        DateTimeOffset now, string? eventId = null) =>
        events.AppendAsync(new(EventType, null, operation, operation, null, JsonSerializer.Serialize(state), now, eventId));

    private async Task CheckpointAsync(string operation, SelectedExecutionBackstopState state, DateTimeOffset now)
    {
        var snapshot = await AppendSnapshotAsync(operation, state, now).ConfigureAwait(false);
        _latest = state;
        _snapshotSequence = _afterSequence = snapshot.Sequence;
        _landingRecordsSinceSnapshot = 0;
    }
}
