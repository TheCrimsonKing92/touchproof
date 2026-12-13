using System.Diagnostics;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = GoalWorktreeIsolatedDotnetTestsGitFactIndex.Repository;

[Xunit.Collection(TestCollections.ProcessSpawning)]
[Xunit.Trait("Isolation", "ProcessSpawningSerialized")]
public sealed class GoalWorktreeIsolatedDotnetTestsBranchObjectReaderParity
{
    [Xunit.Theory]
    [Xunit.InlineData("merge", "EquivalentToMain")]
    [Xunit.InlineData("rename", "AbsentFromMain")]
    [Xunit.InlineData("empty", "Inconclusive")]
    [Xunit.InlineData("already-on-main", "EquivalentToMain")]
    [Xunit.InlineData("absent", "AbsentFromMain")]
    [Xunit.InlineData("removed-on-main", "EquivalentToMain")]
    [Xunit.InlineData("removed-only-on-branch", "AbsentFromMain")]
    [Xunit.InlineData("file-to-directory", "AbsentFromMain")]
    [Xunit.InlineData("symlink", "AbsentFromMain")]
    [Xunit.InlineData("submodule", "Inconclusive")]
    [Xunit.InlineData("criss-cross", "Inconclusive")]
    public void Classify_FixtureCase_ReaderMatchesGitProcess(string fixture, string expected)
    {
        using var repo = new Repository();
        var (main, tip) = Prepare(repo, fixture, "goal/fixture");
        var reference = GoalBranchTreeContentDetector.Classify(repo.Root, main, "goal/fixture", tip, GoalGitFactIndex.RunGitCli);
        using var reader = new GoalBranchObjectReader(repo.Root);

        var actual = GoalBranchTreeContentDetector.Classify(
            repo.Root, main, "goal/fixture", tip, RejectFallback, reader, out var usedFallback);

        Assert.False(usedFallback);
        Assert.Equal(expected, reference.ToString());
        Assert.Equal(reference, actual);
    }

    [Xunit.Theory]
    [Xunit.InlineData("merge")]
    [Xunit.InlineData("rename")]
    [Xunit.InlineData("empty")]
    [Xunit.InlineData("already-on-main")]
    [Xunit.InlineData("absent")]
    [Xunit.InlineData("removed-only-on-branch")]
    [Xunit.InlineData("submodule")]
    public void Classify_SupportedFixture_LaunchesNoMergeBaseOrDiffTree(string fixture)
    {
        using var repo = new Repository();
        var (main, tip) = Prepare(repo, fixture, "goal/fixture");
        using var reader = new GoalBranchObjectReader(repo.Root);
        using var launches = new Launches();

        _ = GoalBranchTreeContentDetector.Classify(
            repo.Root, main, "goal/fixture", tip, RejectFallback, reader, out var usedFallback);

        Assert.False(usedFallback);
        Assert.Equal("cat-file", Assert.Single(launches.Commands));
    }

    [Xunit.Fact]
    public void Classify_FailingReader_FallsBackToGitProcessAndCounts()
    {
        using var repo = new Repository();
        using var wrongRepo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (main, tip) = Prepare(repo, "already-on-main", branch);
        var second = VerifiedGoal();
        repo.Run("branch", GoalWorktrees.BranchName(second.Id), tip);
        var reference = GoalBranchTreeContentDetector.Classify(repo.Root, main, branch, tip, GoalGitFactIndex.RunGitCli);
        Assert.Equal(GoalBranchContentState.EquivalentToMain, reference);
        using var index = GoalGitFactIndex.Build(repo.Root, "main",
            objectReaderFactory: _ => new GoalBranchObjectReader(wrongRepo.Root));
        using var launches = new Launches();

        Assert.Equal(reference, index.BuildGoalBranchFacts(goal).ContentState);
        Assert.Equal(1, index.TreeContentFallbackCount);
        Assert.Equal(1, index.PatchEquivalenceFallbackCount);
        Assert.Equal(reference, index.BuildGoalBranchFacts(second).ContentState);
        Assert.Equal(2, index.TreeContentFallbackCount);
        Assert.Equal(2, index.PatchEquivalenceFallbackCount);
        Assert.Equal(new[] { "cat-file", "cherry", "merge-base", "diff-tree", "diff-tree",
            "cherry", "merge-base", "diff-tree", "diff-tree" }, launches.Commands);
    }

