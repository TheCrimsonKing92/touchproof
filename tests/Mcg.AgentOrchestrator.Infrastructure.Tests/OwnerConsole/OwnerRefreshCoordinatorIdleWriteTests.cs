using Mcg.AgentOrchestrator.App.OwnerConsole;
using Terminal.Gui.App;

// Parallel-safe: each test owns its headless application, state, clock and writer.
public sealed class OwnerRefreshCoordinatorIdleWriteTests
{
    [Fact]
    public async Task PeriodicOnlyRefresh_MakesNoTimingsWrite()
    {
        using var fixture = new Fixture();

        await fixture.Refresh.RefreshAsync(skipIfBusy: true);

        Assert.Equal(1, fixture.LifecycleReads);
        Assert.Empty(fixture.TimingWrites);
    }

    [Fact]
    public async Task ConductorEventRefresh_MakesOneTimingsWrite()
    {
        using var fixture = new Fixture();

        await fixture.Refresh.RefreshAsync([new(fixture.Clock.Now, "tick", null, "TICK")],
            scope: OwnerConsoleRefreshScope.None);

        Assert.Single(fixture.TimingWrites);
    }

    [Fact]
    public async Task OwnerCommandRefresh_MakesOneTimingsWrite()
    {
        using var fixture = new Fixture();

        await fixture.Refresh.RefreshAsync();

        Assert.Single(fixture.TimingWrites);
    }

    [Fact]
    public async Task ScopeOnlyRefresh_MakesOneTimingsWrite()
    {
        using var fixture = new Fixture();

        await fixture.Refresh.RefreshAsync([], scope: OwnerConsoleRefreshScope.All);

        Assert.Single(fixture.TimingWrites);
    }

    [Fact]
    public async Task EmptyTriggerSet_MakesNoTimingsWrite()
    {
        using var fixture = new Fixture();

        await fixture.Refresh.RefreshAsync([], scope: OwnerConsoleRefreshScope.None);

        Assert.Equal(1, fixture.LifecycleReads);
        Assert.Empty(fixture.TimingWrites);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly IApplication _app = Application.Create();
        private readonly OwnerConsoleFullScreenView _view;
        internal readonly OwnerConsoleTestClock Clock = new();
        internal readonly List<string> TimingWrites = [];
        internal readonly OwnerRefreshCoordinator Refresh;
        internal int LifecycleReads;

        internal Fixture()
        {
            var harness = new OwnerConsoleHarness(Clock);
            var snapshots = new OwnerConsoleRefreshGoalSnapshots(harness.State);
            var builder = new OwnerConsoleViewModelBuilder(harness.State, harness.Questions, harness.Liveness,
                new Epics(), Clock, snapshots: snapshots);
            var controller = OwnerConsoleControllerFactory.Create(harness.Questions, harness.Answers, new Dialogs(),
                harness.State, harness.Tail, harness.Conductor, harness.DigestReport, harness.Digest, Clock);
            _view = new(_app, controller, () => Task.CompletedTask, clock: Clock);
            Refresh = new(Clock, TestContext.Current.CancellationToken, builder, null, snapshots, new(Clock), new(), null,
                (_, _) => { LifecycleReads++; return []; }, () => 0,
                TimingWrites.Add, action => action(), (_, action) => action(), () => _view);
        }

        public void Dispose()
        {
            Refresh.Dispose();
            _view.Dispose();
            _app.Dispose();
        }
    }

    private sealed class Epics : IOwnerGoalEpicLookup
    {
        public Task<string> GetTitleAsync(string id, CancellationToken token) => Task.FromResult(string.Empty);
    }

    private sealed class Dialogs : IOwnerConsoleDialogs
    {
        public Task<bool> ConfirmAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
        public Task<string?> PromptTextAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
        public Task ShowTextAsync(string title, string text) => throw new InvalidOperationException("Unexpected dialog.");
    }
}
