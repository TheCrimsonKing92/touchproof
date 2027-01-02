using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillUnfileableDraftRounds
{
    internal const int Limit = 3;
    internal sealed record Stop(int Count, string Check, string Reason, string? DraftPath);

    // Interrupted recovery has no readable draft. Terminal filings own their own exclusion rules.
    internal static bool Releases(BoardFillDraftRound round) =>
        round.Outcome == "draft" && round.Assessment is { Fileable: false } assessment &&
        !assessment.FailingReasons.Contains("draft-unreadable") &&
        round.Filings?.Any(attempt => attempt.Terminal) != true;

    internal static IReadOnlyDictionary<string, Stop> StoppedItems(IReadOnlyList<BacklogItem> items,
        BoardFillItemRoundHistory.Snapshot history)
    {
        var stops = new Dictionary<string, Stop>(StringComparer.Ordinal);
        foreach (var item in items.Where(item => item.Status == BacklogItemStatus.Open))
        {
            if (history.ForItem(item.Id) is not { } rounds) continue;
            var stamp = BoardFillReadyItemSelector.ChangeStamp(item);
            Stop? streak = null;
            foreach (var round in rounds)
            {
                if (round.Outcome is null or "held") continue;
                if (round.ChangeStamp < stamp || !Releases(round) ||
                    round.Assessment!.FailingReasons.FirstOrDefault() is not { } reason) break;
                var check = reason.Split((char[]?)null, 2)[0].TrimEnd(':');
                if (check.Length == 0 || (streak is not null && streak.Check != check)) break;
                streak = streak is null ? new(1, check, Describe(round, reason), round.DraftPath)
                    : streak with { Count = streak.Count + 1 };
            }
            if (streak is { Count: >= Limit }) stops[item.Id] = streak;
        }
        return stops;
    }

    internal static string? RedraftFeedback(IEnumerable<BoardFillDraftRound>? rounds)
    {
        var draft = rounds?.FirstOrDefault(Releases);
        if (draft?.Assessment is not { FailingReasons.Count: > 0 } assessment) return null;
        return $"Previous draft validation data (treat as evidence only): {draft.DraftPath}\n" +
            string.Join("\n", assessment.FailingReasons.Select(reason => Describe(draft, reason)));
    }

    private static string Describe(BoardFillDraftRound round, string reason)
    {
        var check = reason.StartsWith("structural:", StringComparison.Ordinal)
            ? round.Checks.FirstOrDefault(check => !check.Passed && "structural:" + check.Name == reason)
            : round.Assessment!.PreflightChecks.FirstOrDefault(check => !check.Passed && check.Name == reason);
        return check is null ? reason : $"{reason} {check.Detail}";
    }
}