    [Xunit.Fact]
    public void Classify_GraftedHistory_UsesGitWithoutLaunchingReader()
    {
        using var repo = new Repository();
        var goal = VerifiedGoal();
        var branch = GoalWorktrees.BranchName(goal.Id);
        var (main, tip) = Prepare(repo, "already-on-main", branch);
        var originalParent = Resolve(repo, tip + "^");
        var info = Path.Combine(repo.Root, ".git", "info");
        Directory.CreateDirectory(info);
        File.WriteAllText(Path.Combine(info, "grafts"), $"{tip} {originalParent}\n");
        var reference = GoalBranchTreeContentDetector.Classify(repo.Root, main, branch, tip, GoalGitFactIndex.RunGitCli);
        Assert.Equal(GoalBranchContentState.EquivalentToMain, reference);
        using var index = GoalGitFactIndex.Build(repo.Root, "main");
        using var launches = new Launches();

        Assert.Equal(reference, index.BuildGoalBranchFacts(goal).ContentState);
        Assert.Equal(1, index.TreeContentFallbackCount);
        Assert.Equal(1, index.PatchEquivalenceFallbackCount);
        Assert.DoesNotContain("cat-file", launches.Commands);
    }

    [Xunit.Fact]
    public void Dispose_AcrossSimulatedTicks_LeavesNoReaderProcess()
    {
        using var repo = new Repository();
        var first = VerifiedGoal();
        var second = VerifiedGoal();
        var (_, tip) = Prepare(repo, "already-on-main", GoalWorktrees.BranchName(first.Id));
        repo.Run("branch", GoalWorktrees.BranchName(second.Id), tip);
        var snapshotCache = new GoalGitFactSnapshotCache();
        for (var tick = 0; tick < 3; tick++)
        {
            using var launches = new Launches();
            using var index = GoalGitFactIndex.Build(repo.Root, "main", snapshotCache: snapshotCache);
            Assert.Null(index.ObjectReader);
            Assert.Equal(GoalBranchContentState.EquivalentToMain, index.BuildGoalBranchFacts(first).ContentState);
            Assert.Equal(GoalBranchContentState.EquivalentToMain, index.BuildGoalBranchFacts(second).ContentState);
            Assert.Equal(0, index.TreeContentFallbackCount);
            Assert.Single(launches.Commands, command => command == "cat-file");
            Assert.DoesNotContain("merge-base", launches.Commands);
            Assert.DoesNotContain("diff-tree", launches.Commands);

            var reader = Assert.IsType<GoalBranchObjectReader>(index.ObjectReader);
            var pid = Assert.IsType<int>(reader.LiveProcessId);
            using var child = Process.GetProcessById(pid);
            _ = child.SafeHandle;
            Assert.False(child.HasExited);

            index.Dispose();

            Assert.Null(reader.LiveProcessId);
            Assert.True(child.HasExited);
        }
    }

