using Mcg.AgentOrchestrator.App.OwnerConsole;
using Terminal.Gui.Input;

// Parallel-safe: fixed input instants; no shared state or clock mutation.
public sealed class OwnerConsoleActivityRowsTests
{
    [Fact]
    public void Build_TwoLocalDates_LabelsEachDayAndPreservesItemIndices()
    {
        OwnerConsoleActivityItem[] items = [Item(18, 0, 1, 0), Item(18, 0, 0, 30), Item(17, 23, 59, 30)];

        var rows = OwnerConsoleActivityRows.Build(items);

        Assert.Equal(new[] { "-- Sun 2026-10-18 --", OwnerActivityLinePresentation.Line(items[0]),
            OwnerActivityLinePresentation.Line(items[1]), "-- Sat 2026-10-17 --", OwnerActivityLinePresentation.Line(items[2]) },
            rows.Select(row => row.Text));
        Assert.Equal(new int?[] { null, 0, 1, null, 2 }, rows.Select(row => row.ItemIndex));
    }

    [Fact]
    public void Build_ThreeLocalDates_KeepsDayOrderAndStableUniqueKeys()
    {
        OwnerConsoleActivityItem[] items = [Item(18, 12, 0, 0), Item(17, 12, 0, 0), Item(16, 12, 0, 0)];
        var rows = OwnerConsoleActivityRows.Build(items);
        var separators = rows.Where(row => row.ItemIndex is null).ToArray();

        Assert.Equal(new[] { "-- Sun 2026-10-18 --", "-- Sat 2026-10-17 --", "-- Fri 2026-10-16 --" },
            separators.Select(row => row.Text));
        Assert.All(separators, row => Assert.Equal("day-separator", row.Key.Kind));
        Assert.Equal(rows.Count, rows.Select(row => row.Key).Distinct().Count());
        var refreshed = OwnerConsoleActivityRows.Build([Item(18, 13, 0, 0), .. items]);
        Assert.Equal(separators.Select(row => row.Key),
            refreshed.Where(row => row.ItemIndex is null).Select(row => row.Key));
        Assert.Equal(refreshed.Count, refreshed.Select(row => row.Key).Distinct().Count());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    public void Build_SingleLocalDate_MatchesExistingLinesIndicesAndKeys(int count)
    {
        var latest = Item(18, 12, 0, 0);
        var items = Enumerable.Range(0, count)
            .Select(index => latest with { Timestamp = latest.Timestamp.AddSeconds(-index) }).ToArray();
        var keys = OwnerConsoleActivityFollow.Keys(items);

        var rows = OwnerConsoleActivityRows.Build(items);

        Assert.Equal(items.Length, rows.Count);
        for (var index = 0; index < items.Length; index++)
        {
            Assert.Equal(OwnerActivityLinePresentation.Line(items[index]), rows[index].Text);
            Assert.Equal(index, rows[index].ItemIndex);
            Assert.Equal(keys[index], rows[index].Key);
        }
        Assert.DoesNotContain(rows, row => row.Key.Kind == "day-separator");
    }

    private static OwnerConsoleActivityItem Item(int day, int hour, int minute, int second)
    {
        var local = new DateTime(2026, 10, day, hour, minute, second, DateTimeKind.Unspecified);
        return new(new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)),
            "acceptance", "outcome", "11111111", "result=passed", Phrase: "Search passed");
    }

    [Fact]
    public void Build_ElevenEventFrame_DefaultShowsOnlyFourOutcomes()
    {
        var time = Item(18, 12, 0, 0).Timestamp;
        const string goal = "11111111";
        OwnerConductEvent[] events =
        [
            new(time, "goal-lifecycle", goal, "TaskDispatched role=Author"),
            new(time.AddSeconds(1), "goal-lifecycle", goal, "TaskCompleted role=Author"),
            new(time.AddSeconds(2), "goal-lifecycle", goal, "TaskDispatched role=Planner"),
            new(time.AddSeconds(3), "goal-lifecycle", goal, "TaskCompleted role=Planner"),
            new(time.AddSeconds(4), "goal-lifecycle", goal, "TaskDispatched role=Developer"),
            new(time.AddSeconds(5), "goal-lifecycle", goal, "TaskCompleted role=Developer"),
            new(time.AddSeconds(6), "goal-lifecycle", goal, "TaskFailed role=Tester"),
            new(time.AddSeconds(7), "goal-lifecycle", goal, "TaskDispatched role=Developer"),
            new(time.AddSeconds(8), "acceptance", goal, "result=passed"),
            new(time.AddSeconds(9), "loop-relaunch", goal, "LOOP_RELAUNCH_SCHEDULED"),
            new(time.AddSeconds(10), "loop-handoff", null, "LOOP_HANDOFF_FAILED phase=restart continuing=true reason=publish_failed")
        ];
        var items = OwnerActivityNarrator.Narrate(events, _ => "Search");
        Assert.Equal(11, items.Count);

        var outcomes = OwnerConsoleActivityRows.Build(items);
        var all = OwnerConsoleActivityRows.Build(items, view: default(OwnerConsoleActivityView).Toggled);

        Assert.Equal(new[] { events[10], events[9], events[8], events[6] },
            outcomes.Select(row => Assert.Single(items[row.ItemIndex!.Value].Evidence!)));
        Assert.All(outcomes, row => Assert.False(OwnerConsoleActivityView.IsRoutine(items[row.ItemIndex!.Value])));
        Assert.Equal(events.Reverse(), all.Select(row => Assert.Single(items[row.ItemIndex!.Value].Evidence!)));
    }

    [Fact]
    public void Build_ProviderHoldsAndGoalPrefix_UseSourceAndSearchAcrossViews()
    {
        var time = Item(18, 12, 0, 0).Timestamp;
        var routineHold = new OwnerConductEvent(time.AddDays(-1), "provider-hold-check", null,
            "diagnosis=last%20confirmed%3A%20usage-exhausted binding=openai::<provider-default>");
        var signInHold = new OwnerConductEvent(time, "provider-hold-check", null,
            "diagnosis=last%20confirmed%3A%20authentication-required binding=openai::<provider-default>");
        const string goal = "11111111";
        var start = new OwnerConductEvent(time.AddSeconds(1), "goal-lifecycle", goal, "TaskDispatched role=Developer");
        var pass = new OwnerConductEvent(time.AddSeconds(2), "goal-lifecycle", goal, "TaskCompleted role=Developer");
        var other = new OwnerConductEvent(time.AddSeconds(3), "goal-lifecycle", "22222222", "TaskDispatched role=Developer");
        var items = OwnerActivityNarrator.Narrate([routineHold, signInHold, start, pass, other], _ => "Search")
            .Select(item => item with { SignInProvider = null }).ToArray();
        Assert.Null(OwnerProviderHoldNarration.SignInProvider(routineHold));
        Assert.Equal("openai", OwnerProviderHoldNarration.SignInProvider(signInHold));
        Assert.Equal(5, items.Length);
        var allEvents = default(OwnerConsoleActivityView).Toggled;

        var outcome = Assert.Single(OwnerConsoleActivityRows.Build(items));
        var signInItem = items[outcome.ItemIndex!.Value];
        Assert.Equal(signInHold, Assert.Single(signInItem.Evidence!));
        Assert.False(OwnerConsoleActivityView.IsRoutine(signInItem));
        var all = OwnerConsoleActivityRows.Build(items, view: allEvents);
        Assert.Equal(new[] { other, pass, start, signInHold, routineHold }, all.Where(row => row.ItemIndex.HasValue)
            .Select(row => Assert.Single(items[row.ItemIndex!.Value].Evidence!)));
        Assert.Equal(2, all.Count(row => row.ItemIndex is null));

        var filtered = OwnerConsoleActivityRows.Build(items, goal);
        Assert.Equal(new[] { pass, start }, filtered.Select(row => Assert.Single(items[row.ItemIndex!.Value].Evidence!)));
        Assert.Equal(filtered.ToArray(), OwnerConsoleActivityRows.Build(items, goal, allEvents).ToArray());
    }

    [Fact]
    public async Task ToggleView_RetainedHoldResolutionKeepsSelectionAndFollowKey()
    {
        var time = Item(18, 12, 0, 0).Timestamp;
        const string goal = "11111111";
        var items = OwnerActivityNarrator.Narrate([
            new(time, "goal-escalation", goal, "ownerless-hold-stalled heldForSeconds=300 blocker=waiting_for_approval"),
            new(time.AddSeconds(1), "goal-lifecycle", goal, "TaskDispatched role=Developer"),
            new(time.AddSeconds(2), "goal-lifecycle", "22222222", "TaskCompleted role=Planner")
        ], _ => "Search");
        using var scene = new OwnerConsoleActivityOutcomeTests.Scene();
        var model = OwnerConsoleSettingsTestContext.Model() with { Activity = [.. items] };
        scene.View.Render(model);
        var pane = scene.View.ActivityModel;
        var outcome = pane.Rows[0];
        var selectedItem = model.Activity[outcome.ItemIndex!.Value];
        Assert.Equal("Moving again: Search", selectedItem.Phrase);
        pane.Inspect(0);

        await scene.View.HandleKeyAsync(new Key(':'));
        scene.View.CommandLine.Text = ":outcomes";
        await scene.View.HandleKeyAsync(Key.Enter);

        Assert.False(pane.Following);
        Assert.Equal(1, pane.List.SelectedItem);
        var selected = pane.Rows[pane.List.SelectedItem!.Value];
        Assert.Equal(outcome.ItemIndex, selected.ItemIndex);
        Assert.Equal(outcome.Key, selected.Key);
        Assert.Same(selectedItem, model.Activity[selected.ItemIndex!.Value]);
        var started = Assert.Single(pane.Rows.Where(row => row.Text.Contains("Developer started on Search")));
        Assert.NotEqual(outcome.Key, started.Key);
    }
}
