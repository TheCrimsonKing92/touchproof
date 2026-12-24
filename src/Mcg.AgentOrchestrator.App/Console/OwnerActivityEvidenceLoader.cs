using static Mcg.AgentOrchestrator.App.OwnerConsole.OwnerEventFields;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

// One session's evidence reads and supersession sequence, shared by startup and refresh.
internal sealed class OwnerActivityEvidenceLoader(Func<OwnerConductEvent, OwnerActivityTestEvidence?>? read,
    Func<OwnerConductEvent, OwnerJointGateEvidenceStore.Observation>? observe = null)
{
    private long _sequence;
    private readonly OwnerActivityEvidenceCache _cache = new();

    internal long Begin() => Interlocked.Increment(ref _sequence);

    internal bool IsCurrent(long ticket) => Interlocked.Read(ref _sequence) == ticket;

    internal IReadOnlyDictionary<OwnerConductEvent, OwnerActivityTestEvidence?> Resolve(
        IEnumerable<OwnerConductEvent> events)
    {
        var resolved = new Dictionary<OwnerConductEvent, OwnerActivityTestEvidence?>();
        if (read is null && observe is null) return resolved;
        foreach (var item in events.Where(NeedsEvidence).Distinct())
        {
            if (observe is not null && item.EventKind is "acceptance" or "canary-gate")
                resolved.Add(item, _cache.Observe(item, observe));
            else if (read is not null)
                // The full-screen reader composes independently tracked receipt and joint sources.
                // Caching its result as an immutable receipt would hide changes to either snapshot.
                resolved.Add(item, observe is null ? _cache.Read(item, read) : read(item));
        }
        return resolved;
    }

    private static bool NeedsEvidence(OwnerConductEvent item) => item.EventKind switch
    {
        "acceptance" => Field(item, "result") is "failed" or "blocked",
        "acceptance-cohort" => Field(item, "outcome") != "passed" && Field(item, "verdict") != "passed",
        "canary-gate" => Field(item, "result") == "failed",
        _ => false
    };
}
