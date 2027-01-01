using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record RemoteExecutorAcceptanceStall(
    bool Stalled, int Offers, DateTimeOffset? LastAcceptedAt, string? LastOfferReason,
    IReadOnlyDictionary<string, int> OfferOutcomeCounts)
{
    internal static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(60);

    internal static RemoteExecutorAcceptanceStall Evaluate(
        IEnumerable<RemoteExecutorOutcomeRow> outcomes, DateTimeOffset now, TimeSpan? window = null)
    {
        var since = now - (window ?? DefaultWindow);
        var offers = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        DateTimeOffset? lastAcceptedAt = null;
        RemoteExecutorOutcomeRow? lastOffer = null;
        foreach (var row in outcomes)
        {
            if (row.ObservedAt > now) continue;
            if (row.Outcome == "accepted")
            {
                if (lastAcceptedAt is null || row.ObservedAt > lastAcceptedAt) lastAcceptedAt = row.ObservedAt;
            }
            if (row.ObservedAt < since || RemoteExecutorReport.IsNonAttemptOutcome(row.Outcome)) continue;
            offers++;
            counts[row.Outcome] = counts.GetValueOrDefault(row.Outcome) + 1;
            // Later ledger entries win ties, even when the input is not timestamp ordered.
            if (lastOffer is null || row.ObservedAt >= lastOffer.ObservedAt) lastOffer = row;
        }
        var tookWork = counts.ContainsKey("accepted") || counts.ContainsKey("remote-red");
        return new(offers > 0 && !tookWork, offers, lastAcceptedAt, lastOffer?.Reason, counts);
    }
}
