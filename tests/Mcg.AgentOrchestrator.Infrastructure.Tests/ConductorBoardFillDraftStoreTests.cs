using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Each test owns a private store and uses the harness clock.
public sealed class ConductorBoardFillDraftStoreTests
{
    [Fact]
    public void CachedHistoryExclusionMatchesFullGrouping()
    {
        using var h = new BoardFillTestHarness();
        var draft = BoardFillReadyItemSelectorTests.Item('a');
        var edited = BoardFillReadyItemSelectorTests.Item('b');
        var equalClock = BoardFillReadyItemSelectorTests.Item('c');
        var mismatchedHead = BoardFillReadyItemSelectorTests.Item('d');
        var blankHead = BoardFillReadyItemSelectorTests.Item('e');
        var noRounds = BoardFillReadyItemSelectorTests.Item('f');
        var outcome = h.Draft();
        var now = h.Clock.UtcNow;
        var first = h.Store.Begin(draft, now);
        h.Store.Finish(first, outcome, now);
        h.Store.Finish(h.Store.Begin(draft, now), outcome with { Kind = "failed" }, now);
        h.Store.Finish(h.Store.Begin(edited, now), outcome, now);
        edited = edited with { Notes = [new(now.AddMinutes(1), "item changed")] };
        h.Store.Finish(h.Store.Begin(mismatchedHead, now), outcome with { Kind = "stale", MainHead = "another-head" }, now);
        h.Store.Finish(h.Store.Begin(blankHead, now), outcome with { Kind = "stale", MainHead = " " }, now);
        using (var writer = BoardFillDraftRoundCacheTests.OpenWriter(h.StorePath))
        {
            // These rounds share the same clock and sort in opposite round_id and insertion orders.
            BoardFillDraftRoundCacheTests.Insert(writer, null,
                first with { Id = "z-older", BacklogItemId = equalClock.Id, Outcome = "failed", FinishedAt = now });
            BoardFillDraftRoundCacheTests.Insert(writer, null,
                first with { Id = "a-newer", BacklogItemId = equalClock.Id, Outcome = "stale", MainHead = h.MainHead, FinishedAt = now });
        }

        BacklogItem[] items = [draft, edited, equalClock, mismatchedHead, blankHead, noRounds];
        var history = new BoardFillDraftRoundCache(h.Store).ReadNewestWithHistory().History;
        var fresh = h.Store.ReadAll(newestFirst: true);
        Check(h.MainHead.ToUpperInvariant(), [draft.Id, equalClock.Id]);
        Check(null, [draft.Id, equalClock.Id, mismatchedHead.Id]);

        void Check(string? currentMainHead, string[] expected)
        {
            var reference = FullGrouping(items, currentMainHead, fresh);
            Assert.True(reference.SetEquals(expected));
            var cached = ConductorBoardFillDraftStore.AlreadyDrafted(items, currentMainHead, history);
            Assert.True(cached.SetEquals(reference));
        }
    }

    internal static HashSet<string> FullGrouping(IReadOnlyList<BacklogItem> items, string? currentMainHead,
        IReadOnlyList<BoardFillDraftRound> newestFirst)
    {
        var history = newestFirst.GroupBy(round => round.BacklogItemId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        return items.Where(item => history.TryGetValue(item.Id, out var rounds) &&
            (rounds.Any(round => round.Outcome == "draft" && round.ChangeStamp >= BoardFillReadyItemSelector.ChangeStamp(item)) ||
             BoardFillStaleItemRule.Excludes(rounds[0], item, currentMainHead)))
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    }
}
