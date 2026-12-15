using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class CapabilityHealthMonitor
{
    internal const string StepName = "capability-health";
    internal const string EventKind = StepName;
    internal const string DegradedEvent = "CAPABILITY_DEGRADED";
    internal const string RestoredEvent = "CAPABILITY_RESTORED";
    private const string KeyPrefix = "capability-health:";
    private const int UnevaluableThreshold = 3;

    private readonly BarSchedule[] _schedule;
    private readonly Func<CollaborationItemStore> _openItems;
    private readonly ConductEventLogWriter _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<string> _progress;
    private CollaborationItemStore? _items;

    internal CapabilityHealthMonitor(IReadOnlyList<CapabilityBar> bars, Func<CollaborationItemStore> openItems,
        ConductEventLogWriter events, Func<DateTimeOffset> clock, Action<string> progress)
    {
        var now = clock();
        _schedule = bars.Select(bar => new BarSchedule(bar, now + bar.EvaluationInterval)).ToArray();
        _openItems = openItems;
        _events = events;
        _clock = clock;
        _progress = progress;
    }

    internal static CapabilityHealthMonitor ForWorkspace(
        OrchestratorWorkspace workspace, ConductEventLogWriter events, Action<string> progress) =>
        new(CapabilityBars.Declare(workspace, progress),
            () => CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
            events, static () => DateTimeOffset.UtcNow, progress);

    internal int Evaluate()
    {
        var now = _clock();
        var changes = 0;
        foreach (var schedule in _schedule)
        {
            if (now < schedule.NextDue)
                continue;

            schedule.NextDue = now + schedule.Bar.EvaluationInterval;
            var result = EvaluateBar(schedule.Bar, now);
            schedule.ConsecutiveUnevaluable = result.State == CapabilityBarState.Unevaluable
                ? Math.Min(schedule.ConsecutiveUnevaluable + 1, UnevaluableThreshold)
                : 0;
            try
            {
                // Publish the previous transition before applying another change to this item.
                if (!TryAppendTransition(schedule))
                    continue;
                if (result.State == CapabilityBarState.Unevaluable && schedule.ConsecutiveUnevaluable < UnevaluableThreshold)
                    continue;
                if (Apply(schedule, result, now))
                {
                    changes++;
                    TryAppendTransition(schedule);
                }
            }
            catch (Exception exception)
            {
                _progress($"CAPABILITY_HEALTH_TRANSITION_FAILED capability={schedule.Bar.Capability} reason={Describe(exception)}");
            }
        }
        return changes;
    }

    private bool Apply(BarSchedule schedule, CapabilityBarResult result, DateTimeOffset now)
    {
        var degraded = result.State != CapabilityBarState.Clear;
        if (schedule.HasOpenItem == degraded)
            return false;

        var bar = schedule.Bar;
        var key = KeyPrefix + bar.Capability;
        var items = _items ??= _openItems();
        schedule.HasOpenItem ??= HasOpenItem(items, key);
        if (schedule.HasOpenItem == degraded)
            return false;

        var evidence = result.State == CapabilityBarState.Unevaluable ? $"unevaluable: {result.Evidence}" : result.Evidence;
        if (degraded)
        {
            items.RaiseAsync(CollaborationItemType.Decision, goalId: null, $"Capability degraded: {bar.Capability}",
                $"Delivered value: {bar.DeliveredValue}\nEvidence: {evidence}\nNext: investigate the delivery or its evidence source.",
                key).GetAwaiter().GetResult();
        }
        else
        {
            var resolved = items.TryResolveAsync(key, "capability restored").GetAwaiter().GetResult();
            if (!resolved)
            {
                schedule.HasOpenItem = false;
                return false;
            }
        }

        schedule.HasOpenItem = degraded;
        var transition = degraded ? DegradedEvent : RestoredEvent;
        schedule.PendingTransition = new(new($"{KeyPrefix}{Guid.NewGuid():N}"),
            $"{transition} capability={bar.Capability} evidence={evidence}", now);
        return true;
    }

    private static bool HasOpenItem(CollaborationItemStore items, string key)
    {
        using var connection = items.OpenConnection();
        using var command = connection.CreateCommand();
        // The store only inserts a new row once the preceding item is terminal.
        // The correlation index locates the newest row without reading older episodes.
        command.CommandText = """
            SELECT status FROM collaboration_items
            WHERE correlation_key = $key ORDER BY rowid DESC LIMIT 1
            """;
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() is string status &&
            !CollaborationItemLifecycle.IsTerminal(Enum.Parse<CollaborationItemStatus>(status));
    }

    private bool TryAppendTransition(BarSchedule schedule)
    {
        if (schedule.PendingTransition is not { } transition)
            return true;

        // A failed append may already be staged or drained by another writer.
        if (_events.AppendTrackedRequired(transition.Delivery, EventKind, transition.Detail, transition.Timestamp))
        {
            schedule.PendingTransition = null;
            return true;
        }

        _progress($"CAPABILITY_HEALTH_EVENT_WRITE_FAILED {transition.Detail}");
        return false;
    }

    private static CapabilityBarResult EvaluateBar(CapabilityBar bar, DateTimeOffset now)
    {
        try { return bar.Evaluate(now); }
        catch (Exception exception) { return CapabilityBarResult.Unevaluable(Describe(exception)); }
    }

    private static string Describe(Exception exception) =>
        OneLineText.Flatten($"{exception.GetType().Name}: {exception.Message}");

    private sealed class BarSchedule(CapabilityBar bar, DateTimeOffset nextDue)
    {
        internal CapabilityBar Bar { get; } = bar;
        internal DateTimeOffset NextDue { get; set; } = nextDue;
        internal int ConsecutiveUnevaluable { get; set; }
        internal bool? HasOpenItem { get; set; }
        internal PendingTransition? PendingTransition { get; set; }
    }

    private sealed record PendingTransition(
        ConductEventLogWriter.TrackedRequiredEvent Delivery, string Detail, DateTimeOffset Timestamp);
}
