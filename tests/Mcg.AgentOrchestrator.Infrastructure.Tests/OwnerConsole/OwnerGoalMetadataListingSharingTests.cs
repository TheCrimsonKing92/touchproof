using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each test owns its recording store and absent side-store path.
public sealed class OwnerGoalMetadataListingSharingTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshDecisionsAndLandings_UnchangedStore_IssueOneListing(bool useReadModel)
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        var activity = Enumerable.Range(1, 3).Select(index =>
            state.DismissQuestion(state.AddActiveGoal(index), $"Question {index}?")).ToArray();
        state.AddTerminalGoal(4, GoalStatus.Completed, GoalPromotionFact.SoloProvenance);
        var listing = new OwnerGoalMetadataListing(state);
        var output = new OwnerConsoleHarness.FakeOutput();
        using var session = state.Session(output, useReadModel, listing);
        var resolutions = state.ResolutionReader();

        Assert.Equal(0, state.MetadataCalls);
        await session.StartAsync(null, token);
        Assert.Contains("board | active goals: 3", output.Text);
        Assert.Equal(1, state.MetadataCalls);
        foreach (var item in activity)
        {
            var resolution = await resolutions.ReadAsync(item, token, listing);
            Assert.NotNull(resolution);
            Assert.Equal(item.OwnerQuestionId, resolution.Id);
        }
        Assert.Contains("Historical goal 4", OwnerLandingsPage.Load(state, state.DirectoryPath, state.Clock, "30", listing).Text);

        Assert.Equal(1, state.MetadataCalls);
        Assert.Equal(0, state.BoardRowCalls);
    }

    [Fact]
    public async Task BoardRefresh_UnchangedStore_ListsOnceOnEveryRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        state.AddActiveGoal(1);
        var output = new OwnerConsoleHarness.FakeOutput();
        using var session = state.Session(output, useReadModel: true);

        await session.HandleCommandAsync("board", token);
        Assert.Contains("board | active goals: 1", output.Text);
        Assert.Equal(1, state.MetadataCalls);
        var secondOutputStart = output.Text.Length;
        await session.HandleCommandAsync("board", token);

        Assert.Contains("board | active goals: 1", output.Text[secondOutputStart..]);
        Assert.Equal(2, state.MetadataCalls);
    }

    [Fact]
    public async Task BoardRefresh_UnparkedGoal_ShowsTheChangedRowOnSecondRefresh()
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        var goal = state.AddActiveGoal(1);
        state.SetParked(goal.Id, parked: true);
        var output = new OwnerConsoleHarness.FakeOutput();
        using var session = state.Session(output, useReadModel: true);

        await session.HandleCommandAsync("board", token);
        Assert.Contains("board | active goals: 0", output.Text);
        Assert.DoesNotContain("00000001 | Active goal 1", output.Text);
        var secondOutputStart = output.Text.Length;

        state.SetParked(goal.Id, parked: false);
        await session.HandleCommandAsync("board", token);

        Assert.Contains("board | active goals: 1", output.Text[secondOutputStart..]);
        Assert.Contains("00000001 | Active goal 1 | Active", output.Text[secondOutputStart..]);
        Assert.Equal(2, state.MetadataCalls);
    }

    [Fact]
    public async Task FullScreenStandaloneDecisionsAndLandings_EachOperationListsOnce()
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        var activity = state.DismissQuestion(state.AddActiveGoal(1), "Keep the current result?");
        state.AddTerminalGoal(2, GoalStatus.Completed, GoalPromotionFact.SoloProvenance);
        var (resolutions, loadLandings) = OwnerConsoleVerb.CreateStandaloneMetadataReaders(state,
            state.DirectoryPath, state.DirectoryPath, state.DirectoryPath, state.Clock);
        var harness = new OwnerConsoleHarness(state.Clock);
        var dialogs = new OwnerQuestionResolutionDialogTests.CapturingDialogs();
        using var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers, dialogs,
            state, harness.Tail, harness.Conductor, harness.DigestReport, harness.Digest, state.Clock,
            resolutions: resolutions, landings: loadLandings);

        Assert.Equal(0, state.MetadataCalls);
        for (var iteration = 0; iteration < 2; iteration++)
        {
            await controller.ShowActivityMeaningAsync(activity, cancellationToken: token);
            Assert.Equal(2 * iteration + 1, state.MetadataCalls);
            var (decisionTitle, decisionText) = Assert.Single(dialogs.Texts);
            Assert.Equal("What this means", decisionTitle);
            Assert.Contains(activity.Question!, decisionText);
            dialogs.Texts.Clear();

            await controller.RunCommandAsync("landings 30", cancellationToken: token);
            Assert.Equal(2 * iteration + 2, state.MetadataCalls);
            var (landingsTitle, landingsText) = Assert.Single(dialogs.Texts);
            Assert.Equal("Landings", landingsTitle);
            Assert.Contains("Historical goal 2", landingsText);
            dialogs.Texts.Clear();
        }
    }

    [Fact]
    public async Task Listing_OverlappingConsumers_ShareTheInFlightRead()
    {
        var token = TestContext.Current.CancellationToken;
        var state = new OwnerGoalMetadataListingStateQueries();
        var goal = state.AddActiveGoal(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        state.OnList = async rows =>
        {
            await release.Task.WaitAsync(token);
            return rows;
        };
        var listing = new OwnerGoalMetadataListing(state);

        var first = listing.ListAsync(token);
        var second = listing.ListAsync(token);
        release.SetResult();
        var rows = await first;

        Assert.Equal(goal.Id.Value, Assert.Single(rows).Id);
        Assert.Same(rows, await second);
        Assert.Equal(1, state.MetadataCalls);
    }

    [Fact]
    public async Task Listing_CancelledLoad_IsRetriedOnlyInTheNextScope()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancelledRead = CancellationTokenSource.CreateLinkedTokenSource(token);
        var state = new OwnerGoalMetadataListingStateQueries();
        state.AddActiveGoal(1);
        var listing = new OwnerGoalMetadataListing(state);
        state.OnList = rows =>
        {
            cancelledRead.Cancel();
            return Task.FromResult(rows);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing.ListAsync(cancelledRead.Token));
        state.OnList = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing.ListAsync(token));
        Assert.Equal(1, state.MetadataCalls);

        Assert.Single(await new OwnerGoalMetadataListing(state).ListAsync(token));
        Assert.Equal(2, state.MetadataCalls);
    }
}
