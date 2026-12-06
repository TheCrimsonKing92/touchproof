using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairTickRevisionMemo
{
    private readonly object _lock = new();
    private Dictionary<GoalId, Lazy<GateReadyCandidateRevisionPair?>>? _entries;
    private int? _tick;

    internal Func<Goal, GateReadyCandidateRevisionPair?> WrapReader(Func<Goal, GateReadyCandidateRevisionPair?> read) =>
        goal => Read(goal.Id, () => read(goal));

    internal IDisposable ActivateForTick(TickTestImpactPlanMemo plan, Action<TickTestImpactPlanMemo?> setCurrent) =>
        TickTestImpactPlanMemo.ActivateForTick(plan, memo =>
        {
            setCurrent(memo);
            SetTickScopeActive(memo is not null);
        });

    internal void SetTickScopeActive(bool active)
    {
        lock (_lock)
        {
            _entries = active ? [] : null;
            _tick = null;
        }
    }

    internal void BeginTick(int tick)
    {
        lock (_lock)
        {
            // Admission and the goal walk both begin with the same tick number.
            if (_entries is null || _tick == tick)
                return;

            _entries.Clear();
            _tick = tick;
        }
    }

    internal GateReadyCandidateRevisionPair? Read(GoalId goal, Func<GateReadyCandidateRevisionPair?> read)
    {
        Lazy<GateReadyCandidateRevisionPair?>? entry = null;
        lock (_lock)
        {
            if (_entries is { } entries && !entries.TryGetValue(goal, out entry))
                entries[goal] = entry = new(read);
        }

        if (entry is null)
            return read();

        try
        {
            return entry.Value;
        }
        catch
        {
            lock (_lock)
            {
                // An in-flight read from an earlier tick cannot evict the current tick's entry.
                if (_entries?.TryGetValue(goal, out var current) == true && ReferenceEquals(current, entry))
                    _entries.Remove(goal);
            }
            throw;
        }
    }
}
