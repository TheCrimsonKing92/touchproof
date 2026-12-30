using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBoardFillFilingTests
{
    [Fact]
    public async Task Freed_slot_files_high_priority_held_draft_before_newer_unprioritized_draft()
    {
        var result = await FileHeldDrafts();
        Assert.Equal(result.High.Id, result.Request.DraftId);
        Assert.Equal("filed", result.Attempt.Result);
        Assert.Equal("target-reached", Assert.Single(result.Other!.Filings!).Reason);
    }

    [Fact]
    public async Task Freed_slot_files_plan_preferred_held_draft_ahead_of_higher_priority()
    {
        var result = await FileHeldDrafts(preferOther: true);
        Assert.Equal(result.Other!.Id, result.Request.DraftId);
        Assert.Equal("filed", result.Attempt.Result);
        Assert.Equal("plan-rank", result.Attempt.Competition?.DecidedBy);
    }

    [Fact]
    public async Task Single_held_draft_files_with_unchanged_detail_when_slot_frees()
    {
        var result = await FileHeldDrafts(single: true);
        Assert.Equal(result.High.Id, result.Request.DraftId);
        Assert.Null(result.Attempt.Competition);
        Assert.Equal($"BOARD_FILL_FILED backlog={result.High.BacklogItemId[..8]} draft={result.High.Id} result=filed " +
            "goal=aaaaaaaa depends=none terminal=true reason=ok", result.Detail);
    }

    [Fact]
    public async Task Competing_held_drafts_are_recorded_on_attempt_and_filed_detail()
    {
        var result = await FileHeldDrafts();
        Assert.Equal(result.Other!.Id, Assert.Single(result.Attempt.Competition!.DraftIds));
        Assert.Equal("priority", result.Attempt.Competition.DecidedBy);
        Assert.Equal($"BOARD_FILL_FILED backlog={result.High.BacklogItemId[..8]} draft={result.High.Id} result=filed " +
            $"goal=aaaaaaaa depends=none terminal=true competing={result.Other.Id} decided=priority reason=ok", result.Detail);
    }

    [Fact]
    public async Task Competition_survives_pending_intake_and_resumed_finish()
    {
        var result = await FileHeldDrafts(resume: true);
        Assert.Equal(result.High.Id, result.Request.DraftId);
        Assert.Equal(result.Other!.Id, Assert.Single(result.Attempt.Competition!.DraftIds));
        Assert.Contains($"competing={result.Other.Id} decided=priority reason=ok", result.Detail);
    }

    private static async Task<(BoardFillDraftRound High, BoardFillDraftRound? Other, BoardFillIntakeRequest Request,
        BoardFillFilingAttempt Attempt, string Detail)> FileHeldDrafts(bool preferOther = false, bool single = false,
        bool resume = false)
    {
        using var h = new BoardFillFilingTestFixture();
        var high = h.Drafts.Item with { Priority = "high" };
        var other = BoardFillReadyItems.Item('b');
        Mcg.AgentOrchestrator.Infrastructure.BacklogItem[] items = single ? [high] : [high, other];
        var host = new ConductorBoardFillHost(h.Drafts.Store, (_, _) => throw new InvalidOperationException(),
            () => items, (_, _) => BoardFillAssessmentTestFixture.Ready, () => h.Policy,
            new(h.Drafts.EventPath, utcNow: () => h.Drafts.Clock.UtcNow),
            rows => rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal), () => h.Drafts.Clock.UtcNow,
            filing: new(h.Intake, () => h.Board, () => h.Head, (_, _) => null),
            preferredOrder: _ => preferOther ? [other.Id, high.Id] : []);
        try
        {
            h.Board = new(h.Policy.BoardFillTargetActiveGoals, new HashSet<string>());
            var older = h.Drafts.Clock.UtcNow.AddMinutes(-1);
            h.Drafts.Item = high;
            var highDraft = h.Assessed(at: preferOther ? h.Drafts.Clock.UtcNow : older);
            Assert.Equal("target-reached", host.AttemptFiling(highDraft.Id).Reason);
            BoardFillDraftRound? otherDraft = null;
            if (!single)
            {
                h.Drafts.Item = other;
                otherDraft = h.Assessed(at: preferOther ? older : h.Drafts.Clock.UtcNow);
                Assert.Equal("target-reached", host.AttemptFiling(otherDraft.Id).Reason);
            }
            Assert.Empty(h.Intake.Requests);
            h.Drafts.Clock.UtcNow = h.Drafts.Clock.UtcNow.AddMinutes(2);
            h.Board = new(h.Policy.BoardFillTargetActiveGoals - 1, new HashSet<string>());
            if (resume) h.Intake.Filing = _ => new("pending", null, "", "", 0);
            host.ServiceTick(h.Drafts.Kernel);
            await PanelTestHarness.Signal(host.CurrentFiling!, "freed slot intake completed");
            var request = Assert.Single(h.Intake.Requests);
            if (resume)
            {
                var pending = h.Drafts.Store.ReadAll().Single(row => row.Id == request.DraftId).Filings!.Last();
                Assert.Null(pending.Result);
                Assert.Equal(otherDraft!.Id, Assert.Single(pending.Competition!.DraftIds));
                h.Intake.Filing = null;
                host.ServiceTick(h.Drafts.Kernel);
                await PanelTestHarness.Signal(host.CurrentFiling!, "pending intake resumed");
                Assert.Equal(request.RequestKey, h.Intake.Requests.Last().RequestKey);
            }
            h.Policy = h.Policy with { BoardFillMode = ConductorBoardFillMode.Shadow };
            host.ServiceTick(h.Drafts.Kernel);
            var stored = h.Drafts.Store.ReadAll();
            var attempt = stored.Single(row => row.Id == request.DraftId).Filings!.Last();
            var filed = Assert.Single(h.FilingEvents(), line => line.Contains("result=filed", StringComparison.Ordinal));
            using var receipt = JsonDocument.Parse(filed);
            return (highDraft, stored.SingleOrDefault(row => row.Id == otherDraft?.Id), request, attempt,
                receipt.RootElement.GetProperty("detail").GetString()!);
        }
        finally { host.Stop(); }
    }

    [Theory]
    [InlineData("Follow-up slices: remaining work", "slice")]
    [InlineData("## Follow-up slices\nRemaining work", "slice")]
    [InlineData("follow-up slices: remaining work", "full")]
    [InlineData(" Follow-up slices: remaining work", "full")]
    [InlineData("No remaining work", "full")]
    public void Draft_marker_determines_filed_coverage(string suffix, string coverage)
    {
        using var h = new BoardFillFilingTestFixture();
        File.AppendAllText(h.Drafts.DraftPath, "\n" + suffix);
        var draft = h.Assessed();
        Assert.Equal("filed", h.Host.AttemptFiling(draft.Id).Result);
        var request = Assert.Single(h.Intake.Requests);
        Assert.Equal(coverage, request.Coverage);
        Assert.Equal(coverage, request.Arguments[6]);
    }

    [Fact]
    public async Task Held_intake_does_not_block_ticks_and_only_one_filing_is_in_flight()
    {
        using var h = new BoardFillFilingTestFixture();
        h.Assessed();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Intake.Filing = _ =>
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
            return new("filed", "aaaaaaaa1111", "held stdout", "", 0);
        };
        try
        {
            h.Host.ServiceTick(h.Drafts.Kernel);
            await PanelTestHarness.Signal(entered.Task, "intake entered its gate");
            var filing = h.Host.CurrentFiling!;
            h.Host.ServiceTick(h.Drafts.Kernel);
            Assert.Same(filing, h.Host.CurrentFiling);
            Assert.False(filing.IsCompleted); // The unreleased gate, not elapsed time, determines this state.
            Assert.Single(h.Intake.Requests);
            Assert.Empty(h.FilingEvents());
            release.SetResult();
            await PanelTestHarness.Signal(filing, "released filing completed");
            h.Host.ServiceTick(h.Drafts.Kernel);
            Assert.Null(h.Host.CurrentFiling);
            Assert.Single(h.FilingEvents());
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void Daily_cap_counts_only_new_filings_on_the_injected_utc_date(int? cap)
    {
        using var h = new BoardFillFilingTestFixture();
        h.Policy = h.Policy with { BoardFillMaxDraftsPerDay = cap };
        var first = h.Assessed();
        Assert.Equal("filed", h.Host.AttemptFiling(first.Id).Result);
        h.Drafts.Item = h.Drafts.Item with { Id = Guid.NewGuid().ToString("N") };
        var second = h.Assessed();
        if (cap is null)
        {
            Assert.Equal("filed", h.Host.AttemptFiling(second.Id).Result);
            Assert.Equal(2, h.Intake.Requests.Count);
            Assert.Equal(2, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
            return;
        }
        Assert.Equal("daily-cap-reached", h.Host.AttemptFiling(second.Id).Reason);
        Assert.Single(h.Intake.Requests);
        // An offset on the same UTC date does not replenish the cap.
        h.Drafts.Clock.UtcNow = h.Drafts.Clock.UtcNow.ToOffset(TimeSpan.FromHours(-6));
        Assert.Equal(1, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
        h.Drafts.Clock.UtcNow = h.Drafts.Clock.UtcNow.AddDays(1);
        Assert.Equal(0, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
        Assert.Equal("filed", h.Host.AttemptFiling(second.Id).Result);
        Assert.Equal(2, h.Intake.Requests.Count);
        Assert.Equal(1, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
    }

    [Fact]
    public async Task Uncapped_tick_starts_another_filing_after_a_prior_filing()
    {
        using var h = new BoardFillFilingTestFixture();
        h.Policy = h.Policy with { BoardFillMaxDraftsPerDay = null };
        Assert.Equal("filed", h.Host.AttemptFiling(h.Assessed().Id).Result);
        h.Drafts.Item = h.Drafts.Item with { Id = Guid.NewGuid().ToString("N") };
        var second = h.Assessed();
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.NotNull(h.Host.CurrentFiling);
        await PanelTestHarness.Signal(h.Host.CurrentFiling, "uncapped second filing completed");
        Assert.Equal(2, h.Intake.Requests.Count);
        Assert.Equal("filed", Assert.Single(h.Drafts.Store.ReadAll()
            .Single(round => round.Id == second.Id).Filings!).Result);
        Assert.Equal(2, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
    }

    [Fact]
    public void File_uses_exact_keyed_intake_and_second_attempt_replays_receipt()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        var first = h.Host.AttemptFiling(draft.Id);
        // New-goal admission limits do not block reading the already-completed receipt.
        h.Board = new(100, new HashSet<string> { draft.BacklogItemId });
        var replay = h.Host.AttemptFiling(draft.Id);
        var request = Assert.Single(h.Intake.Requests);
        Assert.Equal(new[] { "goal", "--brief-file", h.Drafts.DraftPath, "--backlog-item", draft.BacklogItemId,
            "--backlog-coverage", "full", "--request-key", "board-fill-" + draft.Id }, request.Arguments);
        Assert.Equal("filed", first.Result);
        Assert.Equal("replayed", replay.Result);
        Assert.Equal(first.GoalId, replay.GoalId);
        Assert.Single(h.Intake.Goals);
        Assert.Equal(1, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
        Assert.Equal("intake stdout", first.Stdout);
        Assert.Equal("intake stderr", first.Stderr);
        Assert.Equal(2, Assert.Single(h.Drafts.Store.ReadAll()).Filings!.Count);
    }

    [Theory]
    [InlineData(ConductorBoardFillMode.Shadow)]
    [InlineData(ConductorBoardFillMode.Off)]
    public void Shadow_and_off_do_not_attempt_filing(ConductorBoardFillMode mode)
    {
        using var h = new BoardFillFilingTestFixture();
        h.Assessed();
        h.Policy = h.Policy with { BoardFillMode = mode };
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.Null(h.Host.CurrentFiling);
        Assert.Empty(h.Intake.Requests);
        Assert.Null(Assert.Single(h.Drafts.Store.ReadAll()).Filings);
        Assert.Empty(h.FilingEvents());
    }

    [Fact]
    public void Prerequisite_added_after_assessment_refuses_filing_as_dependency_changed()
    {
        using var h = new BoardFillFilingTestFixture();
        Assert.Empty(h.Drafts.Item.Dependencies);
        var draft = h.Assessed();
        h.AddPrerequisite("Running");
        Assert.Equal(draft.ChangeStamp, BoardFillReadyItemSelector.ChangeStamp(h.Drafts.Item));

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal("refused", attempt.Result);
        Assert.Equal("not-fileable:dependency-changed", attempt.Reason);
        Assert.True(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
        var stored = Assert.Single(Assert.Single(h.Drafts.Store.ReadAll()).Filings!);
        Assert.Equal(attempt.Id, stored.Id);
        Assert.True(stored.Terminal);
        Assert.Equal("not-fileable:dependency-changed", stored.Reason);

        h.Board = new(h.Policy.BoardFillTargetActiveGoals, new HashSet<string>());
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.Empty(h.Intake.Requests);
        using var receipt = JsonDocument.Parse(Assert.Single(h.FilingEvents()));
        var detail = receipt.RootElement.GetProperty("detail").GetString();
        Assert.Contains("result=refused", detail);
        Assert.Contains("terminal=true reason=not-fileable:dependency-changed", detail);
    }

    [Fact]
    public void Dependency_refusal_allows_redrafting_only_after_landing_and_other_refusals_still_exclude()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.AddPrerequisite("Running");
        Assert.Equal("not-fileable:dependency-changed", h.Host.AttemptFiling(draft.Id).Reason);

        Mcg.AgentOrchestrator.Infrastructure.BacklogItem? SelectItem()
        {
            var item = h.Drafts.Item;
            return BoardFillReadyItemSelector.Select([item], [], h.Drafts.Store.AlreadyDrafted([item]),
                h.Readiness, h.Drafts.Store.ReadAll());
        }

        Assert.Null(SelectItem());
        h.AddPrerequisite("Merged");
        Assert.Equal(draft.ChangeStamp, BoardFillReadyItemSelector.ChangeStamp(h.Drafts.Item));
        Assert.Same(h.Drafts.Item, SelectItem());

        var next = h.Assessed(fileable: false);
        Assert.Equal("not-fileable:changed", h.Host.AttemptFiling(next.Id).Reason);
        Assert.Null(SelectItem());
    }

    [Fact]
    public void Closing_item_during_board_read_prevents_intake()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.BeforeBoard = () => h.Drafts.Item = h.Drafts.Item with { Status = BacklogItemStatus.Done };

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal("refused", attempt.Result);
        Assert.Equal("not-fileable:backlog-changed", attempt.Reason);
        Assert.True(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
    }

    [Fact]
    public void Editing_open_item_during_board_read_prevents_intake()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.BeforeBoard = () => h.Drafts.Item = h.Drafts.Item with { UpdatedAt = h.Drafts.Item.UpdatedAt.AddMinutes(1) };

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal(BacklogItemStatus.Open, h.Drafts.Item.Status);
        Assert.NotEqual(draft.ChangeStamp, BoardFillReadyItemSelector.ChangeStamp(h.Drafts.Item));
        Assert.Equal("refused", attempt.Result);
        Assert.Equal("not-fileable:backlog-changed", attempt.Reason);
        Assert.True(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
    }

    [Fact]
    public void Prerequisite_added_during_board_read_prevents_intake()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.BeforeBoard = () => h.AddPrerequisite("Running");

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal(draft.ChangeStamp, BoardFillReadyItemSelector.ChangeStamp(h.Drafts.Item));
        Assert.Equal("refused", attempt.Result);
        Assert.Equal("not-fileable:dependency-changed", attempt.Reason);
        Assert.True(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
    }

    [Fact]
    public void Final_readiness_fault_refuses_retryably_without_intake()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.BeforeBoard = () => h.Readiness = _ => throw new IOException("Cannot refresh goals");

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal(2, h.ReadinessCalls);
        Assert.Equal("refused", attempt.Result);
        Assert.Equal("dependency-readiness-unavailable", attempt.Reason);
        Assert.False(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
    }

    [Fact]
    public void Closing_item_inside_intake_fails_request_before_goal_creation()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.Intake.BeforeCommit = () => h.Drafts.Item = h.Drafts.Item with { Status = BacklogItemStatus.Done };

        var attempt = h.Host.AttemptFiling(draft.Id);

        var request = Assert.Single(h.Intake.Requests);
        Assert.Empty(h.Intake.Goals);
        Assert.Equal((GoalIntakeRequestStates.Failed, "BOARD_FILL_BACKLOG_CHANGED"), h.Intake.Receipts[request.RequestKey]);
        Assert.Equal("failed", attempt.Intake!.Kind);
        Assert.Equal("refused", attempt.Result);
        Assert.Equal("not-fileable:backlog-changed", attempt.Reason);
        Assert.True(attempt.Terminal);
    }

    [Fact]
    public void Readiness_evaluation_failure_refuses_retryably_without_intake()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.Readiness = _ => throw new IOException("Cannot read goals");

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal("refused", attempt.Result);
        Assert.Equal("dependency-readiness-unavailable", attempt.Reason);
        Assert.False(attempt.Terminal);
        Assert.Empty(h.Intake.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Readiness_allows_filing_when_prerequisites_landed_or_absent(bool landed)
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        if (landed) h.AddPrerequisite("Merged");

        var attempt = h.Host.AttemptFiling(draft.Id);

        Assert.Equal("filed", attempt.Result);
        Assert.Single(h.Intake.Requests);
        Assert.Equal(2, h.ReadinessCalls);
    }

    [Fact]
    public void Replay_of_created_goal_skips_readiness()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.Drafts.Store.BeginFiling(draft.Id, h.Drafts.Clock.UtcNow);
        var created = h.Intake.File(new(draft.Id, h.Drafts.DraftPath, draft.BacklogItemId), default);
        h.Readiness = _ => throw new InvalidOperationException("Unexpected replay evaluation");

        var recovered = h.Host.AttemptFiling(draft.Id);
        var replay = h.Host.AttemptFiling(draft.Id);

        Assert.Equal("filed", recovered.Result);
        Assert.Equal("replayed", recovered.Intake!.Kind);
        Assert.Equal(created.GoalId, recovered.GoalId);
        Assert.Equal("replayed", replay.Result);
        Assert.Equal(created.GoalId, replay.GoalId);
        Assert.Equal(0, h.ReadinessCalls);
    }

    [Fact]
    public void Already_filed_backlog_item_is_retired_on_first_pass_at_target()
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        h.Drafts.Item = h.Drafts.Item with { Status = BacklogItemStatus.Done };
        h.Board = new(h.Policy.BoardFillTargetActiveGoals, new HashSet<string>());

        var first = h.Host.AttemptFiling(draft.Id);
        Assert.Equal("refused", first.Result);
        Assert.Equal("not-fileable:backlog-changed", first.Reason);
        Assert.True(first.Terminal);

        h.Drafts.Clock.UtcNow = h.Drafts.Clock.UtcNow.AddMinutes(2);
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.Null(h.Host.CurrentFiling);
        var stored = Assert.Single(Assert.Single(h.Drafts.Store.ReadAll()).Filings!);
        Assert.Equal(first.Id, stored.Id);
        Assert.True(stored.Terminal);
        Assert.Empty(h.Intake.Requests);
        using var receipt = JsonDocument.Parse(Assert.Single(h.FilingEvents()));
        Assert.Equal("decision", receipt.RootElement.GetProperty("operator").GetString());
    }

    [Fact]
    public void Open_draft_at_target_stays_retryable_and_created_receipt_bypasses_capacity()
    {
        using var open = new BoardFillFilingTestFixture();
        var openDraft = open.Assessed();
        open.Board = new(open.Policy.BoardFillTargetActiveGoals, new HashSet<string>());

        var refusal = open.Host.AttemptFiling(openDraft.Id);
        Assert.Equal("refused", refusal.Result);
        Assert.Equal("target-reached", refusal.Reason);
        Assert.False(refusal.Terminal);
        Assert.Empty(open.Intake.Requests);
        open.Policy = open.Policy with { BoardFillMode = ConductorBoardFillMode.Shadow };
        open.Host.ServiceTick(open.Drafts.Kernel);
        using var receipt = JsonDocument.Parse(Assert.Single(open.FilingEvents()));
        Assert.False(receipt.RootElement.TryGetProperty("operator", out _));

        using var recovery = new BoardFillFilingTestFixture();
        var recoveryDraft = recovery.Assessed();
        var pending = recovery.Drafts.Store.BeginFiling(recoveryDraft.Id, recovery.Drafts.Clock.UtcNow);
        var created = recovery.Intake.File(new(recoveryDraft.Id, recovery.Drafts.DraftPath, recoveryDraft.BacklogItemId), default);
        recovery.Board = new(recovery.Policy.BoardFillTargetActiveGoals, new HashSet<string> { recoveryDraft.BacklogItemId });
        recovery.Policy = recovery.Policy with { BoardFillMaxDraftsPerDay = 0 };
        recovery.Drafts.Item = recovery.Drafts.Item with { UpdatedAt = recovery.Drafts.Item.UpdatedAt.AddMinutes(1) };
        recovery.BeforeBoard = () => throw new InvalidOperationException("Committed replay needs no board read.");

        var filed = recovery.Host.AttemptFiling(recoveryDraft.Id);
        Assert.Equal(pending.Id, filed.Id);
        Assert.Equal("filed", filed.Result);
        Assert.Equal("replayed", filed.Intake!.Kind);
        Assert.Equal(created.GoalId, filed.GoalId);
        Assert.Single(recovery.Intake.Goals);
    }

    [Theory]
    [InlineData("mode", "mode-changed", false)]
    [InlineData("target", "target-reached", false)]
    [InlineData("cap", "daily-cap-reached", false)]
    [InlineData("fileability", "not-fileable:changed", true)]
    [InlineData("head", "stale-head", true)]
    [InlineData("linked", "backlog-linked", true)]
    [InlineData("owner", "not-fileable:owner-gated", true)]
    [InlineData("missing-head", "main-head-unavailable", false)]
    [InlineData("changed-backlog", "not-fileable:backlog-changed", true)]
    [InlineData("missing-draft", "not-fileable:draft-missing", true)]
    public void Immediate_recheck_refuses_without_intake(string fault, string reason, bool terminal)
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed(fileable: fault != "fileability");
        switch (fault)
        {
            case "mode": h.BeforeHead = () => h.Policy = h.Policy with { BoardFillMode = ConductorBoardFillMode.Shadow }; break;
            case "target": h.Board = new(h.Policy.BoardFillTargetActiveGoals, new HashSet<string>()); break;
            case "cap": h.Policy = h.Policy with { BoardFillMaxDraftsPerDay = 0 }; break;
            case "head": h.Head = "moved"; break;
            case "linked":
                h.Board = new(h.Policy.BoardFillTargetActiveGoals, new HashSet<string> { draft.BacklogItemId });
                h.Policy = h.Policy with { BoardFillMaxDraftsPerDay = 0 };
                break;
            case "owner": h.Drafts.Item = h.Drafts.Item with { Tags = "owner-gated" }; break;
            case "missing-head": h.Head = null; break;
            case "changed-backlog": h.Drafts.Item = h.Drafts.Item with { UpdatedAt = h.Drafts.Item.UpdatedAt.AddMinutes(1) }; break;
            case "missing-draft": File.Delete(h.Drafts.DraftPath); break;
        }
        var result = h.Host.AttemptFiling(draft.Id);
        Assert.Equal("refused", result.Result);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(terminal, result.Terminal);
        Assert.Empty(h.Intake.Requests);
        Assert.Equal(fault == "head", Assert.Single(h.Drafts.Store.ReadAll()).StaleHead);
        h.Policy = h.Policy with { BoardFillMode = ConductorBoardFillMode.Shadow };
        h.Host.ServiceTick(h.Drafts.Kernel);
        var json = Assert.Single(h.FilingEvents());
        using var receipt = JsonDocument.Parse(json);
        Assert.Equal($"BOARD_FILL_FILED backlog={draft.BacklogItemId[..8]} draft={draft.Id} result=refused " +
            $"goal=none depends=none terminal={(terminal ? "true" : "false")} reason={reason}",
            receipt.RootElement.GetProperty("detail").GetString());
        if (terminal)
            Assert.Equal("decision", receipt.RootElement.GetProperty("operator").GetString());
        else
            Assert.False(receipt.RootElement.TryGetProperty("operator", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Owner_gated_or_nonfileable_candidates_never_start_an_attempt(bool ownerGated)
    {
        using var h = new BoardFillFilingTestFixture();
        h.Assessed(fileable: ownerGated);
        if (ownerGated) h.Drafts.Item = h.Drafts.Item with { Body = "Requires owner approval" };
        h.Host.ServiceTick(h.Drafts.Kernel);
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.Null(h.Host.CurrentFiling);
        Assert.Empty(h.Intake.Requests);
        Assert.Null(Assert.Single(h.Drafts.Store.ReadAll()).Filings);
        Assert.Empty(h.FilingEvents());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dependencies_apply_after_filing_and_failures_keep_the_goal(bool throws)
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed(scope: new("overlap", [new("bbbbbbbb1111", "scope"), new("cccccccc2222", "scope")]));
        h.Intake.Dependency = id =>
        {
            Assert.Single(h.Intake.Goals); // The dependency seam must run after the intake committed.
            if (id.StartsWith('c'))
            {
                if (throws) throw new InvalidOperationException("dependency fault");
                return new("failed", null, "dep out", "dep err", 7);
            }
            return new("applied", null, "dep success", "", 0);
        };
        var result = h.Host.AttemptFiling(draft.Id);
        Assert.Equal("filed", result.Result);
        Assert.Equal(Assert.Single(h.Intake.Goals).Value, result.GoalId);
        Assert.Equal(2, h.Intake.Dependencies.Count);
        Assert.All(h.Intake.Dependencies, dependency => Assert.Equal(result.GoalId, dependency.Goal));
        Assert.True(result.Dependencies![0].Applied);
        Assert.False(result.Dependencies[1].Applied);
        Assert.Contains(throws ? "dependency fault" : "dep err", result.Dependencies[1].Stderr);
        Assert.Contains("depends=bbbbbbbb terminal=true reason=dependency-failed:cccccccc", BoardFillFiledEvent.Format(draft, result));
        Assert.Equal(2, Assert.Single(h.Drafts.Store.ReadAll()).Filings!.Single().Dependencies!.Count);
        var replay = h.Host.AttemptFiling(draft.Id);
        Assert.Equal("replayed", replay.Result);
        Assert.Equal(result.Reason, replay.Reason);
        Assert.Equal(2, h.Intake.Dependencies.Count);
    }

    [Theory]
    [InlineData("filed", "ok", "aaaaaaaa", "intake stdout", "intake stderr", 0)]
    [InlineData("replayed", "ok", "aaaaaaaa", "replay out", "", 0)]
    [InlineData("refused", "stale-head", "none", "", "", 0)]
    [InlineData("failed", "intake-failed", "none", "failure out", "failure err", 9)]
    public void Each_result_has_one_exact_operator_event_and_retains_outputs(string kind, string reason,
        string goal, string stdout, string stderr, int exitCode)
    {
        using var h = new BoardFillFilingTestFixture();
        var draft = h.Assessed();
        if (kind == "refused") h.Head = "changed";
        if (kind is "failed" or "replayed")
            h.Intake.Filing = _ => new(kind, kind == "replayed" ? "aaaaaaaa1111" : null, stdout, stderr, exitCode);
        var result = h.Host.AttemptFiling(draft.Id);
        h.Policy = h.Policy with { BoardFillMode = ConductorBoardFillMode.Shadow };
        h.Host.ServiceTick(h.Drafts.Kernel);
        h.Host.ServiceTick(h.Drafts.Kernel);
        using var receipt = JsonDocument.Parse(Assert.Single(h.FilingEvents()));
        Assert.Equal($"BOARD_FILL_FILED backlog={draft.BacklogItemId[..8]} draft={draft.Id} result={kind} " +
            $"goal={goal} depends=none terminal=true reason={reason}", receipt.RootElement.GetProperty("detail").GetString());
        Assert.Equal("decision", receipt.RootElement.GetProperty("operator").GetString());
        var stored = Assert.Single(h.Drafts.Store.ReadAll()).Filings!.Single();
        Assert.Equal(stdout, stored.Stdout);
        Assert.Equal(stderr, stored.Stderr);
        Assert.Equal(exitCode, stored.ExitCode);
        Assert.True(stored.Reported);
        Assert.Equal(kind, result.Result);
    }

    [Fact]
    public async Task Intake_exception_is_harvested_and_later_ticks_continue_without_retrying_failed_draft()
    {
        using var h = new BoardFillFilingTestFixture();
        h.Assessed();
        h.Intake.Filing = _ => throw new InvalidOperationException("intake broke");
        h.Host.ServiceTick(h.Drafts.Kernel);
        await PanelTestHarness.Signal(h.Host.CurrentFiling!, "failed filing completed");
        h.Host.ServiceTick(h.Drafts.Kernel);
        h.Host.ServiceTick(h.Drafts.Kernel);
        Assert.Null(h.Host.CurrentFiling);
        Assert.Single(h.Intake.Requests);
        Assert.Single(h.FilingEvents());
        var attempt = Assert.Single(h.Drafts.Store.ReadAll()).Filings!.Single();
        Assert.Equal("failed", attempt.Result);
        Assert.Equal(1, attempt.ExitCode);
        Assert.Contains("intake broke", attempt.Stderr);
        Assert.Equal(0, h.Drafts.Store.FiledOnUtcDay(h.Drafts.Clock.UtcNow));
    }
}
