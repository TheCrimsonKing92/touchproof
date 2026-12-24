using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerEventFields;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// Retains source observations and immutable receipt evidence under the same capacity bound.
internal sealed class OwnerActivityEvidenceCache
{
    private const int Capacity = 512;
    private readonly object _gate = new();
    private readonly Dictionary<Key, OwnerJointGateEvidenceStore.Observation> _entries = new();
    private readonly Queue<Key> _oldest = new();

    internal OwnerActivityTestEvidence? Read(OwnerConductEvent item,
        Func<OwnerConductEvent, OwnerActivityTestEvidence?> read)
    {
        if (Field(item, "receipt") is not { Length: > 0 }) return read(item);
        return Observe(item, current => read(current) is { } evidence
            ? new(evidence, new OwnerJointGateEvidenceStore.SourceSnapshot()) : null);
    }

    internal OwnerActivityTestEvidence? Observe(OwnerConductEvent item,
        Func<OwnerConductEvent, OwnerJointGateEvidenceStore.Observation?> observe)
    {
        var key = new Key(item.EventKind, item.GoalId, Field(item, "receipt"), Field(item, "identity"),
            Field(item, "attempt"), Field(item, "kind"));
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var cached) && cached.Sources.Matches()) return cached.Evidence;
            var observation = observe(item);
            if (observation is null || !observation.Sources.Matches()) return observation?.Evidence;
            if (cached is null)
            {
                if (_entries.Count == Capacity) _entries.Remove(_oldest.Dequeue());
                _oldest.Enqueue(key);
            }
            _entries[key] = observation;
            return observation.Evidence;
        }
    }

    private sealed record Key(string EventKind, string? GoalId, string? Receipt,
        string? Identity, string? Attempt, string? Kind);
}
