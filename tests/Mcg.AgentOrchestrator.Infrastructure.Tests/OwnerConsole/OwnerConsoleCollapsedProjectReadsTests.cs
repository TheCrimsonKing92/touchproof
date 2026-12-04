using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each instance owns its database paths and conductor lease directory.
public sealed class OwnerConsoleCollapsedProjectReadsTests : IDisposable
{
    private const string LaunchGoal = "11111111-home";
    private const string BetaGoal = "22222222-beta";
    private readonly string _root = Directory.CreateTempSubdirectory("owner-collapsed-reads-").FullName;
    private readonly TimeProvider _clock = new OwnerConsoleTestClock();
    private readonly List<OwnerConsoleBoardProject> _projects = [];
    private readonly Dictionary<string, CountingOwnerConsoleStateQueries> _queries = new(StringComparer.OrdinalIgnoreCase);
    private readonly OwnerConsoleViewModel _own = new(new(ConductorLiveness.NotRunning, 0, 0, 0, null, 0),
        [], [new("11111111", "", "Launch goal", "Active", "working", null, LaunchGoal)], []);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compose_CollapsedNonLaunchProjects_SkipsReadersAndQueries(bool force)
    {
        await AddProjectAsync("home", LaunchGoal);
        var beta = await AddProjectAsync("beta", BetaGoal);
        var gamma = await AddProjectAsync("gamma", "33333333-gamma");
        var alpha = await AddProjectAsync("alpha", "44444444-alpha");
        var delta = await AddProjectAsync("delta", "55555555-delta");
        using var lease = ConductorLoopLease.Acquire(beta.OrchestratorDirectory!);
        using var source = CreateSource();
        var collapse = new OwnerConsoleBoardCollapse();
        collapse.Toggle("BETA");
        collapse.Toggle("gamma");

        var model = OwnerConsoleBoardSection.Arrange(await source.ComposeAsync(_own, Token, force, collapse.Snapshot()));

        foreach (var project in new[] { beta, gamma })
        {
            Assert.Equal((0, 0, 0, 0), Counts(project));
            var header = Assert.Single(model.Board, row => row.Project == project.Name);
            Assert.True(header.IsDiagnostic);
            Assert.True(header.Collapsed);
            Assert.Equal(project == beta ? "idle" : "stopped", header.State);
            Assert.Contains("last landed never", header.Title);
            Assert.Contains(header, model.Board.Take(OwnerConsoleBoardSection.DisplayedRowCount(model.Board, true)));
        }
        foreach (var project in new[] { alpha, delta })
        {
            var (opens, metadata, board, goals) = Counts(project);
            Assert.Equal(1, opens);
            Assert.True(metadata > 0);
            Assert.True(board > 0);
            Assert.True(goals > 0);
            Assert.Single(GoalRows(model, project.Name));
        }
        Assert.Equal(3, source.RetainedProjects); // Two expanded projects and the launch project.
    }

    [Fact]
    public async Task Compose_CollapseThenExpand_ReleasesReaderAndRestoresRows()
    {
        var home = await AddProjectAsync("home", LaunchGoal);
        var beta = await AddProjectAsync("beta", BetaGoal, _clock.GetUtcNow().AddHours(-2));
        using var source = CreateSource();
        var collapse = new OwnerConsoleBoardCollapse();
        var initial = await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot());
        var launch = Assert.Single(GoalRows(initial, "home"));
        Assert.Equal(LaunchGoal, launch.GoalId);
        Assert.Equal(BetaGoal, Assert.Single(GoalRows(initial, "beta")).GoalId);
        Assert.Equal("stopped", Assert.Single(initial.Board, row => row.Project == "beta" && row.IsDiagnostic).State);
        Assert.Equal(2, source.RetainedProjects);
        var betaReads = Counts(beta);
        var launchReads = Counts(home);
        using var lease = ConductorLoopLease.Acquire(beta.OrchestratorDirectory!);

        collapse.Toggle("beta");
        collapse.Toggle("home");
        var collapsed = await source.ComposeAsync(_own, Token, force: true, collapsed: collapse.Snapshot());

        Assert.Empty(GoalRows(collapsed, "beta"));
        var header = Assert.Single(collapsed.Board, row => row.Project == "beta");
        Assert.True(header.Collapsed);
        Assert.True(header.IsDiagnostic);
        Assert.Equal("running", header.State);
        Assert.Equal("beta · conductor running · 1 active · last landed 2h", header.Title);
        Assert.Equal(launch, Assert.Single(GoalRows(collapsed, "home")));
        Assert.True(Counts(home).Metadata > launchReads.Metadata);
        Assert.Equal(betaReads, Counts(beta));
        Assert.Equal(1, source.RetainedProjects);

