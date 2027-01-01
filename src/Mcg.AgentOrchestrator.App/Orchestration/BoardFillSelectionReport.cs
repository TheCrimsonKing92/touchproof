using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.BoardFillReadyItemSelector;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillSelectionReport
{
    internal static Dictionary<string, string> PinnedExclusions(IReadOnlyList<BacklogItem> items,
        IReadOnlySet<string> excluded, IReadOnlyDictionary<string, int> stopped,
        BoardFillItemRoundHistory.Snapshot history, string? observedMain)
    {
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items.Where(IsOpenPin))
        {
            if (excluded.Contains(item.Id))
            {
                // AlreadyDrafted combines two filters. A qualifying draft wins even over a newer stale round.
                var rounds = history.ForItem(item.Id)!;
                var stale = BoardFillStaleItemRule.Excludes(rounds.Peek(), item, observedMain) &&
                    !rounds.Any(round => round.Outcome == "draft" && round.ChangeStamp >= ChangeStamp(item) &&
                        round.Filings?.FirstOrDefault(attempt => attempt.Terminal) is not
                            { Result: "refused", Reason: "not-fileable:dependency-changed" });
                reasons[item.Id] = stale ? "stale" : "already-drafted";
            }
            else if (stopped.ContainsKey(item.Id))
                reasons[item.Id] = "stopped";
        }
        return reasons;
    }

    internal static string Build(IReadOnlyList<BacklogItem> items, IReadOnlyDictionary<string, string> reasons,
        IReadOnlyList<(BacklogItem Item, BacklogReadiness Ready)> candidates, IReadOnlyList<BacklogItem> ordered,
        IReadOnlyList<string>? preferredOrder, BacklogItem chosen)
    {
        var coverage = chosen.Id != ordered[0].Id;
        ReadyOrderKey Key(BacklogItem item) =>
            new(item, candidates.First(candidate => candidate.Item.Id == item.Id).Ready.HasLandedDependency);
        var decidedBy = coverage ? "program-coverage" : ordered.Count == 1 ? "sole-candidate" :
            new ReadyOrder(preferredOrder).CompareWithReason(Key(chosen), Key(ordered[1])).DecidedBy;

        string Reason(string id)
        {
            if (reasons.TryGetValue(id, out var reason)) return reason;
            var ready = candidates.First(candidate => candidate.Item.Id == id).Ready;
            if (!ready.Eligible) return $"ineligible:{ready.Suffix}";
            if (coverage && ordered.Any(item => item.Id == id)) return "program-coverage";
            throw new InvalidOperationException($"Missing board fill selection outcome for {id}.");
        }

        var bypassed = chosen.PinnedAt is not null ? "" : string.Join(",", items.Where(IsOpenPin)
            .Select(item => item.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(id => $"{Escape(id)}={Escape(Reason(id))}"));
        return $"BOARD_FILL_SELECTION chosen={Escape(chosen.Id)} decided-by={decidedBy} bypassed={(bypassed.Length == 0 ? "none" : bypassed)}";
    }

    private static bool IsOpenPin(BacklogItem item) => item.PinnedAt is not null && item.Status == BacklogItemStatus.Open;

    private static string Escape(string value) => Uri.EscapeDataString(value).Replace("%3A", ":");
}
