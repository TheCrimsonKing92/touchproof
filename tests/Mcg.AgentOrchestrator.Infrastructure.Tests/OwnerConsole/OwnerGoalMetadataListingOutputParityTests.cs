using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: the recording store and absent side-store path belong to this test.
public sealed class OwnerGoalMetadataListingOutputParityTests
{
    [Fact]
    public async Task SharedListing_ManyGoals_RendersSameBoardDecisionsAndLandings()
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        var active = Enumerable.Range(1, 12).Select(state.AddActiveGoal).ToArray();
        var activity = new[]
        {
            state.DismissQuestion(active[5], "Keep the existing ordering?"),
            state.DismissQuestion(active[0], "Include the goal title?"),
            state.DismissQuestion(active[11], "Show the current task?")
        };
        for (var index = 13; index <= 18; index++)
        {
            state.AddTerminalGoal(index, GoalStatus.Completed, GoalPromotionFact.CohortProvenance);
            state.AddTerminalGoal(index + 6, GoalStatus.Completed);
            state.AddTerminalGoal(index + 12, GoalStatus.Failed);
            state.AddTerminalGoal(index + 18, GoalStatus.Parked);
        }

        var baseline = await RenderAsync(state, activity, null, token);
        Assert.Equal(5, state.MetadataCalls);
        var shared = await RenderAsync(state, activity, new OwnerGoalMetadataListing(state), token);

        Assert.Equal(baseline, shared);
        Assert.Contains("board | active goals: 12", shared.Board);
        Assert.All(activity, item => Assert.Contains(item.Question!, shared.Decisions));
        Assert.Contains("cohort", shared.Landings);
        Assert.Contains("Undated: 6 landed goals", shared.Landings);
        Assert.Equal(6, state.MetadataCalls);
    }

    private static async Task<(string Board, string Decisions, string Landings)> RenderAsync(
        OwnerGoalMetadataListingStateQueries state, IReadOnlyList<OwnerConsoleActivityItem> activity,
        OwnerGoalMetadataListing? listing, CancellationToken token)
    {
        var output = new OwnerConsoleHarness.FakeOutput();
        using var session = state.Session(output, useReadModel: true, listing);
        var reader = state.ResolutionReader();
        await session.StartAsync(null, token);

        var decisions = new List<string>();
        foreach (var item in activity)
        {
            var resolution = await reader.ReadAsync(item, token, listing);
            Assert.NotNull(resolution);
            decisions.Add(OwnerQuestionResolutionText.Build(resolution, state.Clock.LocalTimeZone));
        }
        var landings = OwnerLandingsPage.Load(state, state.DirectoryPath, state.Clock, "30", listing);
        return (output.Text, string.Join("\n\n", decisions), landings.Text);
    }
}
