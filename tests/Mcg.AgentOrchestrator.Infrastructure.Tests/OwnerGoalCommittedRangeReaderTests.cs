using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using GitLaunches = GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches;
using Fixture = GoalRepositoryWorktreeProvisionerFixture;

// Parallel-safe: isolated seed copies and async-local launch windows.
public sealed class OwnerGoalCommittedRangeReaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Git(Fixture repo, params string[] args)
    {
        var result = GitCli.RunDirect(repo.CheckoutPath, args);
        Assert.True(result.Succeeded && !result.DrainTimedOut, result.Error);
        return result.Output.TrimEnd('\r', '\n');
    }

    private static string Commit(Fixture repo, string path)
    {
        File.WriteAllText(Path.Combine(repo.CheckoutPath, path), path);
        Git(repo, "add", "--", path);
        return CommitIndex(repo);
    }

    private static string CommitIndex(Fixture repo)
    {
        Git(repo, "commit", "-m", "range");
        return Git(repo, "rev-parse", "HEAD");
    }

    private static void Observe(Action read)
    {
        using var launches = new GitLaunches();
        using var funnel = InProcessGitFunnel.Observe();
        read();
        Assert.Empty(launches.Commands);
        Assert.Empty(funnel.Served);
        Assert.Empty(funnel.Launched);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("modified")]
    [InlineData("removed")]
    [InlineData("mode")]
    [InlineData("mixed")]
    [InlineData("large")]
    public void StatusAndTruncationMatchDirectGit(string kind)
    {
        using var repo = new Fixture();
        var root = repo.CheckoutPath;
        var basis = Git(repo, "rev-parse", "HEAD");
        if (kind is "added" or "mixed" or "large")
        {
            for (var i = 0; i < (kind == "large" ? 105 : 1); i++)
                File.WriteAllText(Path.Combine(root, $"a file {i}.txt"), "seed\n");
            Git(repo, "add", "--all");
        }
        if (kind == "modified")
        {
            File.WriteAllText(Path.Combine(root, "example.txt"), "after");
            Git(repo, "add", "example.txt");
        }
        if (kind is "removed" or "mixed") Git(repo, "rm", "example.txt");
        if (kind == "mode") Git(repo, "update-index", "--chmod=+x", "example.txt");
        var candidate = CommitIndex(repo);
        var expected = GoalChangesReader.ParseCommittedRange(GitCli.RunDirect(root, "diff", "--no-ext-diff",
            "--no-renames", "--name-status", "-z", basis, candidate, "--"));
        Assert.True(expected.Available);
        Assert.Equal(kind switch { "large" => 105, "mixed" => 2, _ => 1 }, expected.TotalFiles);
        Observe(() =>
        {
            var actual = OwnerGoalCommittedRangeReader.ReadCommittedRange(root, basis, candidate);
            Assert.Equal(expected.Available, actual.Available);
            Assert.Equal(expected.Files.ToArray(), actual.Files.ToArray());
            Assert.Equal(expected.TotalFiles, actual.TotalFiles);
        });
    }

    [Theory]
    [InlineData("main")]
    [InlineData("trunk")]
    public void DivergedBranchMatchesUniqueMergeBase(string branch)
    {
        using var repo = new Fixture(branch);
        Git(repo, "checkout", "-b", "topic");
        var candidate = Commit(repo, "topic.txt");
        Git(repo, "checkout", branch);
        Commit(repo, "integration.txt");
        var expected = Git(repo, "merge-base", "--all", "refs/heads/" + branch, candidate);
        Assert.Equal(40, expected.Length);
        Observe(() => Assert.Equal(expected,
            OwnerGoalCommittedRangeReader.ReadMergeBase(repo.CheckoutPath, branch, candidate)));
    }

    [Theory]
    [InlineData("120000")]
    [InlineData("160000")]
    [InlineData("100644")]
    [InlineData("missing")]
    public async Task UnsupportedEntryOrAbsentBasisDeclinesEvenAfterDisplayLimit(string mode)
    {
        using var repo = new Fixture();
        var root = repo.CheckoutPath;
        var basis = Git(repo, "rev-parse", "HEAD");
        for (var i = 0; i < 100; i++) File.WriteAllText(Path.Combine(root, $"a{i}"), "a");
        Git(repo, "add", "--all");
        if (mode == "missing") basis = new string('f', 40);
        else
        {
            var id = mode == "160000" ? basis : Git(repo, "rev-parse", "HEAD:example.txt");
            var path = mode == "100644" ? "z-café" : "z-link";
            Git(repo, "update-index", "--add", "--cacheinfo", mode, id, path);
        }
        var candidate = CommitIndex(repo);
        var (_, goal) = CreateGoal(basis, candidate);
        var query = new OwnerGoalChangeSummaryQuery(changes: (from, to, _) =>
            Task.FromResult(OwnerGoalCommittedRangeReader.ReadCommittedRange(root, from, to)));
        using var launches = new GitLaunches();
        using var funnel = InProcessGitFunnel.Observe();
        var range = OwnerGoalCommittedRangeReader.ReadCommittedRange(root, basis, candidate);
        Assert.False(range.Available);
        Assert.Empty(range.Files);
        Assert.Equal(0, range.TotalFiles);
        Assert.Equal("changed files unavailable", range.Reason);
        var summary = await query.LoadAsync(goal, Token);
        Assert.Contains(summary.DetailLines(), line => line.Contains("unavailable — changed files unavailable", StringComparison.Ordinal));
        Assert.Empty(launches.Commands);
        Assert.Empty(funnel.Served);
        Assert.Empty(funnel.Launched);
    }

    [Fact]
    public void CandidateRefAndDeclineNeverLaunch()
    {
        using var repo = new Fixture();
        var root = repo.CheckoutPath;
        var goal = GoalId.New();
        var branch = GoalWorktrees.BranchName(goal);
        Git(repo, "branch", branch);
        var expected = Git(repo, "rev-parse", "HEAD");
        Observe(() => Assert.Equal(expected, OwnerConsoleCandidateRevision.Read(root, goal)));
        File.WriteAllText(Path.Combine(root, ".git", "refs", "heads", branch + ".lock"), "pending");
        Assert.Equal(expected, Git(repo, "rev-parse", "refs/heads/" + branch));
        Observe(() =>
        {
            Assert.Null(OwnerConsoleCandidateRevision.Read(root, goal));
            var calls = 0;
            Assert.Equal("override", OwnerConsoleCandidateRevision.Read(root, goal, (directory, reference) =>
            {
                Assert.Equal(root, directory);
                Assert.Equal("refs/heads/" + branch, reference);
                calls++;
                return "override";
            }));
            Assert.Equal(1, calls);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdWorkspaceMatchesOriginalRenderedSummaryWithoutGit(bool landed)
    {
        using var repo = new Fixture();
        var root = repo.CheckoutPath;
        var basis = Git(repo, "rev-parse", "HEAD");
        Git(repo, "checkout", "-b", "goal/preview");
        var first = Commit(repo, "first.txt");
        var candidate = Commit(repo, "second.txt");
        Git(repo, "checkout", "main");
        var prior = Commit(repo, "main.txt");
        var (kernel, goal) = CreateGoal(basis, first, candidate);
        var workspace = OrchestratorWorkspace.ForDirectory(root) with
        {
            OrchestratorDirectory = repo.Root, SqliteStatePath = Path.Combine(repo.Root, "state.db"), IntegrationBranch = "main"
        };
        var state = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
        await state.SaveAsync(kernel, Token);
        if (landed)
        {
            Git(repo, "merge", "--no-edit", "goal/preview");
            state.RecordPromotionFacts([new(goal.Id.Value, candidate, prior, Git(repo, "rev-parse", "HEAD"),
                DateTimeOffset.UtcNow, GoalPromotionFact.CohortProvenance)]);
        }
        var legacy = new OwnerGoalChangeSummaryQuery(
            promotion: (id, token) => state.ReadPromotionFactAsync(new GoalId(id), token),
            changes: (from, to, _) => Task.FromResult(GoalChangesReader.ReadCommittedRange(root, from, to)),
            acceptance: async (id, head, promotion, token) =>
            {
                var main = promotion?.PriorMainRevision ?? Git(repo, "rev-parse", "--verify", "refs/heads/main");
                return new(main, await GoalOperationJournal.ReadNewestAcceptanceOutcomeAsync(
                    workspace.RunEventStorePath, id, head, main, token));
            },
            mergeBase: (head, _) => Task.FromResult(GoalChangesReader.ReadMergeBase(root, "main", head)));
        var expected = await legacy.LoadAsync(goal, Token);
        Assert.True(expected.Preview!.Changes.Total >= 2);
        Assert.Contains(landed ? prior : first, expected.Changed.Source, StringComparison.Ordinal);
        Assert.Contains(candidate, expected.Changed.Source, StringComparison.Ordinal);
        // Exercise both observers before opening the cold query window.
        using (var control = InProcessGitFunnel.Observe())
        {
            repo.Git("status", "--porcelain");
            Assert.NotEmpty(control.Served.Concat(control.Launched));
        }
        // The legacy reader invokes GitCli directly, outside the fixture funnel.
        using (var control = new GitLaunches())
        {
            var original = GoalChangesReader.ReadCommittedRange(root, basis, candidate);
            Assert.True(original.Available, original.Reason);
            Assert.Equal("diff", Assert.Single(control.Commands));
        }
        using var launches = new GitLaunches();
        using var funnel = InProcessGitFunnel.Observe();
        var actual = await OwnerGoalChangeSummaryQuery.ForWorkspace(workspace).LoadAsync(goal, Token);
        Assert.Empty(launches.Commands);
        Assert.Empty(funnel.Launched);
        Assert.Empty(funnel.Served);
        Assert.Equal(expected.DetailLines(), actual.DetailLines());
        Assert.Equal(Preview(expected), Preview(actual));
        Assert.Equal(expected.Preview.Changes.Kind, actual.Preview!.Changes.Kind);
        Assert.Equal(expected.Preview.Changes.Total, actual.Preview.Changes.Total);
        Assert.Equal(expected.Preview.Changes.Files.ToArray(), actual.Preview.Changes.Files.ToArray());
    }

    private static string[] Preview(OwnerGoalChangeSummary summary) =>
        OwnerConsoleSelectedPreview.Lines(new(summary.GoalId, summary), "waiting", TimeZoneInfo.Utc, 240).ToArray();

    private static (AgentOrchestratorKernel, Goal) CreateGoal(string basis, string first, string? second = null)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(GoalId.New(), "Preview", [new(TaskId.New(), "Develop", AgentRole.Developer)]);
        var snapshot = kernel.ExportGoalSnapshot(goal.Id);
        var rounds = new List<TaskDispatchSnapshot>
        {
            new("developer", "first", "checkout", DateTimeOffset.UnixEpoch, BaseCommit: basis, ResultCommit: first)
        };
        if (second is not null)
            rounds.Add(new("developer", "second", "checkout", DateTimeOffset.UnixEpoch.AddMinutes(1),
                BaseCommit: first, ResultCommit: second));
        var loaded = AgentOrchestratorKernel.FromSnapshot(new([snapshot with
        {
            Tasks = snapshot.Tasks.Select(task => task with
            {
                LastDispatch = rounds[^1], DispatchHistory = rounds.ToArray()
            }).ToArray()
        }], []));
        return (loaded, loaded.Goals.Single());
    }
}
