using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Infrastructure;

/// <summary>Advisory offsets in seconds from the lane-wait clock origin for one attempt.</summary>
public sealed record AcceptanceFailureTimeline(
    string AttemptId, string ClockDomain, string? ConfirmingLane, double? CancellationSeconds,
    double? LastChildExitSeconds, IReadOnlyList<AcceptanceFailureTimelineLane> Lanes);

// A rerun may already have confirmed the first failure visible at the batch result boundary.
public sealed record AcceptanceFailureTimelineLane(
    string Lane, string Route, double? ReadySeconds = null, double? StartedSeconds = null,
    double? FirstRedSeconds = null, double? ConfirmedSeconds = null, double? ExitSeconds = null);

internal sealed class AcceptanceFailureTimelineRecorder(
    string attemptId, string clockDomain, object sync, Func<double?> now, Action? faultForTests)
{
    private readonly Dictionary<(string Lane, string Route), AcceptanceFailureTimelineLane> _lanes = [];
    private double? _cancellation;
    private string? _confirmingLane;

    internal void Ready(string lane, string route, double? offset)
    {
        if (offset is not null)
            RecordLane(lane, route, static (entry, time) => entry with { ReadySeconds = entry.ReadySeconds ?? time }, offset);
    }

    internal void Started(string lane, string route, double? offset)
    {
        if (offset is not null)
            RecordLane(lane, route, static (entry, time) => entry with { StartedSeconds = entry.StartedSeconds ?? time }, offset);
    }

    internal void Result(string lane, string route, bool failed)
    {
        if (failed)
            RecordLane(lane, route, static (entry, time) => entry with { FirstRedSeconds = entry.FirstRedSeconds ?? time });
    }

    internal void ObserveConfirmation(string lane, bool confirmed)
    {
        if (confirmed)
            RecordLane(lane, "local", static (entry, time) => entry with { ConfirmedSeconds = entry.ConfirmedSeconds ?? time });
    }

    internal void Exited(string lane, string route) =>
        RecordLane(lane, route, static (entry, time) => entry.StartedSeconds is null
            ? entry : entry with { ExitSeconds = entry.ExitSeconds ?? time });

    internal static async Task<T> RecordSerialPartitionExitAfterAsync<T>(
        GoalAcceptanceVerifier.AcceptanceManifestCheck check, Task<T> execution,
        Func<AcceptanceFailureTimelineRecorder?> getTimeline)
    {
        try { return await execution.ConfigureAwait(false); }
        finally
        {
            // The serial lane task includes its reruns and cleanup.
            try
            {
                if (AcceptanceLaneMembership.TryGetPartitionId(check, out _, out _))
                    getTimeline()?.Exited(check.Name, "local");
            }
            catch (Exception) { /* Advisory timeline event. */ }
        }
    }

    internal void Cancelled(string confirmingLane)
    {
        try
        {
            lock (sync)
            {
                faultForTests?.Invoke();
                if (_cancellation is null && now() is { } offset)
                {
                    _cancellation = offset;
                    _confirmingLane = confirmingLane;
                }
            }
        }
        catch (Exception) { /* Advisory timeline event. */ }
    }

    internal AcceptanceFailureTimeline? Snapshot()
    {
        try
        {
            lock (sync)
            {
                faultForTests?.Invoke();
                var lanes = _lanes.Values.OrderBy(lane => lane.Lane, StringComparer.Ordinal)
                    .ThenBy(lane => lane.Route, StringComparer.Ordinal).ToArray();
                var started = lanes.Where(lane => lane.StartedSeconds is not null).ToArray();
                var lastExit = started.All(lane => lane.ExitSeconds is not null)
                    ? started.Max(lane => lane.ExitSeconds) : null;
                return new(attemptId, clockDomain, _confirmingLane, _cancellation, lastExit, lanes);
            }
        }
        catch (Exception) { return null; }
    }

    private void RecordLane(string lane, string route,
        Func<AcceptanceFailureTimelineLane, double, AcceptanceFailureTimelineLane> update, double? observed = null)
    {
        try
        {
            lock (sync)
            {
                faultForTests?.Invoke();
                if ((observed ?? now()) is not { } offset) return;
                var key = (lane, route);
                var entry = _lanes.GetValueOrDefault(key) ?? new(lane, route);
                _lanes[key] = update(entry, offset);
            }
        }
        catch (Exception) { /* Advisory timeline event. */ }
    }
}

/// <summary>Isolates the optional timeline from the enclosing attempt JSON.</summary>
public sealed class AcceptanceFailureTimelineJsonConverter : JsonConverter<AcceptanceFailureTimeline>
{
    public override AcceptanceFailureTimeline? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var timeline = document.RootElement.Deserialize<AcceptanceFailureTimeline>(options);
            return timeline is { AttemptId.Length: > 0, ClockDomain.Length: > 0, Lanes: not null } &&
                timeline.Lanes.All(lane => lane is { Lane.Length: > 0, Route.Length: > 0 }) ? timeline : null;
        }
        catch (JsonException) { return null; }
    }

    public override void Write(Utf8JsonWriter writer, AcceptanceFailureTimeline value, JsonSerializerOptions options)
    {
        JsonElement payload;
        try
        {
            // Materialize before touching the enclosing writer so a partial timeline cannot damage it.
            payload = JsonSerializer.SerializeToElement(value, options);
        }
        catch (Exception)
        {
            writer.WriteNullValue();
            return;
        }

        payload.WriteTo(writer);
    }
}