        collapse.Toggle("beta");
        Assert.False(Assert.Single(collapse.Apply(collapsed).Board, row => row.Project == "beta").Collapsed);
        var expanded = await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot());

        Assert.Equal(BetaGoal, Assert.Single(GoalRows(expanded, "beta")).GoalId);
        Assert.False(Assert.Single(expanded.Board, row => row.Project == "beta" && row.IsDiagnostic).Collapsed);
        Assert.Equal(launch, Assert.Single(GoalRows(expanded, "home")));
        Assert.Equal(betaReads.Opens + 1, Counts(beta).Opens);
        Assert.True(Counts(beta).Board > betaReads.Board);
        Assert.Equal(2, source.RetainedProjects);
    }

    [Fact]
    public async Task HasLanded_CollapsedProjects_UsesComposedLandedTimeWithoutReads()
    {
        var landed = _clock.GetUtcNow().AddHours(-2);
        var home = await AddProjectAsync("home", LaunchGoal, landed);
        var beta = await AddProjectAsync("beta", BetaGoal, landed);
        var gamma = await AddProjectAsync("gamma", "33333333-gamma", landed);
        using var source = CreateSource();
        var collapse = new OwnerConsoleBoardCollapse();
        collapse.Toggle("gamma");
        await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot());
        var betaReads = Counts(beta);
        Assert.True(betaReads.Metadata > 0);

        collapse.Toggle("BETA");
        collapse.Toggle("home");
        await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot());
        var retained = source.RetainedProjects;
        Assert.Equal(1, retained);

        Assert.False(await source.HasLandedAsync(gamma, Token));
        Assert.True(await source.HasLandedAsync(beta, Token));
        Assert.True(await source.HasLandedAsync(home, Token));
        Assert.Equal((0, 0, 0, 0), Counts(gamma));
        Assert.Equal(betaReads, Counts(beta));
        Assert.Equal(retained, source.RetainedProjects);
    }

    [Fact]
    public async Task Compose_ScopeChangesToSingleProject_ShowsRowsDespiteSavedCollapse()
    {
        await AddProjectAsync("home", LaunchGoal);
        var beta = await AddProjectAsync("beta", BetaGoal, _clock.GetUtcNow().AddHours(-2));
        using var source = CreateSource();
        var collapse = new OwnerConsoleBoardCollapse();
        collapse.Toggle("beta");

        Assert.Empty(GoalRows(await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot()), "beta"));
        Assert.True(source.HandleScope("beta").Changed);
        var single = await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot());

        Assert.Equal(BetaGoal, Assert.Single(single.Board).GoalId);
        Assert.True(await source.HasLandedAsync(beta, Token));
        Assert.Equal(1, Counts(beta).Opens);
        Assert.True(source.HandleScope("all").Changed);
        Assert.Empty(GoalRows(await source.ComposeAsync(_own, Token, collapsed: collapse.Snapshot()), "beta"));
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);

    private OwnerConsoleBoardSource CreateSource() => new("home", OwnerConsoleProjectScope.All, () => _projects, _clock,
        stateQueries: path => _queries[path].CreateReader());

    private (int Opens, int Metadata, int Board, int Goals) Counts(OwnerConsoleBoardProject project)
    {
        var queries = _queries[project.StatePath];
        return (queries.ReaderRequests, queries.MetadataReads, queries.BoardReads, queries.GoalReads);
    }

    private static IEnumerable<OwnerConsoleBoardRow> GoalRows(OwnerConsoleViewModel board, string project) =>
        board.Board.Where(row => row.Project == project && !row.IsDiagnostic);

    private async Task<OwnerConsoleBoardProject> AddProjectAsync(string name, string goalId, DateTimeOffset? landed = null)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var statePath = Path.Combine(directory, "state.db");
        var conductPath = Path.Combine(directory, "conduct.jsonl");
        File.WriteAllText(Path.Combine(directory, "acceptance-manifest.json"), "{}");
        new ConductEventLogWriter(conductPath).Append("loop-start", null, "fixture conductor started");
        StateDbMigrations.EnsureUpToDate(statePath);
        var kernel = new AgentOrchestratorKernel();
        kernel.CreateGoal(new GoalId(goalId), name + " goal", [new(TaskId.New(), "Build", AgentRole.Developer)]);
        var state = new SqliteOrchestratorStateRepository(statePath);
        await state.SaveAsync(kernel, Token);
        if (landed is { } at)
            await state.RecordPromotionFactsAsync([new(goalId, new('a', 40), new('b', 40), new('c', 40),
                at, GoalPromotionFact.SoloProvenance)], Token);
        var project = new OwnerConsoleBoardProject(name, statePath, Path.Combine(directory, "portfolio.db"),
            OrchestratorDirectory: directory, ConductEventsLogPath: conductPath);
        _projects.Add(project);
        _queries.Add(statePath, new(statePath));
        return project;
    }
}
