using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class SoloRepairRecheckScopeMemo
{
    private sealed record Entry(string Candidate, string Main, Lazy<SoloRepairRecheckScope> Scope);

    private readonly object _lock = new();
    private readonly Dictionary<GoalId, Entry> _entries = [];

    internal SoloRepairRecheckScope Read(GoalId goal, string candidate, string main, Func<SoloRepairRecheckScope> read)
    {
        Entry entry;
        lock (_lock)
        {
            if (_entries.TryGetValue(goal, out var cached) && cached.Candidate == candidate && cached.Main == main)
                entry = cached;
            else
                _entries[goal] = entry = new(candidate, main, new(read));
        }

        try
        {
            var scope = entry.Scope.Value;
            if (scope.Reason == SoloRepairRecheckScopeReader.CleanlinessPendingReason)
                RemoveIfCurrent();
            return scope;
        }
        catch
        {
            RemoveIfCurrent();
            throw;
        }

        void RemoveIfCurrent()
        {
            lock (_lock)
                if (_entries.TryGetValue(goal, out var current) && ReferenceEquals(current, entry))
                    _entries.Remove(goal);
        }
    }
}
