using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its repository and object readers.
public sealed class GoalBranchMergedSetReaderParityTests
{
    private const string Query = "for-each-ref --format=%(refname:short) --merged HEAD refs/heads/goal/";

    [Theory]
    [InlineData("absent")]
    [InlineData("complete")]
    [InlineData("stale")]
    [InlineData("corrupt")]
    public void TryRead_MatchesGitAcrossMergeAndBranchPositions(string graph)
    {
        using var repo = new Repository();
        repo.Git("branch", "goal/old");
        repo.Git("checkout", "-b", "goal/renamed");
        repo.Git("mv", "original", "renamed");
        repo.Git("commit", "-m", "Rename");
        repo.Git("checkout", "main");
        repo.Git("merge", "--no-ff", "-m", "Merge rename", "goal/renamed");
        repo.Git("branch", "goal/landed");
        if (graph == "stale") repo.Git("commit-graph", "write", "--reachable");
        repo.Git("commit", "--allow-empty", "-m", "Empty");
        repo.Git("branch", "goal/at-head");
        repo.Git("checkout", "-b", "goal/ahead");
        File.WriteAllText(Path.Combine(repo.Root, "renamed"), "ahead");
        repo.Git("commit", "-am", "Ahead");
        repo.Git("checkout", "main");

        if (graph is "complete" or "corrupt") repo.Git("commit-graph", "write", "--reachable");
        var facts = repo.Facts();
        var path = Path.Combine(facts.CommonDirectory, "objects", "info", "commit-graph");
        Assert.Equal(graph != "absent", File.Exists(path));
        if (graph == "corrupt")
        {
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            // Git can mark the generated commit-graph read-only on Windows.
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.WriteAllBytes(path, bytes);
        }
        var parents = GoalCommitGraphReader.TryLoad(facts.CommonDirectory);
        if (graph is "complete" or "stale")
        {
            Assert.NotNull(parents);
            Assert.Equal(2, parents[facts.GoalTips["goal/landed"]].Count);
            Assert.Equal(graph == "complete", parents.ContainsKey(facts.IntegrationTip));
        }
        else Assert.Null(parents);
        var expected = GoalGitFactIndex.ParseLines(repo.Git(Query.Split(' ')));
        Assert.Equal(["goal/at-head", "goal/landed", "goal/old", "goal/renamed"], expected.Order(StringComparer.Ordinal).ToArray());
        Assert.Contains("goal/ahead", facts.GoalTips.Keys);
        using var reader = new GoalBranchObjectReader(repo.Root);
        Assert.True(GoalBranchMergedSetReader.TryRead(reader, facts.IntegrationTip, facts.GoalTips, out var merged, facts.CommonDirectory));
        Assert.True(expected.SetEquals(merged));
        using var index = repo.Build();
        Assert.True(expected.SetEquals(index.Snapshot.MergedGoalBranches));
        Assert.Equal(0, repo.Queries);
        Assert.Equal(0, index.MergedSetFallbackCount);
    }

    [Theory]
    [InlineData("shallow")]
    [InlineData("ancestor")]
    [InlineData("outside")]
    [InlineData("sha256")]
    public void TryRead_UnprovenHistoryFallsBackOnce(string fault)
    {
        using var repo = new Repository(fault == "sha256" ? "sha256" : "sha1");
        var ancestor = repo.Git("rev-parse", "HEAD").Trim();
        repo.Git("checkout", "-b", "goal/outside");
        repo.Git("commit", "--allow-empty", "-m", "Outside");
        repo.Git("checkout", "main");
        repo.Git("commit", "--allow-empty", "-m", "Main");
        repo.Git("branch", "goal/landed");
        var facts = repo.Facts();
        if (fault == "shallow") File.WriteAllText(Path.Combine(repo.Root, ".git", "shallow"), ancestor + "\n");
        var target = fault switch
        {
            "ancestor" => ancestor,
            "outside" => facts.GoalTips["goal/outside"],
            _ => null
        };
        GoalBranchObjectReader Create(string root)
        {
            var stored = new MergeTrainGitObjectReader(Path.Combine(root, ".git"));
            return new GoalBranchObjectReader(root, (id, type) =>
                id == target ? throw new FileNotFoundException(id) : stored.Read(id, type));
        }

        using var reader = Create(repo.Root);
        Assert.False(GoalBranchMergedSetReader.TryRead(reader, facts.IntegrationTip, facts.GoalTips, out var merged));
        Assert.Empty(merged);
        Assert.False(GoalBranchMergedSetReader.TryRead(reader, facts.IntegrationTip,
            new Dictionary<string, string> { ["goal/bad"] = "bad" }, out _));
        using var index = repo.Build(Create);
        Assert.Equal(1, repo.Queries);
        Assert.Equal(1, index.MergedSetFallbackCount);
        Assert.True(index.IsAvailable);
        Assert.Equal("goal/landed", Assert.Single(index.Snapshot.MergedGoalBranches));
    }

    private sealed class Repository : IDisposable
    {
        internal string Root { get; } = SharedTestSupport.CreateTempDirectory();
        internal int Queries { get; private set; }

        internal Repository(string format = "sha1")
        {
            Git("init", "-b", "main", "--template=", $"--object-format={format}");
            Git("config", "user.name", "Merged Set");
            Git("config", "user.email", "merged@example.test");
            Git("config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "original"), "base");
            Git("add", "original");
            Git("commit", "-m", "Base");
        }

        internal GoalGitColdFactReader.Result.Available Facts() =>
            Assert.IsType<GoalGitColdFactReader.Result.Available>(new GoalGitColdFactReader().Read(Root, "main"));

        internal GoalGitFactIndex Build(Func<string, GoalBranchObjectReader>? factory = null) =>
            GoalGitFactIndex.Build(Root, "main", (_, args) =>
            {
                Assert.Equal(Query, string.Join(' ', args));
                Queries++;
                return new GitCli.GitResult(0, Git(args.ToArray()), "");
            }, objectReaderFactory: factory, coldFactReader: new GoalGitColdFactReader());

        internal string Git(params string[] args)
        {
            using var realGit = InProcessGitFunnel.Observe(realOnly: true);
            var result = InfrastructureTestSupport.RunGitProbe(Root, args);
            InfrastructureTestSupport.RequireCompleteGitOutput(result);
            Assert.True(result.Succeeded, result.StandardError);
            return result.StandardOutput;
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Root);
    }
}
