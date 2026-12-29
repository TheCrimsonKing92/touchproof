using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns a separate repository and worktree directory.
public sealed class GoalGitColdFactReaderTests
{
    private const string TipQuery = "for-each-ref --format=%(refname:lstrip=2) %(objectname) refs/heads/goal/ refs/heads/main";
    private const string MergedQuery = "for-each-ref --format=%(refname:short) --merged HEAD refs/heads/goal/";
    private const string WorktreeQuery = "worktree list --porcelain";
    private static readonly string[] ColdQueries = [TipQuery, MergedQuery, WorktreeQuery];

    [Theory]
    [InlineData("loose", "sha1")]
    [InlineData("packed", "sha1")]
    [InlineData("override", "sha1")]
    [InlineData("packed", "sha256")]
    public void Read_RegisteredWorktreesAndBranchStorage_MatchesGit(string storage, string objectFormat)
    {
        using var repo = new Repository(objectFormat);
        repo.Git("branch", "goal/nested/topic");
        repo.Git("branch", "goal/other");
        var linked = Path.Combine(repo.Parent, "linked worktree");
        var missing = Path.Combine(repo.Parent, "missing worktree");
        repo.Git("worktree", "add", "--detach", linked);
        repo.Git("worktree", "add", "--detach", missing);
        SharedTestSupport.RemoveTempDirectory(missing);
        Assert.False(Directory.Exists(missing));

        const string topicRef = "refs/heads/goal/nested/topic";
        var original = repo.Git("rev-parse", topicRef).Trim();
        if (storage != "loose")
        {
            repo.Git("pack-refs", "--all");
            Assert.Contains($"{original} {topicRef}", File.ReadAllText(repo.Metadata("packed-refs")));
            Assert.False(File.Exists(repo.Metadata(topicRef)));
        }
        if (storage == "override")
        {
            repo.Git("commit", "--allow-empty", "-m", "Move topic to a newer commit");
            repo.Git("update-ref", topicRef, "HEAD");
            Assert.True(File.Exists(repo.Metadata(topicRef)));
            Assert.NotEqual(original, repo.Git("rev-parse", topicRef).Trim());
        }

        var gitTips = GoalGitFactIndex.ParseBranchTips(repo.Git("for-each-ref",
            "--format=%(refname:lstrip=2) %(objectname)", "refs/heads/goal/", "refs/heads/main"));
        var gitPaths = GoalGitFactIndex.ParseWorktreePaths(repo.Git("worktree", "list", "--porcelain"));
        Assert.Equal(3, gitTips.Count);
        Assert.Equal(3, gitPaths.Count);
        Assert.Contains(missing, gitPaths);

        var reader = new GoalGitColdFactReader();
        foreach (var directory in new[] { repo.Root, linked })
        {
            var facts = Assert.IsType<GoalGitColdFactReader.Result.Available>(reader.Read(directory, "main"));
            Assert.Equal(gitTips["main"], facts.IntegrationTip);
            Assert.Equal(gitTips.Where(tip => tip.Key != "main").OrderBy(tip => tip.Key), facts.GoalTips.OrderBy(tip => tip.Key));
            Assert.True(gitPaths.SetEquals(facts.WorktreePaths.Select(Path.GetFullPath)));
        }
    }

