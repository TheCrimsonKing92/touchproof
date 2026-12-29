using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using GitLaunches = ProspectiveEvidenceGateResolverClassLineageTests.GitLaunches;

// Parallel-safe: fixture-local worktrees and counters, async-local launch windows.
public sealed class PreReviewCandidateShaAccessorTests
{
    [Theory]
    [InlineData("clean")]
    [InlineData("missing")]
    [InlineData("unborn")]
    public void CandidateReadSkipsPlanningHistoryAndEvidence(string state)
    {
        using var fixture = new Fixture();
        var goal = state == "missing" ? fixture.NewGoal() : fixture.Goal;
        if (state == "unborn")
            fixture.Git("symbolic-ref", "HEAD", "refs/heads/never-born");

        var expected = state == "clean" ? fixture.Head : null;
        var driver = fixture.Driver;
        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();

        string? candidate;
        string[] candidateCommands;
        using (var launches = new GitLaunches())
        {
            candidate = driver.GetPreReviewCandidateSha(goal);
            candidateCommands = launches.Commands;
        }
        Assert.Equal(expected, candidate);
        Assert.Equal(0, fixture.PlannerCalls);
        Assert.Empty(fixture.Operations);

        if (state == "unborn")
        {
            var error = Assert.Throws<InvalidOperationException>(() => driver.GetPreReviewEvidenceContext(goal));
            Assert.StartsWith("git changed-file discovery failed", error.Message);
            return;
        }

        using var full = new GitLaunches();
        Assert.Equal(candidate, driver.GetPreReviewEvidenceContext(goal).CandidateSha);
        var fullCommands = full.Commands;
        Assert.True(candidateCommands.Length <= fullCommands.Length);
        Assert.Empty(candidateCommands.Except(fullCommands, StringComparer.Ordinal));
    }

    [Fact]
    public void FullReadStillPlansAndReadsHistory()
    {
        using var fixture = new Fixture();
        var driver = fixture.Driver;
        using var tick = driver.BeginTestImpactPlanTick();
        driver.BeginTick();
        var head = fixture.Head;
        var context = driver.GetPreReviewEvidenceContext(fixture.Goal);
        Assert.Equal(1, fixture.PlannerCalls);
        Assert.Equal(new[] { "build", "cost-history" }, fixture.Operations);
        Assert.Equal(head, context.CandidateSha);
        Assert.Equal(new RecoveryFailureSourceVerdictMemo.RevisionPair(head, fixture.Main), context.FailureSourceRevisions);
        Assert.Empty(context.SelectedFocusedTests);
        Assert.False(context.MappingNeedsInput);
        Assert.True(context.NoApplicableTests);
    }

    [Fact]
    public void TestBindingReadsOncePerCallAndPreservesDefault()
    {
        var goal = CreateGoal(new AgentOrchestratorKernel());
        var calls = 0;
        var driver = ConductorDriverTests.MakeDriver(getPreReviewEvidenceContext: current =>
        {
            Assert.Same(goal, current);
            calls++;
            return ConductorDriverTests.NoPreReviewContext("fixed");
        });
        Assert.Equal("fixed", driver.GetPreReviewCandidateSha(goal));
        Assert.Equal(1, calls);
        Assert.Equal("fixed", driver.GetPreReviewCandidateSha(goal));
        Assert.Equal(2, calls);
        Assert.Equal("test-constructor-candidate", ConductorDriverTests.MakeDriver().GetPreReviewCandidateSha(goal));
    }

    [Fact]
    public void ReadsAdvancedHeadWithinSameTick()
    {
        using var fixture = new Fixture();
        using var tick = fixture.Driver.BeginTestImpactPlanTick();
        fixture.Driver.BeginTick();
        var first = fixture.Driver.GetPreReviewCandidateSha(fixture.Goal);
        Assert.Equal(fixture.Head, first);
        fixture.Git("commit", "--allow-empty", "-m", "Advance HEAD");
        var second = fixture.Driver.GetPreReviewCandidateSha(fixture.Goal);
        Assert.NotEqual(first, second);
        Assert.Equal(fixture.Head, second);
    }

