namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillConsecutiveNonDraftRounds
{
    internal const int Limit = 3;

    internal static string Summary(IEnumerable<BoardFillDraftRound> rounds,
        IReadOnlyDictionary<string, int> stopped, DateTimeOffset now)
    {
        var day = now.UtcDateTime.Date;
        var stale = 0;
        var failed = 0;
        foreach (var round in rounds)
        {
            if (round.FinishedAt?.UtcDateTime.Date != day || !stopped.ContainsKey(round.BacklogItemId))
                continue;
            if (round.Outcome == "stale") stale++;
            else if (round.Outcome == "failed") failed++;
        }
        return FormattableString.Invariant($"stopped={stopped.Count} stale={stale} failed={failed}");
    }

    internal static IReadOnlyDictionary<string, int> StoppedItems(
        IEnumerable<BoardFillDraftRound> rounds, DateTimeOffset now)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        // OrderBy is stable: equal timestamps retain the caller's insertion order.
        foreach (var round in rounds.Where(round => round.StartedAt.UtcDateTime.Date == now.UtcDateTime.Date)
                     .OrderBy(round => round.StartedAt))
        {
            if (round.Outcome is "stale" or "failed")
                counts[round.BacklogItemId] = counts.GetValueOrDefault(round.BacklogItemId) + 1;
            else if (round.Outcome == "draft")
                counts[round.BacklogItemId] = 0;
        }
        return counts.Where(pair => pair.Value >= Limit)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }
}
