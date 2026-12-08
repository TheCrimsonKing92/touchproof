using System.Globalization;
using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerEventFields;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// A status with an opening time is draining. A status without one is restarting.
internal sealed record OwnerRestartState(DateTimeOffset? OpenedAt, string? GoalId = null,
    int? Workers = null, int? Gates = null);

internal sealed class OwnerRestartWindow
{
    private readonly Dictionary<int, Drain> _samples;

    private OwnerRestartWindow(Dictionary<int, Drain> samples, OwnerRestartState? current)
    {
        _samples = samples;
        Current = current;
    }

    internal OwnerRestartState? Current { get; }
    internal Drain? At(int index) => _samples.GetValueOrDefault(index);

    internal static OwnerRestartWindow Read(IReadOnlyList<OwnerConductEvent> ordered)
    {
        var open = new Dictionary<string, Drain>(StringComparer.OrdinalIgnoreCase);
        var restarting = false;
        for (var index = 0; index < ordered.Count; index++)
        {
            var item = ordered[index];
            var head = Head(item);
            if (item.EventKind == "loop-ready" && head == "LOOP_READY")
            {
                restarting = false;
                open.Clear();
            }
            var handoff = item.EventKind == "loop-stop" && Field(item, "reason") == "self-relaunch-handoff";
            if (handoff)
            {
                restarting = true;
                open.Clear();
            }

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
        var current = restarting ? new OwnerRestartState(null) : latest is null ? null :
            new(latest.Scheduled.Timestamp, latest.Scheduled.GoalId, latest.Workers, latest.Gates);
        return new(open.Values.Where(window => window.Samples.Count > 0).ToDictionary(window => window.LatestIndex), current);
    }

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