    [Fact]
    public void ResolutionAndHeadErrorsPropagate()
    {
        using var fixture = new Fixture();
        var goal = fixture.Goal;
        const string invalidPath = "invalid\0path";
        Assert.Throws<ArgumentException>(() => GoalTargetImpactPlanScope.ResolveCandidateSha(goal, invalidPath));
        Assert.Throws<ArgumentException>(() => ConductorDriver.BuildPreReviewEvidenceContext(goal, invalidPath, "main"));
        var error = new IOException("HEAD read failed");
        string? Fail(string path) => throw error;
        Assert.Same(error, Assert.Throws<IOException>(() => GoalTargetImpactPlanScope.ResolveCandidateSha(goal, fixture.Root, Fail)));
        Assert.Same(error, Assert.Throws<IOException>(() =>
            GoalTargetImpactPlanScope.BuildEvidenceContext(goal, fixture.Root, "main", null, null, null, Fail)));

        var entry = Path.Combine(fixture.Worktree, ".git");
        var gitDirectory = Path.GetFullPath(File.ReadAllText(entry)["gitdir: ".Length..].Trim(), fixture.Worktree);
        var head = Path.Combine(gitDirectory, "HEAD");
        var original = File.ReadAllBytes(head);
        try
        {
            File.WriteAllText(head, "invalid HEAD\n");
            Assert.Equal(fixture.Worktree, GoalWorktrees.TryResolve(fixture.Root, goal.Id));
            Assert.Null(fixture.Driver.GetPreReviewCandidateSha(goal));
        }
        finally
        {
            File.WriteAllBytes(head, original);
        }
    }

    private static Goal CreateGoal(AgentOrchestratorKernel kernel) =>
        kernel.CreateGoal(GoalId.New(), "Check candidate", [new TaskSpec(TaskId.New(), "Review", AgentRole.Reviewer)]);

    private sealed class Fixture : IDisposable
    {
        private readonly AgentOrchestratorKernel kernel = new();
        internal string Root { get; } = SharedTestSupport.CreateTempDirectory();
        internal Goal Goal { get; }
        internal string Worktree { get; }
        internal ConductorDriver Driver { get; }
        internal string Main { get; }
        internal string Head => Assert.IsType<string>(ConductorDriver.TryResolveGitHead(Worktree));
        internal List<string> Operations { get; } = [];
        internal int PlannerCalls { get; private set; }

        internal Fixture()
        {
            MainBranchGitRepositoryTemplate.CopyTo(Root, includeSkillCatalog: false);
            Goal = NewGoal();
            Main = Assert.IsType<string>(ConductorDriver.TryResolveGitHead(Root));
            Worktree = GoalWorktrees.Ensure(Root, Goal.Id, trunkBranch: "main");
            // Keep the reverse-dependent check in scope when the driver targets a non-home repository.
            Directory.CreateDirectory(Path.Combine(Worktree, "config"));
            File.WriteAllText(Path.Combine(Worktree, "config", "acceptance-manifest.json"),
                """{"checks":[{"type":"dotnet-test","project":"Widget.csproj"}]}""");
            var source = Path.Combine(Worktree, "src", "Mcg.AgentOrchestrator.Infrastructure", "Widget.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(source, "public sealed class Widget { }");
            Git("add", source);
            Git("commit", "-m", "Add candidate");
            Driver = new(kernel, CreateSetUpWorkspace(Root), new GoalAcceptanceVerifier(new CrosswalkExecutableResolver()),
                AgentCatalog.Default().Agents, WorkerProfileCatalog.Default(), runAcceptanceAttemptsInCurrentProcess: true)
            {
                TestImpactPlanMemoFactory = () => new(Plan, RepositoryRecheckTestSelection.Read),
                EvidenceBuildObserver = Operations.Add
            };
        }

        internal Goal NewGoal() => CreateGoal(kernel);

        private RepositoryTestImpactPlan Plan(RepositoryChangeSummary summary, string root)
        {
            PlannerCalls++;
            return new(true, false, "Candidate check",
                [new RepositoryTestImpactCheck(ReverseDependencyEvidenceCostGate.CheckName,
                    ["dotnet", "test", "Widget.csproj", "--filter", "FullyQualifiedName~WidgetTests"],
                    "Exercise cost history", RepositoryTestProject.Infrastructure, ["WidgetTests"])]);
        }

        internal void Git(params string[] args)
        {
            var result = GitCli.Run(Worktree, args);
            Assert.True(result.ProcessStarted && !result.DrainTimedOut && result.ExitCode == 0, result.Error);
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
    }
}
