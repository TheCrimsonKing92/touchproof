using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBoardFillHost
{
    private static string? ItemRefusal(BoardFillItemPrecondition expected, IReadOnlyList<BacklogItem> items,
        Func<IReadOnlyList<BacklogItem>, Func<BacklogItem, BacklogReadiness>>? readiness,
        ref string phase, out BacklogItem? item, bool created = false, string? draftPath = null, bool admission = false)
    {
        item = items.SingleOrDefault(row => row.Id == expected.BacklogItemId);
        if (item is null) return "not-fileable:backlog-missing";
        if (BoardFillReadyItemSelector.IsOwnerGated(item)) return "not-fileable:owner-gated";
        if (!created && (item.Status != BacklogItemStatus.Open || BoardFillReadyItemSelector.ChangeStamp(item) != expected.ChangeStamp))
            return "not-fileable:backlog-changed";
        if (admission && !System.IO.File.Exists(draftPath)) return "not-fileable:draft-missing";
        if (!created && readiness is not null)
        {
            phase = "dependency-readiness";
            if (!readiness(items)(item).Eligible) return "not-fileable:dependency-changed";
        }
        return null;
    }

    internal static string? CheckBoardFillCommit(BoardFillItemPrecondition expected,
        IReadOnlyList<BacklogItem> items, Func<IReadOnlyList<BacklogItem>, Func<BacklogItem, BacklogReadiness>>? readiness)
    {
        var phase = "backlog-recheck";
        return ItemRefusal(expected, items, readiness, ref phase, out _);
    }

    // This phase is read-only. A fault here supplies no evidence that intake failed or a goal was created.
    private BoardFillFilingAttempt? FilingAdmission(BoardFillDraftRound draft, BoardFillFilingAttempt attempt,
        bool completed, CancellationToken token, out bool revalidated)
    {
        revalidated = false;
        var phase = "policy";
        try
        {
            token.ThrowIfCancellationRequested();
            var policy = _policy();
            if (policy.BoardFillMode != ConductorBoardFillMode.File) return Refuse("mode-changed");
            if (_filingSeams is null) return Refuse("intake-not-configured", true);
            if (completed) return null;
            if ((draft.Filings ?? []).Any(row => row.Terminal)) return Refuse("draft-terminal", true);
            phase = "request-receipt";
            // A crash can occur before OR after goal commit. Only a created request receipt bypasses
            // new-goal admission; File still validates the payload fingerprint through the original intake.
            // Also check after a retryable refusal: cancellation or a policy change during recovery
            // must not erase the ability to replay a goal that was committed before a crash.
            var created = _filingSeams.Intake.FindCreatedGoal(attempt.RequestKey) is not null;
            // A queued creation can finish between ticks. Its refusal survives subsequent edits to the item.
            if (!created && _filingSeams.Intake.CommitRefusal(attempt.RequestKey) is { } rejection)
                return Refuse(rejection, true);
            phase = "fileability";
            if (draft.StaleHead) return Refuse("stale-head", true);
            if (draft.Outcome != "draft" || draft.Assessment?.Fileable != true)
                return Refuse("not-fileable:" + string.Join(',', draft.Assessment?.FailingReasons ?? ["unassessed"]), true);
            var items = _backlog();
            var expected = new BoardFillItemPrecondition(draft.BacklogItemId, draft.ChangeStamp);
            var reason = ItemRefusal(expected, items, _filingSeams.Readiness, ref phase, out var item,
                created, draft.DraftPath, admission: true);
            if (reason is not null) return Refuse(reason, true);
            if (!created)
            {
                phase = "main-head";
                var head = _filingSeams.MainHead();
                if (string.IsNullOrWhiteSpace(head)) return Refuse("main-head-unavailable");
                if (head != draft.MainHead)
                {
                    if (!BoardFillStaleHeadRevalidation.CanAdmit(draft, head, _filingSeams.ChangedPaths))
                        return Refuse("stale-head", true);
                    revalidated = true;
                }
                phase = "board";
                var board = _filingSeams.Board();
                if (board.LinkedBacklogItemIds.Contains(draft.BacklogItemId)) return Refuse("backlog-linked", true);
                if (board.NonTerminalCount >= policy.BoardFillTargetActiveGoals) return Refuse("target-reached");
                phase = "daily-cap";
                if (policy.BoardFillMaxDraftsPerDay is { } cap && _store.FiledOnUtcDay(_utcNow()) >= cap)
                    return Refuse("daily-cap-reached");
            }
            phase = "epic-membership";
            var members = _epicMembership.Read(items, _utcNow());
            if (members is null) return Refuse("epic-membership-unavailable");
            if (!members.Contains(item!.Id))
            {
                _epicMembership.Ask(item, _utcNow());
                // End this attempt, preserving the draft for the next successful membership observation.
                return Refuse("not-fileable:epic-missing");
            }
            // Policy can change while the read seams run. Check again at the mutation boundary.
            token.ThrowIfCancellationRequested();
            phase = "policy";
            if (_policy().BoardFillMode != ConductorBoardFillMode.File) return Refuse("mode-changed");
            if (created) return null;
            phase = "backlog-recheck";
            reason = ItemRefusal(expected, _backlog(), _filingSeams.Readiness, ref phase, out _);
            return reason is null ? null : Refuse(reason, true);
        }
        catch (OperationCanceledException exception)
        {
            return Refuse("filing-cancelled") with { Stderr = exception.ToString() };
        }
        catch (Exception exception)
        {
            return Refuse(phase + "-unavailable") with { Stderr = exception.ToString() };
        }

        BoardFillFilingAttempt Refuse(string reason, bool terminal = false) =>
            attempt with { Result = "refused", Reason = reason, Terminal = terminal };
    }
}
