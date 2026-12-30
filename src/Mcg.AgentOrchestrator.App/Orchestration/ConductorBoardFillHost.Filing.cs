using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.BoardFillReadyItemSelector;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorBoardFillHost
{
    private readonly BoardFillFilingSeams? _filingSeams;
    private readonly object _filingGate = new();
    private Task<BoardFillFilingAttempt>? _filing;
    internal Task? CurrentFiling => _filing;

    private void ServiceFiling(IReadOnlyList<BacklogItem> backlog, IReadOnlySet<string> epicMembers, bool allowStart)
    {
        if (_filing is { IsCompleted: true })
        {
            try { _filing.GetAwaiter().GetResult(); }
            finally { _filing = null; }
        }
        ReportFilings();
        var policy = _policy();
        if (!allowStart || _filingSeams is null || _filing is not null || policy.BoardFillMode != ConductorBoardFillMode.File) return;
        var now = _utcNow();
        var admissionOpen = _kernel!.Goals.Count(goal => !goal.IsTerminal) < policy.BoardFillTargetActiveGoals &&
            (policy.BoardFillMaxDraftsPerDay is not { } cap || ConductorBoardFillDraftStore.FiledOnUtcDay(ReadRounds(), now) < cap);
        var items = backlog.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var candidates = ReadRounds().Where(round => round.Assessment?.Fileable == true && !round.StaleHead &&
            !(round.Filings ?? []).Any(attempt => attempt.Terminal) &&
            items.TryGetValue(round.BacklogItemId, out var item) && !BoardFillReadyItemSelector.IsOwnerGated(item) &&
            ((round.Filings ?? []).Any(attempt => attempt.Result is null) ||
                (admissionOpen || (round.Filings ?? []).Count > 0 &&
                    (!HeldAtTarget(round) || ChangeStamp(item) != round.ChangeStamp)) && RetryReady(round, now)))
            .Where(round =>
            {
                if (epicMembers.Contains(round.BacklogItemId)) return true;
                _epicMembership.Ask(items[round.BacklogItemId], now);
                return false;
            })
            .ToArray();
        if (candidates.Length == 0) return;

        var pending = candidates.Where(round => (round.Filings ?? []).Any(attempt => attempt.Result is null))
            .OrderByDescending(round => round.StartedAt).ThenBy(round => round.Id, StringComparer.Ordinal).FirstOrDefault();
        var candidate = pending ?? candidates[0];
        BoardFillFilingCompetition? competition = null;
        if (pending is null && candidates.Length > 1)
        {
            var order = new ReadyOrder(ReadPreferredOrder(backlog, now));
            var landed = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var readiness = _readiness(_kernel!, backlog);
                foreach (var id in candidates.Select(round => round.BacklogItemId).Distinct(StringComparer.Ordinal))
                    if (readiness(items[id]).HasLandedDependency) landed.Add(id);
            }
            catch (Exception)
            {
                // Readiness only breaks ties here. Discard partial results if the snapshot failed.
                landed.Clear();
            }

            ReadyOrderKey Key(BoardFillDraftRound round) =>
                new(items[round.BacklogItemId], landed.Contains(round.BacklogItemId));
            var ranked = candidates.OrderBy(Key, order).ThenByDescending(round => round.StartedAt)
                .ThenBy(round => round.Id, StringComparer.Ordinal).ToArray();
            candidate = ranked[0];
            if (admissionOpen && HeldAtTarget(candidate))
            {
                var others = ranked.Skip(1).Where(HeldAtTarget).ToArray();
                if (others.Length > 0)
                    competition = new(others.Select(round => round.Id).ToArray(),
                        order.CompareWithReason(Key(candidate), Key(others[0])).DecidedBy);
            }
        }

        var snapshotWork = GoalSnapshotByteAccounting.TrackDeferredSnapshotWork();
        _filing = Task.Run(() =>
        {
            using var observation = snapshotWork;
            return AttemptFiling(candidate.Id, _shutdown.Token, competition);
        });
    }

    private static bool HeldAtTarget(BoardFillDraftRound round) =>
        round.Filings?.LastOrDefault() is { Result: "refused", Reason: "target-reached" };

    // Refusals are retryable, but a persistent read failure must not append a row on every tick.
    private static bool RetryReady(BoardFillDraftRound draft, DateTimeOffset now) =>
        (draft.Filings ?? []).LastOrDefault()?.Reason == "not-fileable:epic-missing" ||
        (draft.Filings ?? []).LastOrDefault()?.FinishedAt is not { } finished || now >= finished.AddMinutes(1);

    // Also used directly by deterministic tests. No live kernel crosses this boundary.
    internal BoardFillFilingAttempt AttemptFiling(string draftId, CancellationToken token = default,
        BoardFillFilingCompetition? competition = null)
    {
        lock (_filingGate)
        {
            var draft = _store.ReadAll().Single(round => round.Id == draftId);
            var previous = (draft.Filings ?? []).LastOrDefault(attempt => attempt.Result is "filed" or "replayed");
            // A crash before FinishFiling resumes the same durable attempt and request key.
            var pending = (draft.Filings ?? []).SingleOrDefault(row => row.Result is null);
            var attempt = pending ?? _store.BeginFiling(draft.Id, _utcNow(), competition);
            if (pending is not null && _filingSeams?.Intake.HasPendingCreation(attempt.RequestKey) == true)
                return attempt;
            var refusal = FilingAdmission(draft, attempt, previous is not null, token, out var revalidated);
            if (refusal is not null) return Finish(refusal);
            // Re-reading a completed receipt creates no goal and bypasses new-goal admission limits.
            if (previous is not null)
                return Finish(previous with { Id = attempt.Id, StartedAt = attempt.StartedAt,
                    Result = "replayed", Reported = false, Competition = attempt.Competition });
            BoardFillIntakeResult intake;
            try
            {
                var path = Path.GetFullPath(draft.DraftPath!);
                var coverage = AuthorBriefDraftService.BacklogCoverage(File.ReadAllText(path));
                intake = _filingSeams!.Intake.File(new(draft.Id, path, draft.BacklogItemId, coverage,
                    new(draft.BacklogItemId, draft.ChangeStamp)), token);
            }
            catch (Exception exception)
            {
                return Finish(attempt with { Result = "failed", Reason = "intake-exception",
                    Stderr = exception.ToString(), ExitCode = 1, Terminal = true });
            }
            if (intake.IsPending)
                return attempt;
            if (intake.Kind == "failed" && intake.Reason.StartsWith("not-fileable:", StringComparison.Ordinal))
                return Finish(attempt with { Result = "refused", Reason = intake.Reason, Intake = intake,
                    Stdout = intake.Stdout, Stderr = intake.Stderr, ExitCode = intake.ExitCode, Terminal = true });
            if (intake.Kind is not ("filed" or "replayed") || string.IsNullOrWhiteSpace(intake.GoalId) || intake.ExitCode != 0)
                return Finish(attempt with { Result = "failed", Reason = intake.Reason == "ok" ? "intake-failed" : intake.Reason,
                    GoalId = intake.GoalId, Stdout = intake.Stdout, Stderr = intake.Stderr, ExitCode = intake.ExitCode, Terminal = true });
            // Persistence failures are not intake failures. Leave the attempt pending for keyed recovery;
            // checkpoint the positive receipt before dependencies and final persistence can fail.
            _store.RecordFilingIntake(draft.Id, attempt.Id, intake);
            var dependencies = new List<BoardFillDependencyResult>();
            foreach (var dependency in draft.Assessment!.Scope.Depends)
            {
                try
                {
                    var result = _filingSeams!.Intake.Depend(intake.GoalId, dependency.GoalId, token);
                    dependencies.Add(new(dependency.GoalId, result.Kind == "applied" && result.ExitCode == 0,
                        result.Stdout, result.Stderr, result.ExitCode));
                }
                catch (Exception exception) { dependencies.Add(new(dependency.GoalId, false, "", exception.ToString(), 1)); }
            }
            var failed = dependencies.Where(dependency => !dependency.Applied).Select(dependency => BoardFillFiledEvent.Id8(dependency.GoalId)).ToArray();
            var reason = revalidated && intake.Reason == "ok" ? BoardFillStaleHeadRevalidation.AdmittedReason : intake.Reason;
            // This is the first completed filing for the draft, even if intake was
            // observed by replay. Count it toward the daily filing cap.
            return Finish(attempt with { Result = pending is null ? intake.Kind : "filed", Reason = failed.Length == 0 ? reason :
                "dependency-failed:" + string.Join(',', failed), GoalId = intake.GoalId, Stdout = intake.Stdout,
                Stderr = intake.Stderr, ExitCode = intake.ExitCode, Dependencies = dependencies, Terminal = true, Intake = intake });

            BoardFillFilingAttempt Finish(BoardFillFilingAttempt result)
            {
                result = result with { FinishedAt = _utcNow() };
                _store.FinishFiling(draft.Id, result);
                return result;
            }
        }
    }

    private void ReportFilings()
    {
        foreach (var draft in ReadRounds())
        foreach (var attempt in (draft.Filings ?? []).Where(row => row.Result is not null && !row.Reported))
            if (_events.AppendRequired("board-fill-filed", attempt.GoalId, BoardFillFiledEvent.Format(draft, attempt),
                    attempt.FinishedAt, "board-fill-filed-" + attempt.Id))
                _store.MarkFilingReported(draft.Id, attempt.Id);
    }

    private void StopFiling()
    {
        try { _filing?.Wait(TimeSpan.FromSeconds(30)); }
        catch (AggregateException) { }
        ReportFilings();
    }
}
