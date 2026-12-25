using System.Runtime.CompilerServices;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductRoutineRollup
{
    internal const string Event = "ROUTINE_ROLLUP";
    internal const string EventKind = "routine-rollup";

    private static readonly ConditionalWeakTable<ConductEventLogWriter, ConductRoutineRollup> RoutineRollups = new();

    internal static ConductRoutineRollup For(ConductEventLogWriter writer, TimeProvider? time) =>
        RoutineRollups.GetValue(writer, _ => new ConductRoutineRollup(time ?? TimeProvider.System));

    internal static void EmitDue(ConductEventLogWriter? writer, TimeProvider? time, List<string> accumulator)
    {
        if (writer is null)
            return;

        foreach (var summary in For(writer, time).DrainDue())
            ConductorBatchLoop.EmitProgress(summary, accumulator);
    }

    private sealed record Entry(int Count, string? State, string? Result);

    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly TimeSpan _window;
    private readonly SortedDictionary<long, Dictionary<string, Entry>> _windows = new();

    internal ConductRoutineRollup(TimeProvider time, TimeSpan? window = null)
    {
        _window = window ?? TimeSpan.FromMinutes(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_window, TimeSpan.Zero, nameof(window));
        _time = time;
        _start = time.GetTimestamp();
    }

    private long CurrentWindow => _time.GetElapsedTime(_start).Ticks / _window.Ticks;

    internal void Observe(string eventKind, string detail, GoalProgressEventFields? fields)
    {
        if (eventKind is not ("goal" or "goal-landing" or "goal-escalation")
            || string.IsNullOrWhiteSpace(fields?.GoalId)
            || ConductEventOperatorClassifier.Classify(eventKind, detail) is not null)
            return;

        lock (_windows)
        {
            var index = CurrentWindow;
            if (!_windows.TryGetValue(index, out var goals))
            {
                goals = new(StringComparer.Ordinal);
                _windows.Add(index, goals);
            }

            goals.TryGetValue(fields.GoalId, out var previous);
            goals[fields.GoalId] = new Entry((previous?.Count ?? 0) + 1, fields.State, fields.Result);
        }
    }

    internal IReadOnlyList<string> DrainDue()
    {
        lock (_windows)
        {
            var current = CurrentWindow;
            var lines = new List<string>();
            while (_windows.Count > 0)
            {
                var (index, goals) = _windows.First();
                if (index >= current)
                    break;

                lines.Add(FormatSummary(goals));
                _windows.Remove(index);
            }
            return lines;
        }
    }

    private string FormatSummary(Dictionary<string, Entry> goals)
    {
        // Lengthen the common display width only when short ids collide.
        var ids = goals.Keys.Order(StringComparer.Ordinal).ToArray();
        var width = 8;
        for (var i = 1; i < ids.Length; i++)
        {
            var limit = Math.Min(ids[i - 1].Length, ids[i].Length);
            while (width < limit && ids[i - 1].AsSpan(0, width).SequenceEqual(ids[i].AsSpan(0, width)))
                width++;
        }

        var entries = ids.Select(id =>
        {
            var entry = goals[id];
            var shortId = id[..Math.Min(width, id.Length)];
            return FormattableString.Invariant($"{SingleLine(shortId)}:{entry.Count}:{SingleLine(entry.State ?? "unknown")}");
        });
        return FormattableString.Invariant($"{Event} window_seconds={_window.TotalSeconds} goals={ids.Length} entries={string.Join(',', entries)}");
    }

    private static string SingleLine(string value) =>
        new(value.Select(c => char.IsWhiteSpace(c) || c is ',' or ':' or '=' ? '_' : c).ToArray());
}
