using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class BoardFillReadyItemSelector
{
    internal const int MaxFailedRoundsPerChange = 2;

    private static readonly string[] OwnerMarkers =
        ["owner decision", "owner approval", "owner ruling", "approve-policy-change", "decision for you"];

    internal static DateTimeOffset ChangeStamp(BacklogItem item)
    {
        var marker = BoardFillContradictionHold.NewestMarker(item);
        // AppendNoteAsync also bumps UpdatedAt to the marker's time. Preserve the pre-write stamp.
        var updated = marker is null || item.UpdatedAt > marker.CreatedAt ? item.UpdatedAt :
            BoardFillContradictionHold.Parse(marker.Text)?.ItemChangeStamp ?? item.CreatedAt;
        return item.Notes.Where(note => !BoardFillContradictionHold.IsMarker(note.Text))
            .Select(note => note.CreatedAt).Append(updated).Max();
    }

    internal static bool IsOwnerGated(BacklogItem item) =>
        HasTag(item, "owner-gated") ||
        OwnerMarkers.Any(marker => item.Body.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
            item.Notes.Any(note => !BoardFillContradictionHold.IsMarker(note.Text) &&
                !note.Text.StartsWith(BoardFillNearDuplicate.NotePrefix, StringComparison.Ordinal) &&
                note.Text.Contains(marker, StringComparison.OrdinalIgnoreCase)));

    internal static bool IsAuthorRefused(BacklogItem item) => HasTag(item, AuthorStaleRetirement.Tag);

    internal static bool HasTag(BacklogItem item, string tag) =>
        item.Tags.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Contains(tag, StringComparer.OrdinalIgnoreCase);

    internal static BacklogItem? Select(IReadOnlyList<BacklogItem> items, IReadOnlyList<Goal> goals,
        IReadOnlySet<string> alreadyDrafted, Func<BacklogItem, BacklogReadiness> readiness,
        IReadOnlyList<BoardFillDraftRound>? rounds = null, IReadOnlyList<string>? preferredOrder = null,
        string? currentMainHead = null, Func<string, string, IReadOnlyList<string>?>? changedFiles = null,
        IReadOnlySet<string>? epicMembers = null, Action<BacklogItem>? epicMissing = null,
        Func<BacklogItem, BoardFillNearDuplicateReference?>? nearDuplicate = null,
        Action<BacklogItem, BoardFillNearDuplicateReference>? nearDuplicateSkipped = null) =>
        SelectReady(EvaluateCandidates(items, goals, alreadyDrafted, readiness, rounds, currentMainHead, changedFiles),
            preferredOrder, epicMembers, epicMissing, nearDuplicate, nearDuplicateSkipped);

    internal static IEnumerable<(BacklogItem Item, BacklogReadiness Ready)> EvaluateCandidates(
        IReadOnlyList<BacklogItem> items, IReadOnlyList<Goal> goals, IReadOnlySet<string> alreadyDrafted,
        Func<BacklogItem, BacklogReadiness> readiness, IReadOnlyList<BoardFillDraftRound>? rounds = null,
        string? currentMainHead = null, Func<string, string, IReadOnlyList<string>?>? changedFiles = null,
        Action<BacklogItem, string>? rejected = null)
    {
        var activeSources = goals.Where(goal => !goal.IsTerminal).Select(goal => goal.SourceBacklogItemId)
            .ToHashSet(StringComparer.Ordinal);
        var failures = rounds?.Where(BoardFillFailureKind.CountsTowardItem).ToLookup(round => round.BacklogItemId,
            StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (alreadyDrafted.Contains(item.Id)) continue;
            if (failures is not null && failures[item.Id].Count(round => round.ChangeStamp >= ChangeStamp(item)) >= MaxFailedRoundsPerChange)
            {
                rejected?.Invoke(item, "failed-rounds");
                continue;
            }
            if (IneligibleCondition(item, activeSources.Contains(item.Id), currentMainHead, changedFiles) is { } condition)
            {
                rejected?.Invoke(item, $"ineligible:{condition}");
                continue;
            }
            if (seen.Add(item.Id)) yield return (item, readiness(item));
        }
    }

    internal static string? IneligibleCondition(BacklogItem item, bool hasActiveSource,
        string? currentMainHead = null, Func<string, string, IReadOnlyList<string>?>? changedFiles = null)
    {
        if (item.Status != BacklogItemStatus.Open) return "status";
        if (IsOwnerGated(item)) return "owner-gated";
        if (IsAuthorRefused(item)) return "author-refused";
        if (BoardFillContradictionHold.Blocks(item, currentMainHead, changedFiles)) return "contradiction-hold";
        return hasActiveSource ? "active-source-goal" : null;
    }

    internal static BacklogItem? SelectReady(IEnumerable<(BacklogItem Item, BacklogReadiness Ready)> candidates,
        IReadOnlyList<string>? preferredOrder, IReadOnlySet<string>? epicMembers, Action<BacklogItem>? epicMissing,
        Func<BacklogItem, BoardFillNearDuplicateReference?>? nearDuplicate,
        Action<BacklogItem, BoardFillNearDuplicateReference>? nearDuplicateSkipped) =>
        OrderReady(candidates, preferredOrder, epicMembers, epicMissing, nearDuplicate, nearDuplicateSkipped)
            .FirstOrDefault();

    internal static IEnumerable<BacklogItem> OrderReady(IEnumerable<(BacklogItem Item, BacklogReadiness Ready)> candidates,
        IReadOnlyList<string>? preferredOrder, IReadOnlySet<string>? epicMembers, Action<BacklogItem>? epicMissing,
        Func<BacklogItem, BoardFillNearDuplicateReference?>? nearDuplicate,
        Action<BacklogItem, BoardFillNearDuplicateReference>? nearDuplicateSkipped)
    {
        var order = new ReadyOrder(preferredOrder);
        return candidates
        .Where(candidate => candidate.Ready.Eligible)
        .Where(candidate =>
        {
            if (epicMembers is null || epicMembers.Contains(candidate.Item.Id)) return true;
            epicMissing?.Invoke(candidate.Item);
            return false;
        })
        .Where(candidate =>
        {
            var reference = nearDuplicate?.Invoke(candidate.Item);
            if (reference is null) return true;
            nearDuplicateSkipped?.Invoke(candidate.Item, reference);
            return false;
        })
        .OrderBy(candidate => new ReadyOrderKey(candidate.Item, candidate.Ready.HasLandedDependency), order)
            .Select(candidate => candidate.Item);
    }

    internal readonly record struct ReadyOrderKey(BacklogItem Item, bool HasLandedDependency);

    internal sealed class ReadyOrder : IComparer<ReadyOrderKey>
    {
        private readonly Dictionary<string, int> _ranks = new(StringComparer.Ordinal);

        internal ReadyOrder(IReadOnlyList<string>? preferredOrder)
        {
            if (preferredOrder is null) return;
            for (var index = 0; index < preferredOrder.Count; index++)
                _ranks.TryAdd(preferredOrder[index], index);
        }

        public int Compare(ReadyOrderKey x, ReadyOrderKey y) => CompareWithReason(x, y).Result;

        internal (int Result, string DecidedBy) CompareWithReason(ReadyOrderKey x, ReadyOrderKey y)
        {
            var left = x.Item;
            var right = y.Item;
            var result = (left.PinnedAt is null).CompareTo(right.PinnedAt is null);
            if (result == 0) result = Nullable.Compare(left.PinnedAt, right.PinnedAt);
            if (result != 0) return (result, "pin");

            result = _ranks.GetValueOrDefault(left.Id, int.MaxValue)
                .CompareTo(_ranks.GetValueOrDefault(right.Id, int.MaxValue));
            if (result != 0) return (result, "plan-rank");

            result = BacklogPriorityLevels.Rank(left.Priority).CompareTo(BacklogPriorityLevels.Rank(right.Priority));
            if (result != 0) return (result, "priority");

            result = y.HasLandedDependency.CompareTo(x.HasLandedDependency);
            if (result == 0) result = right.UpdatedAt.CompareTo(left.UpdatedAt);
            if (result == 0) result = StringComparer.Ordinal.Compare(left.Id, right.Id);
            return (result, "tie-break");
        }
    }
}
