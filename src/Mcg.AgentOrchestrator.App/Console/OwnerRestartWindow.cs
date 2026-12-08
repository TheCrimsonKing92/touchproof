using System.Globalization;
using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerEventFields;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// A status with an opening time is draining. A status without one is restarting.
internal sealed record OwnerRestartState(DateTimeOffset? OpenedAt, string? GoalId = null,
    int? Workers = null, int? Gates = null);

internal sealed class OwnerRestartWindow
{
    private readonly Dictionary<OwnerConductEvent, Drain> _samples;

    private OwnerRestartWindow(Dictionary<OwnerConductEvent, Drain> samples, OwnerRestartState? current,
        IReadOnlyList<OwnerConductEvent> retainedEvents)
    {
        _samples = samples;
        Current = current;
        RetainedEvents = retainedEvents;
    }

    internal OwnerRestartState? Current { get; }
    internal IReadOnlyList<OwnerConductEvent> RetainedEvents { get; }
    internal Drain? At(OwnerConductEvent item) => _samples.GetValueOrDefault(item);

    internal static bool IsRelevant(OwnerConductEvent item) =>
        item.EventKind is "loop-relaunch" or "loop-relaunch-rollback" or "loop-handoff" || ResetsWindows(item);

    internal static bool ResetsWindows(OwnerConductEvent item) => IsReady(item) || IsHandoff(item);

    internal static OwnerRestartWindow Read(IReadOnlyList<OwnerConductEvent> ordered)
    {
        var open = new Dictionary<string, Drain>(StringComparer.OrdinalIgnoreCase);
        OwnerConductEvent? handoff = null;
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            if (IsReady(item))
            {
                handoff = null;
                open.Clear();
            }
            if (IsHandoff(item))
            {
                handoff = item;
                open.Clear();
            }

            var head = Head(item);
            var goal = item.GoalId ?? "";
            if (item.EventKind == "loop-relaunch" && head == "LOOP_RELAUNCH_SCHEDULED")
                open[goal] = new(item, index);
            else if (item.EventKind == "loop-relaunch" && head == "LOOP_RELAUNCH_DRAIN" &&
                open.TryGetValue(goal, out var window) && Count(item, "active", out var workers) &&
                Count(item, "liveGates", out var gates))
            {
                window.LatestIndex = index;
                window.Workers = workers;
                window.Gates = gates;
                window.Samples.Add(item);
            }

            var goalTerminal = item.EventKind is "loop-relaunch" or "loop-relaunch-rollback" &&
                head is "LOOP_RELAUNCH_REBUILD" or "LOOP_RELAUNCH_ROLLBACK";
            var conductorTerminal = item.EventKind == "loop-handoff" && head is
                "LOOP_HANDOFF" or "LOOP_HANDOFF_FAILED" or "ACTIVATION_ADOPTED" or "ACTIVATION_REVERTED" or "ACTIVATION_FAILED_BOTH";
            if (conductorTerminal && item.GoalId is null) open.Clear();
            else if (goalTerminal || conductorTerminal) open.Remove(goal);
        }

        var latest = open.Values.MaxBy(window => window.LatestIndex);
        var current = handoff is not null ? new OwnerRestartState(null) : latest is null ? null :
            new(latest.Scheduled.Timestamp, latest.Scheduled.GoalId, latest.Workers, latest.Gates);
        var retained = open.Values.SelectMany(window => window.Samples.Count == 0
            ? new[] { window.Scheduled } : [window.Scheduled, window.Samples[^1]]);
        return new(open.Values.Where(window => window.Samples.Count > 0).ToDictionary(window => window.Samples[^1]),
            current, (handoff is null ? retained : retained.Prepend(handoff)).ToArray());
    }

    private static bool IsReady(OwnerConductEvent item) => item.EventKind == "loop-ready" && Head(item) == "LOOP_READY";
    private static bool IsHandoff(OwnerConductEvent item) =>
        item.EventKind == "loop-stop" && Field(item, "reason") == "self-relaunch-handoff";

    private static bool Count(OwnerConductEvent item, string field, out int count) =>
        int.TryParse(Field(item, field), NumberStyles.None, CultureInfo.InvariantCulture, out count);

    internal sealed class Drain(OwnerConductEvent scheduled, int index)
    {
        internal OwnerConductEvent Scheduled { get; } = scheduled;
        internal List<OwnerConductEvent> Samples { get; } = [];
        internal int LatestIndex { get; set; } = index;
        internal int? Workers { get; set; }
        internal int? Gates { get; set; }
    }
}
