using System.Text.Json;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Snapshots are append-only in the canonical run-event store. Maintenance only prunes
// conductor.tick and goal.operation, so coverage and unresolved misses survive maintenance.
internal sealed class SelectedExecutionBackstopStore(SqliteRunEventStore events)
{
    internal const string EventType = "acceptance.selected-execution-backstop";
    private const string UnreadableStateMessage = "Backstop state is unreadable.";
    private readonly SemaphoreSlim _projection = new(1, 1);
    private long _afterSequence;
    private SelectedExecutionBackstopState? _latest;
    internal async Task<SelectedExecutionBackstopState?> ReadAsync()
    {
        await _projection.WaitAsync().ConfigureAwait(false);
        try
        {
            var newest = await events.ReadLatestAsync(EventType).ConfigureAwait(false);
            if (newest is null || newest.Sequence <= _afterSequence)
                return _latest;

            try
            {
                _latest = (newest.PayloadJson is { } payload
                    ? JsonSerializer.Deserialize<SelectedExecutionBackstopState>(payload)
                    : null) ?? throw new InvalidDataException(UnreadableStateMessage);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(UnreadableStateMessage, ex);
            }

            _afterSequence = newest.Sequence;
            return _latest;
        }
        finally { _projection.Release(); }
    }

    internal async Task<bool> HasLandingAsync(string goalId, string commit) =>
        await events.ReadByEventIdAsync(LandingId(goalId, commit)).ConfigureAwait(false) is not null;

    internal static string LandingId(string goalId, string commit) => $"selected-execution-backstop:landing:{goalId}:{commit}";

    internal async Task WriteAsync(string operation, SelectedExecutionBackstopState state, DateTimeOffset now, string? eventId = null)
    {
        await events.AppendAsync(new(EventType, null, operation, operation, null,
            JsonSerializer.Serialize(state), now, eventId)).ConfigureAwait(false);
    }
}
