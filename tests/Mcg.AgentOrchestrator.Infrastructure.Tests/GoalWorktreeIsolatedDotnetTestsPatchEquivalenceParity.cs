using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

// Each fixture owns its repositories and pins Git's environment on the calling thread.
[Xunit.Collection("IsolatedProcessSpawningShardE")]
public sealed class GoalWorktreeIsolatedDotnetTestsPatchEquivalenceParity
{
    [Theory]
    [InlineData("merge", "EquivalentToMain")]
    [InlineData("rename", "EquivalentToMain")]
    [InlineData("empty", "AbsentFromMain")]
    [InlineData("matching-empty", "EquivalentToMain")]
    [InlineData("landed", "EquivalentToMain")]
    [InlineData("absent", "AbsentFromMain")]
    [InlineData("no-commits-ahead", "NoCommitsAhead")]
    [InlineData("side-merge-below-base", "AbsentFromMain")]
    public void TryClassify_SupportedHistory_MatchesGitCherry(string fixture, string expected)
    {
        using var repo = new Repository();
        const string branch = "goal/fixture";
        var (main, tip) = Prepare(repo, fixture, branch);
        var reference = CherryReference(repo.Root, main, branch);
        using var reader = new GoalBranchObjectReader(repo.Root);

        Assert.True(GoalBranchPatchEquivalenceDetector.TryClassify(reader, main, tip, out var actual));
        Assert.Equal(expected, reference.ToString());
        Assert.Equal(reference, actual);
    }

    [Theory]
    [InlineData("shallow-tip", "AbsentFromMain")]
    [InlineData("shallow-below-base", "AbsentFromMain")]
    [InlineData("missing-object", "AbsentFromMain")]
    [InlineData("same-paths", "EquivalentToMain")]
    [InlineData("whitespace-path", "EquivalentToMain")]
    [InlineData("mode-change", "AbsentFromMain")]
    [InlineData("gitlink", "AbsentFromMain")]
    [InlineData("file-to-directory", "AbsentFromMain")]
    [InlineData("root-commit", "AbsentFromMain")]
    public void BuildReplacementFacts_UnprovenHistory_UsesAndCountsGitCherry(string fixture, string expected)
    {
        using var wrongRepo = new Repository();
        using var repo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (main, tip) = Prepare(repo,
            fixture is "shallow-tip" or "shallow-below-base" or "missing-object" ? "absent" : fixture, branch);
        var root = repo.Root;
        if (fixture is "shallow-tip" or "shallow-below-base")
        {
            var depth = fixture == "shallow-tip" ? "1" : "3";
            root = Path.Combine(repo.Root, "shallow-clone");
            repo.Run("clone", "--depth", depth, "--no-single-branch", new Uri(repo.Root).AbsoluteUri, root);
            Run(root, "branch", branch, tip);
            Assert.Equal("true", Run(root, "rev-parse", "--is-shallow-repository"));
            if (fixture == "shallow-below-base")
            {
                var mergeBase = Run(root, "merge-base", main, tip);
                Assert.NotEmpty(Run(root, "rev-parse", mergeBase + "^"));
            }
        }
        var reference = CherryReference(root, main, branch);
        var calls = new List<string[]>();
        using var index = CreateIndex(root, branch, main, tip, (directory, arguments) =>
        {
            calls.Add(arguments.ToArray());
            return GoalGitFactIndex.RunGitCli(directory, arguments);
        }, readerFactory: fixture == "missing-object" ? _ => new GoalBranchObjectReader(wrongRepo.Root) : null);
        var actual = index.BuildReplacementFacts(goal).ContentState;

        Assert.Equal(expected, reference.ToString());
        Assert.Equal(reference, actual);
        Assert.Equal(reference, index.BuildReplacementFacts(goal).ContentState);
        Assert.Equal(new[] { "cherry", main, branch }, Assert.Single(calls));
        Assert.Equal(1, index.PatchEquivalenceFallbackCount);
    }

    [Theory]
    [InlineData("landed", "EquivalentToMain")]
    [InlineData("absent", "AbsentFromMain")]
    public void BuildGoalBranchFacts_ProvenPatchState_CachesWithoutGitCherry(string fixture, string expected)
    {
        using var repo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (main, tip) = Prepare(repo, fixture, branch);
        var reference = CherryReference(repo.Root, main, branch);
        Assert.Equal(expected, reference.ToString());
        var cache = new GoalBranchContentStateCache();
        using var index = CreateIndex(repo.Root, branch, main, tip, RejectGit, cache);

        Assert.Equal(reference, index.BuildGoalBranchFacts(goal).ContentState);
        Assert.Equal(0, index.PatchEquivalenceFallbackCount);
        Assert.True(cache.TryGet(main, branch, tip, out var cached));
        Assert.Equal(reference, cached);

        using var next = CreateIndex(repo.Root, branch, main, tip, RejectGit, cache);
        Assert.Equal(reference, next.BuildReplacementFacts(goal).ContentState);
        Assert.Null(next.ObjectReader);
        Assert.Equal(0, next.PatchEquivalenceFallbackCount);
    }