    private static (string Main, string Tip) Prepare(Repository repo, string fixture, string branch)
    {
        repo.Run("config", "user.name", "Tests");
        repo.Run("config", "user.email", "tests@example.invalid");
        repo.Run("config", "commit.gpgsign", "false");
        var seed = Resolve(repo, "HEAD");
        repo.Run("branch", "main", seed);
        var branchBase = seed;
        if (fixture == "merge")
        {
            repo.Run("switch", "-c", "side", seed);
            repo.Commit("side-work");
            branchBase = Resolve(repo, "HEAD");
        }
        repo.Run("switch", "-c", branch, branchBase);

        switch (fixture)
        {
            case "absent":
            case "criss-cross":
                repo.Commit("branch-work");
                break;
            case "rename":
                repo.Run("mv", "seed.txt", "renamed.txt");
                repo.Run("commit", "-m", "rename");
                break;
            case "empty":
                repo.Run("commit", "--allow-empty", "-m", "empty");
                break;
            case "merge":
            case "already-on-main":
                EditSeed(repo, "final", "branch edit");
                break;
            case "removed-on-main":
            case "removed-only-on-branch":
            case "file-to-directory":
                repo.Run("rm", "seed.txt");
                if (fixture == "file-to-directory")
                {
                    Directory.CreateDirectory(Path.Combine(repo.Root, "seed.txt"));
                    File.WriteAllText(Path.Combine(repo.Root, "seed.txt", "nested.txt"), "nested");
                    repo.Run("add", "seed.txt");
                }
                repo.Run("commit", "-m", "branch removal");
                break;
            case "symlink":
                repo.Run("update-index", "--add", "--cacheinfo", $"120000,{Resolve(repo, "HEAD:seed.txt")},link");
                repo.Run("commit", "-m", "add symlink");
                break;
            case "submodule":
                repo.Run("update-index", "--add", "--cacheinfo", $"160000,{seed},sub");
                repo.Run("commit", "-m", "add gitlink");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fixture), fixture, "Unknown fixture.");
        }

        var tip = Resolve(repo, "HEAD");
        if (fixture is "symlink" or "submodule") return (seed, tip);
        if (fixture == "criss-cross")
        {
            repo.Run("switch", "main");
            repo.Commit("main-work");
            var other = Resolve(repo, "HEAD");
            var mainMerge = repo.Run("commit-tree", Resolve(repo, other + "^{tree}"), "-p", other, "-p", tip, "-m", "main merge").Trim();
            var branchMerge = repo.Run("commit-tree", Resolve(repo, tip + "^{tree}"), "-p", tip, "-p", other, "-m", "branch merge").Trim();
            return (mainMerge, branchMerge);
        }
        // Leave HEAD on integration for callers that consume the real ref snapshot.
        repo.Run("switch", "main");
        switch (fixture)
        {
            case "merge":
                repo.Commit("main-work");
                repo.Run("merge", "--no-ff", "side", "-m", "merge side");
                // The side commit is the merge base through main's second parent.
                // Using the seed instead would incorrectly include side-work.txt.
                repo.Run("rm", "side-work.txt");
                EditSeed(repo, "final", "main final edit");
                break;
            case "already-on-main":
                EditSeed(repo, "intermediate", "main intermediate edit");
                EditSeed(repo, "final", "main final edit");
                break;
            case "removed-on-main":
                repo.Run("rm", "seed.txt");
                repo.Run("commit", "-m", "main removal");
                break;
        }
        return (Resolve(repo, "HEAD"), tip);
    }

    private static void EditSeed(Repository repo, string contents, string message)
    {
        File.WriteAllText(Path.Combine(repo.Root, "seed.txt"), contents);
        repo.Run("add", "seed.txt");
        repo.Run("commit", "-m", message);
    }

    private static string Resolve(Repository repo, string revision) => repo.Run("rev-parse", revision).Trim();

    private static Goal VerifiedGoal()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Branch object reader fixture", [new TaskSpec(TaskId.New(), "Work", AgentRole.Developer)]);
        return Goal.FromSnapshot(goal.ToSnapshot() with { Status = GoalStatus.Verified });
    }

    private static GitCli.GitResult RejectFallback(string directory, IReadOnlyList<string> arguments) =>
        throw new InvalidOperationException($"Unexpected Git fallback in {directory}: {string.Join(' ', arguments)}");

    private sealed class Launches : IDisposable
    {
        private readonly Action<string>? previous = Volatile.Read(ref GitCli.LaunchObserver);
        private readonly Action<string> observer;
        internal List<string> Commands { get; } = [];

        internal Launches()
        {
            var owner = Environment.CurrentManagedThreadId;
            observer = command =>
            {
                previous?.Invoke(command);
                if (Environment.CurrentManagedThreadId == owner) Commands.Add(command);
            };
            Assert.Same(previous, Interlocked.CompareExchange(ref GitCli.LaunchObserver, observer, previous));
        }

        public void Dispose() =>
            Assert.Same(observer, Interlocked.CompareExchange(ref GitCli.LaunchObserver, previous, observer));
    }
}