    [Theory]
    [InlineData("reftable-directory", "Unsupported ref storage")]
    [InlineData("reftable-config", "Unsupported Git config")]
    [InlineData("malformed-ref", "Malformed or unsupported loose ref object ID")]
    [InlineData("missing-integration", "Unresolvable branch ref")]
    [InlineData("symbolic-missing", "Unresolvable branch ref")]
    [InlineData("symbolic-cycle", "Cyclic or over-depth symbolic ref")]
    [InlineData("symbolic-escape", "Invalid or unsupported ref name")]
    [InlineData("wrong-hash-length", "Malformed or unsupported loose ref object ID")]
    [InlineData("locked-ref", "Invalid or unsupported ref name")]
    [InlineData("malformed-packed", "Unprovable packed refs")]
    [InlineData("missing-registration", "Unreadable repository metadata")]
    [InlineData("malformed-registration", "Malformed worktree registration")]
    [InlineData("unreadable-ref", "Unreadable repository metadata")]
    [InlineData("bare", "Unreadable repository metadata")]
    [InlineData("zero-budget", "File read limit exceeded")]
    [InlineData("partial-budget", "File read limit exceeded")]
    public void Build_UnprovableColdFacts_ReplaysGitPath(string mutation, string expectedReason)
    {
        using var repo = new Repository();
        repo.Git("branch", "goal/topic");
        var linked = Path.Combine(repo.Parent, "linked");
        if (mutation is "missing-registration" or "malformed-registration")
            repo.Git("worktree", "add", "--detach", linked);

        var captured = new Dictionary<string, GitCli.GitResult>(StringComparer.Ordinal);
        GitCli.GitResult Capture(string directory, IReadOnlyList<string> args)
        {
            var result = RunGit(directory, args);
            captured.Add(string.Join(' ', args), result);
            return result;
        }
        using var gitIndex = GoalGitFactIndex.Build(repo.Root, "main", Capture);
        Assert.True(gitIndex.IsAvailable);
        Assert.Equal(ColdQueries, captured.Keys.ToArray());

        var evaluationRoot = repo.Root;
        var budget = GoalGitColdFactReader.DefaultMaxFileReads;
        var goalRef = repo.Metadata("refs/heads/goal/topic");
        var integrationRef = repo.Metadata("refs/heads/main");
        var registration = repo.Metadata("worktrees/linked/gitdir");
        using var unreadable = mutation == "unreadable-ref" && OperatingSystem.IsWindows()
            ? File.Open(goalRef, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        switch (mutation)
        {
            case "reftable-directory": Directory.CreateDirectory(repo.Metadata("reftable")); break;
            case "reftable-config": File.AppendAllText(repo.Metadata("config"), "\n[extensions]\n\trefStorage = reftable\n"); break;
            case "malformed-ref": File.WriteAllText(goalRef, "not an object ID\n"); break;
            case "missing-integration": File.Delete(integrationRef); break;
            case "symbolic-missing": File.WriteAllText(integrationRef, "ref: refs/heads/absent\n"); break;
            case "symbolic-cycle": File.WriteAllText(integrationRef, "ref: refs/heads/main\n"); break;
            case "symbolic-escape": File.WriteAllText(integrationRef, "ref: refs/heads/../../config\n"); break;
            case "wrong-hash-length": File.WriteAllText(goalRef, new string('a', 64) + "\n"); break;
            case "locked-ref": File.WriteAllText(goalRef + ".lock", ""); break;
            case "malformed-packed": File.WriteAllText(repo.Metadata("packed-refs"), "broken\n"); break;
            case "missing-registration": File.Delete(registration); break;
            case "malformed-registration": File.WriteAllText(registration, "relative/.git\n"); break;
            case "unreadable-ref":
                if (unreadable is null)
                {
                    // A directory at the exact required ref path is never a readable loose ref.
                    File.Delete(integrationRef);
                    Directory.CreateDirectory(integrationRef);
                    expectedReason = "Expected a Git metadata file";
                }
                break;
            case "bare":
                evaluationRoot = Path.Combine(repo.Parent, "bare.git");
                repo.Git("clone", "--bare", repo.Root, evaluationRoot);
                break;
            case "zero-budget": budget = 0; break;
            case "partial-budget": budget = 3; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        var reader = new GoalGitColdFactReader(budget);
        var unavailable = Assert.IsType<GoalGitColdFactReader.Result.Unavailable>(reader.Read(evaluationRoot, "main"));
        Assert.Equal(expectedReason, unavailable.Reason);

        // Use the real Git results captured before mutating metadata, even for a simulated reftable repository.
        var replayed = new List<string>();
        GitCli.GitResult Replay(string _, IReadOnlyList<string> args)
        {
            var command = string.Join(' ', args);
            replayed.Add(command);
            return captured[command];
        }
        using var fallback = GoalGitFactIndex.Build(evaluationRoot, "main", Replay, coldFactReader: reader);
        Assert.Equal(ColdQueries, replayed.ToArray());
        AssertSameFacts(gitIndex.Snapshot, fallback.Snapshot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_AbsentGoalNamespaceWithReadableIntegrationRef_KeepsEvidence(bool detachHead)
    {
        using var repo = new Repository();
        var integration = repo.Git("rev-parse", "refs/heads/main").Trim();
        if (detachHead)
        {
            repo.Git("checkout", "--detach");
            repo.Git("commit", "--allow-empty", "-m", "Detached commit distinct from main");
            Assert.NotEqual(integration, repo.Git("rev-parse", "HEAD").Trim());
        }
        Assert.False(Directory.Exists(repo.Metadata("refs/heads/goal")));

        using var index = GoalGitFactIndex.Build(repo.Root, "main", (directory, args) =>
        {
            Assert.Equal(MergedQuery, string.Join(' ', args));
            return RunGit(directory, args);
        }, coldFactReader: new GoalGitColdFactReader());

        Assert.True(index.IsAvailable);
        Assert.Empty(index.Snapshot.GoalBranchTips);
        Assert.Equal(integration, index.MainSha);
    }

    [Fact]
    public void Read_SymbolicIntegrationAndGoalRefs_ResolvesTheirSharedTargets()
    {
        using var repo = new Repository();
        var tip = repo.Git("rev-parse", "HEAD").Trim();
        repo.Git("branch", "integration");
        repo.Git("pack-refs", "--all");
        repo.Git("symbolic-ref", "refs/heads/main", "refs/heads/integration");
        repo.Git("symbolic-ref", "refs/heads/goal/alias", "refs/heads/main");

        var facts = Assert.IsType<GoalGitColdFactReader.Result.Available>(new GoalGitColdFactReader().Read(repo.Root, "main"));

        Assert.Equal(tip, facts.IntegrationTip);
        Assert.Equal(tip, facts.GoalTips["goal/alias"]);
    }

    [Theory]
    [InlineData("loose")]
    [InlineData("packed-refs")]
    [InlineData("packed-objects")]
    [InlineData("linked")]
    [InlineData("detached")]
    public void Read_MergedBranchesMatchGit(string layout)
    {
        using var repo = new Repository();
        repo.Git("branch", "goal/landed");
        repo.Git("commit", "--allow-empty", "-m", "Advance main");
        repo.Git("branch", "goal/equal");
        repo.Git("checkout", "-b", "goal/ahead");
        repo.Git("commit", "--allow-empty", "-m", "Ahead");
        repo.Git("checkout", "main");
        var root = repo.Root;
        if (layout == "packed-refs") repo.Git("pack-refs", "--all");
        if (layout == "packed-objects")
        {
            repo.Git("repack", "-a", "-d");
            repo.Git("prune-packed");
            var head = repo.Git("rev-parse", "HEAD").Trim();
            Assert.False(File.Exists(repo.Metadata(Path.Combine("objects", head[..2], head[2..]))));
        }
        if (layout is "linked" or "detached") repo.Git("checkout", "--detach");
        if (layout == "linked")
        {
            root = Path.Combine(repo.Parent, "attached");
            repo.Git("worktree", "add", root, "main");
        }

        using var git = GoalGitFactIndex.Build(root, "main", RunGit);
        var expected = git.Snapshot.MergedGoalBranches;
        Assert.Equal(new[] { "goal/equal", "goal/landed" }, expected.Order(StringComparer.Ordinal).ToArray());
        var reader = new GoalGitColdFactReader(maxCommitVisits: 3);
        var facts = Assert.IsType<GoalGitColdFactReader.Result.Available>(reader.Read(root, "main"));
        if (layout == "detached")
        {
            Assert.IsType<GoalGitColdFactReader.MergedEvidence.Unavailable>(facts.MergedFacts);
            using var fallback = GoalGitFactIndex.Build(root, "main", RunGit, coldFactReader: reader);
            Assert.Equal(1, fallback.MergedSetFallbackCount);
            AssertSameFacts(git.Snapshot, fallback.Snapshot);
        }
        else
        {
            var merged = Assert.IsType<GoalGitColdFactReader.MergedEvidence.Available>(facts.MergedFacts);
            Assert.True(expected.SetEquals(merged.Branches));
        }
    }

    [Theory]
    [InlineData("limit")]
    [InlineData("missing")]
    public void Read_IncompleteWalkFallsBackOnce(string fault)
    {
        using var repo = new Repository();
        repo.Git("branch", "goal/old");
        repo.Git("commit", "--allow-empty", "-m", "Advance main");
        repo.Git("branch", "goal/current");
        var ancestor = repo.Git("rev-parse", "goal/old").Trim();
        GoalBranchObjectReader MissingAncestor(string root)
        {
            var objects = new MergeTrainGitObjectReader(repo.Metadata(""));
            return new GoalBranchObjectReader(root, (id, type) =>
                id == ancestor ? throw new FileNotFoundException(id) : objects.Read(id, type));
        }

        Func<string, GoalBranchObjectReader>? factory = fault == "missing" ? MissingAncestor : null;
        var reader = new GoalGitColdFactReader(maxCommitVisits: fault == "limit" ? 1 : 2);
        var facts = Assert.IsType<GoalGitColdFactReader.Result.Available>(reader.Read(repo.Root, "main", factory));
        Assert.IsType<GoalGitColdFactReader.MergedEvidence.Unavailable>(facts.MergedFacts);
        using var git = GoalGitFactIndex.Build(repo.Root, "main", RunGit);
        var calls = new List<string>();
        using var fallback = GoalGitFactIndex.Build(repo.Root, "main", (directory, args) =>
        {
            calls.Add(string.Join(' ', args));
            return RunGit(directory, args);
        }, objectReaderFactory: factory, coldFactReader: reader);
        Assert.Equal(MergedQuery, Assert.Single(calls));
        AssertSameFacts(git.Snapshot, fallback.Snapshot);
    }

    [Fact]
    public void Build_AvailableColdReader_SkipsGitQueries()
    {
        using var repo = new Repository();
        repo.Git("branch", "goal/topic");
        var calls = new List<string>();
        GitCli.GitResult Count(string directory, IReadOnlyList<string> args)
        {
            calls.Add(string.Join(' ', args));
            return RunGit(directory, args);
        }

        using var cold = GoalGitFactIndex.Build(repo.Root, "main", Count, coldFactReader: new GoalGitColdFactReader());
        Assert.Empty(calls);
        Assert.True(cold.IsAvailable);

        calls.Clear();
        using var git = GoalGitFactIndex.Build(repo.Root, "main", Count);
        Assert.Equal(ColdQueries, calls.ToArray());
        AssertSameFacts(git.Snapshot, cold.Snapshot);
    }

    [Fact]
    public void Build_AvailableColdReaderWithFailedMergedQuery_KeepsEvidenceUnavailable()
    {
        using var repo = new Repository();
        const string branch = "goal/topic";
        repo.Git("branch", branch);
        repo.Git("checkout", "--detach", "HEAD");
        var tip = repo.Git("rev-parse", "refs/heads/main").Trim();
        var calls = new List<string>();
        GitCli.GitResult FailFirstMergedQuery(string directory, IReadOnlyList<string> args)
        {
            var command = string.Join(' ', args);
            calls.Add(command);
            return command == MergedQuery && calls.Count == 1
                ? new GitCli.GitResult(1, branch + "\n", "Merged query failed")
                : RunGit(directory, args);
        }

        using var index = GoalGitFactIndex.Build(repo.Root, "main", FailFirstMergedQuery,
            coldFactReader: new GoalGitColdFactReader());
        Assert.Equal(new[] { MergedQuery }, calls.ToArray());
        Assert.False(index.IsAvailable);
        Assert.Empty(index.Snapshot.MergedGoalBranches);
        Assert.Equal(tip, index.MainSha);
        Assert.Equal(tip, index.Snapshot.GoalBranchTips[branch]);
        Assert.Contains(repo.Root, (IReadOnlySet<string>)index.Snapshot.RegisteredWorktreePaths);
    }

    private static GitCli.GitResult RunGit(string directory, IReadOnlyList<string> arguments)
    {
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(directory, arguments);
        InfrastructureTestSupport.RequireCompleteGitOutput(result);
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)}: {result.StandardError}; {result}");
        return new GitCli.GitResult(0, result.StandardOutput, result.StandardError);
    }

    private static void AssertSameFacts(GoalGitFactSnapshot expected, GoalGitFactSnapshot actual)
    {
        Assert.Equal(expected.IsGitWorkTree, actual.IsGitWorkTree);
        Assert.Equal(expected.EvidenceAvailable, actual.EvidenceAvailable);
        Assert.Equal(expected.MainSha, actual.MainSha);
        Assert.Equal(expected.GoalBranchTips.OrderBy(tip => tip.Key), actual.GoalBranchTips.OrderBy(tip => tip.Key));
        Assert.True(expected.MergedGoalBranches.SetEquals(actual.MergedGoalBranches));
        Assert.True(expected.RegisteredWorktreePaths.SetEquals(actual.RegisteredWorktreePaths));
    }

    private sealed class Repository : IDisposable
    {
        internal Repository(string objectFormat = "sha1")
        {
            Parent = SharedTestSupport.CreateTempDirectory();
            Root = Path.Combine(Parent, "repo");
            Directory.CreateDirectory(Root);
            Git("init", "-b", "main", "--template=", $"--object-format={objectFormat}");
            Git("config", "user.name", "Cold Fact Test");
            Git("config", "user.email", "cold-facts@example.test");
            Git("config", "commit.gpgsign", "false");
            Git("commit", "--allow-empty", "-m", "Initial commit");
        }

        internal string Parent { get; }
        internal string Root { get; }
        internal string Metadata(string path) => Path.Combine(Root, ".git", path);

        internal string Git(params string[] args) => RunGit(Root, args).Output;

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(Parent);
    }
}