    private static (string Main, string Tip) Prepare(Repository repo, string fixture, string branch)
    {
        repo.Run("config", "user.name", "Tests");
        repo.Run("config", "user.email", "tests@example.invalid");
        repo.Run("config", "commit.gpgsign", "false");
        repo.Commit("before-fork");
        var sideBase = repo.Run("rev-parse", "HEAD").Trim();
        var sidePatch = "";
        if (fixture == "side-merge-below-base")
        {
            repo.Commit("shared-patch");
            sidePatch = repo.Run("rev-parse", "HEAD").Trim();
            repo.Run("revert", "--no-edit", sidePatch);
            sideBase = sidePatch;
        }
        repo.Commit("fork");
        var fork = repo.Run("rev-parse", "HEAD").Trim();
        repo.Run("branch", "main", fork);
        repo.Run("switch", "-c", branch, fork);

        switch (fixture)
        {
            case "merge":
                repo.Commit("branch-work");
                break;
            case "rename":
                repo.Run("mv", "seed.txt", "renamed.txt");
                repo.Run("commit", "-m", "rename");
                break;
            case "empty":
            case "matching-empty":
                repo.Run("commit", "--allow-empty", "-m", "empty");
                break;
            case "landed":
            case "absent":
                repo.Commit("branch-work");
                break;
            case "same-paths":
                CommitFile(repo, "seed.txt", "new value\n");
                break;
            case "whitespace-path":
                CommitFile(repo, "path with space.txt", "same content");
                break;
            case "mode-change":
                repo.Run("update-index", "--chmod=+x", "--", "seed.txt");
                repo.Run("commit", "-m", "make seed executable");
                break;
            case "gitlink":
                repo.Run("update-index", "--add", "--cacheinfo", $"160000,{fork},submodule");
                repo.Run("commit", "-m", "add gitlink");
                break;
            case "file-to-directory":
                var seed = Path.Combine(repo.Root, "seed.txt");
                File.Delete(seed);
                Directory.CreateDirectory(seed);
                File.WriteAllText(Path.Combine(seed, "child.txt"), "child");
                repo.Run("add", "-A");
                repo.Run("commit", "-m", "replace file with directory");
                break;
            case "root-commit":
                repo.Run("switch", "--orphan", "side");
                repo.Commit("orphan-work");
                repo.Run("switch", branch);
                repo.Run("merge", "--no-ff", "--allow-unrelated-histories", "-m", "merge orphan history", "side");
                break;
            case "side-merge-below-base":
                repo.Run("cherry-pick", sidePatch);
                break;
            case "no-commits-ahead":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fixture), fixture, "Unknown patch fixture.");
        }

        var branchPatch = repo.Run("rev-parse", "HEAD").Trim();
        if (fixture is "merge" or "side-merge-below-base")
        {
            repo.Run("switch", "-c", "side", fixture == "merge" ? fork : sideBase);
            repo.Commit("side-work");
            repo.Run("switch", fixture == "merge" ? branch : "main");
            repo.Run("merge", "--no-ff", "--no-commit", "side");
            if (fixture == "merge")
                File.WriteAllText(Path.Combine(repo.Root, "merge-only.txt"), "merge-only");
            repo.Run("add", ".");
            repo.Run("commit", "-m", "merge side");
        }

        var tip = repo.Run("rev-parse", branch).Trim();
        repo.Run("switch", "main");
        repo.Commit("main-work");
        switch (fixture)
        {
            case "merge":
                repo.Run("cherry-pick", branchPatch, "side");
                break;
            case "rename":
            case "landed":
                repo.Run("cherry-pick", branchPatch);
                break;
            case "same-paths":
                CommitFile(repo, "seed.txt", "new  value\n");
                break;
            case "matching-empty":
                repo.Run("commit", "--allow-empty", "-m", "upstream empty");
                break;
            case "whitespace-path":
                CommitFile(repo, "pathwithspace.txt", "same content");
                break;
        }
        return (repo.Run("rev-parse", "HEAD").Trim(), tip);
    }

    private static string Run(string root, params string[] arguments)
    {
        var result = GoalGitFactIndex.RunGitCli(root, arguments);
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)}: {result}");
        return result.Output.Trim();
    }

    private static GoalBranchContentState CherryReference(string root, string main, string branch)
    {
        var result = GitCli.Run(root, "cherry", main, branch);
        Assert.True(result.Succeeded, $"git cherry: {result}");
        return GoalGitFactIndex.ClassifyCherryResult(result);
    }

    private static void CommitFile(Repository repo, string path, string contents)
    {
        File.WriteAllText(Path.Combine(repo.Root, path), contents);
        repo.Run("add", "--", path);
        repo.Run("commit", "-m", $"change {path}");
    }

    private static Goal VerifiedGoal()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Patch equivalence fixture", [new TaskSpec(TaskId.New(), "Work", AgentRole.Developer)]);
        return Goal.FromSnapshot(goal.ToSnapshot() with { Status = GoalStatus.Verified });
    }

    private static GoalGitFactIndex CreateIndex(string root, string branch, string main, string tip,
        Func<string, IReadOnlyList<string>, GitCli.GitResult> runner, GoalBranchContentStateCache? cache = null,
        Func<string, GoalBranchObjectReader>? readerFactory = null) =>
        new(root, true, new Dictionary<string, string> { [branch] = tip }, new HashSet<string>(), new HashSet<string>(),
            main, gitRunner: runner, branchContentStateCache: cache, objectReaderFactory: readerFactory);

    private static GitCli.GitResult RejectGit(string _, IReadOnlyList<string> arguments) =>
        throw new InvalidOperationException($"Unexpected Git command: {string.Join(' ', arguments)}");
}
