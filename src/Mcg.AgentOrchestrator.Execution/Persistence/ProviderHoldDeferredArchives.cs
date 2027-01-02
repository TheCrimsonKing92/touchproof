using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.ProviderHoldSeedEvidenceReader;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class ProviderHoldDeferredArchives(Action<ProviderHoldDeferredArchives.Observation>? observer) : IDisposable
{
    internal sealed record Observation(string Phase, IReadOnlyList<string> Held);
    private readonly Dictionary<string, (GoalFields Document, bool ValidateTimeline)> _held = new(StringComparer.Ordinal);
    private int _peak;

    internal bool TryHold(string id, GoalFields document, bool validateTimeline)
    {
        if (document.Id != id || document.IsMetadataOnly || document.Tasks is null) return false;
        // Only skip timeline inspection when the eager reader would defer the same sidecar.
        var timeline = document.TimelineInTable;
        if (timeline.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (document.Timeline?.Any(evt => ProviderHoldSeedDiscovery.IsMarker(evt.Message)) == true) return false;
        }
        else if (validateTimeline || timeline.ValueKind != JsonValueKind.Number ||
            !timeline.TryGetInt32(out var count) || count < 0) return false;

        var success = false;
        foreach (var task in document.Tasks)
        {
            if (task.HistoryInTable.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)) return false;
            foreach (var verification in (task.VerificationHistory ?? []).Append(task.LastVerification))
            {
                if (ProviderHoldSeedDiscovery.IsRefusal(verification)) return false;
                success |= verification is { ExitCode: 0, CompletionVerdictVerifiedSuccess: true };
            }
        }
        if (!success) return false;
        _held.Add(id, (document, validateTimeline));
        _peak = Math.Max(_peak, _held.Count);
        return true;
    }

    internal async Task ProjectSelectedAsync(ProviderHoldHistory.SeedSelection selection, HashSet<GoalId> recoveries,
        Func<string, GoalFields, bool, Task<bool?>> project, Dictionary<string, long>? timings)
    {
        var deferred = _held.Count;
        foreach (var id in _held.Keys)
            if (!selection.Sources.Contains(id) && !selection.Dependencies.Contains(id) && !recoveries.Contains(new(id)))
            {
                _held.Remove(id);
                observer?.Invoke(new("released", [id]));
            }

        var projected = 0;
        foreach (var (id, entry) in _held)
            if (await project(id, entry.Document, entry.ValidateTimeline) == true) projected++;

        if (timings is null) return;
        timings["historyArchivesDeferred"] = deferred;
        timings["historyDeferredSelected"] = _held.Count;
        timings["historyDeferredProjected"] = projected;
        timings["historyDeferredDropped"] = deferred - _held.Count;
        timings["historyDeferredRetainedPeak"] = _peak;
    }

    internal void BeforeRecoveryRead() => observer?.Invoke(new("recovery-read", _held.Keys.ToArray()));

    internal void Clear() => _held.Clear();

    public void Dispose() => Clear();
}
