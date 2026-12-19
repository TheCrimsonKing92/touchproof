using System.Text;
using static WorkerDispatchTestsSeededRepositoryFactory;

public sealed class InProcessGitFunnelCensusShapeParityTests
{
    internal static readonly IReadOnlyDictionary<string, string> IdentityDates = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_DATE"] = "2026-01-02T03:04:05+00:00",
        ["GIT_COMMITTER_DATE"] = "2026-01-02T03:04:05+00:00"
    };

    [Theory]
    [InlineData("worktree-list-porcelain", "list")]
    [InlineData("worktree-list-porcelain", "list-z")]
    [InlineData("worktree-list-porcelain", "list-multiple")]
    [InlineData("worktree-list-porcelain", "list-z-multiple")]
    [InlineData("worktree-add", "existing")]
    [InlineData("worktree-add", "new")]
    [InlineData("worktree-add", "detach")]
    [InlineData("add-detached-path", "add")]
    [InlineData("status-porcelain", "status")]
    [InlineData("status-porcelain", "status-branch")]
    [InlineData("diff-head-clean", "diff")]
    public void CandidateAndRealGit_ProduceIdenticalOutputAndRepositoryState(string shape, string variant)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var actual = Run(root, variant, realOnly: false);
            Reset(root);
            var expected = Run(root, variant, realOnly: true);
            Assert.Equal(new[] { shape }, actual.Served);
            Assert.Empty(actual.Launched);
            Assert.Empty(expected.Served);
            Assert.Equal(new[] { actual.Result.Arguments![0] }, expected.Launched);
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.StandardOutput, actual.Result.StandardOutput);
            Assert.Equal(expected.Result.StandardError, actual.Result.StandardError);
            Assert.Equal(expected.State, actual.State);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (GitProbeResult Result, string[] Served, string[] Launched, string[] State)
        Run(string root, string variant, bool realOnly)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        var listedLast = Path.Combine(root, "Z-parent", "a-linked");
        var listedFirst = Path.Combine(root, "_parent", "z-linked");
        Seed(main);
        RunReal(main, "branch", "spare");
        var checkout = main;
        if (variant is "list" or "list-z" or "add" or "status-branch")
        {
            RunReal(main, "worktree", "add", "--detach", linked, "HEAD");
            if (variant != "list") checkout = linked;
        }
        if (variant is "list-multiple" or "list-z-multiple")
        {
            RunReal(main, "worktree", "add", "--detach", listedLast, "HEAD");
            RunReal(main, "worktree", "add", "--detach", listedFirst, "HEAD");
            var registrations = Path.Combine(main, ".git", "worktrees");
            Assert.Equal(new[] { "a-linked", "z-linked" },
                Directory.EnumerateDirectories(registrations).Select(Path.GetFileName));
        }
        if (variant is "add" or "status" or "status-branch")
            File.WriteAllText(Path.Combine(checkout, "seed.txt"), "modified\n");
        if (variant == "status")
        {
            Directory.CreateDirectory(Path.Combine(main, "notes"));
            File.WriteAllText(Path.Combine(main, "notes", "draft.txt"), "draft\n");
        }
        string[] arguments = variant switch
        {
            "list" or "list-multiple" => ["worktree", "list", "--porcelain"],
            "list-z" or "list-z-multiple" => ["worktree", "list", "--porcelain", "-z"],
            "existing" => ["worktree", "add", linked, "spare"],
            "new" => ["worktree", "add", "-b", "topic", linked, "main"],
            "detach" => ["worktree", "add", "--detach", linked, "HEAD"],
            "add" => ["add", "seed.txt"],
            "status" => ["status", "--porcelain"],
            "status-branch" => ["status", "--porcelain=v2", "--branch"],
            _ => ["diff", "HEAD"]
        };
        GitProbeResult result;
        string[] served, launched;
        using (var observation = InProcessGitFunnel.Observe(realOnly))
        {
            result = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            served = observation.Served;
            launched = observation.Launched;
        }

        var git = Path.Combine(main, ".git");
        var state = new List<string>
        {
            RunReal(main, "show-ref"),
            RunReal(main, "worktree", "list", "--porcelain", "-z"),
            RunReal(main, "cat-file", "--batch-all-objects", "--batch-check"),
            RunReal(main, "fsck", "--strict")
        };
        foreach (var directory in new[] { main, linked, listedFirst, listedLast }.Where(Directory.Exists))
        {
            var writer = new FixtureRepositoryWriter(directory);
            state.Add(File.ReadAllText(Path.Combine(writer.GitDirectory, "HEAD")));
            state.Add(RunReal(directory, "rev-parse", "HEAD"));
            state.Add(RunReal(directory, "ls-files", "--stage"));
            state.Add(RunReal(directory, "status", "--porcelain=v2", "--branch"));
        }
        foreach (var path in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(git, path).Replace('\\', '/');
            if (relative.StartsWith("logs/", StringComparison.Ordinal) || relative.Contains("/logs/", StringComparison.Ordinal) ||
                relative.StartsWith("worktrees/", StringComparison.Ordinal) && Path.GetFileName(path) is "ORIG_HEAD" or "gitdir" or "commondir")
                state.Add(relative + "=" + File.ReadAllText(path));
        }
        return (result, served, launched, state.ToArray());
    }

    internal static void Seed(string main)
    {
        Directory.CreateDirectory(main);
        InProcessGitFunnelSeedTemplate.CopyTo(main);
    }

    // Each fact owns its repositories and observes only launches in its own execution context.
    [Fact]
    public void CopiedSeed_MatchesRealGitSeed_WhenClean()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var legacy = Path.Combine(root, "legacy");
            var copied = Path.Combine(root, "copied");
            BuildSeedPair(legacy, copied);

            Assert.Equal(RunReal(legacy, "rev-parse", "HEAD"), RunReal(copied, "rev-parse", "HEAD"));
            Assert.Equal(RunReal(legacy, "fsck", "--strict"), RunReal(copied, "fsck", "--strict"));
            Assert.Equal(RunReal(legacy, "ls-files", "--stage"), RunReal(copied, "ls-files", "--stage"));
            Assert.Equal(RunReal(legacy, "status", "--porcelain=v2", "--branch"),
                RunReal(copied, "status", "--porcelain=v2", "--branch"));
            Assert.Equal(RunReal(legacy, "reflog", "show", "--all"), RunReal(copied, "reflog", "show", "--all"));
            Assert.Equal(File.ReadAllBytes(Path.Combine(legacy, ".git", "config")),
                File.ReadAllBytes(Path.Combine(copied, ".git", "config")));
            Assert.Equal(HookEntries(legacy), HookEntries(copied));

            var files = WorkFilePaths(legacy);
            Assert.Equal(files, WorkFilePaths(copied));
            foreach (var file in files)
            {
                Assert.Equal(File.ReadAllBytes(Path.Combine(legacy, file)), File.ReadAllBytes(Path.Combine(copied, file)));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void CopiedSeed_MatchesRealGitSeed_WhenDirtied()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var legacy = Path.Combine(root, "legacy");
            var copied = Path.Combine(root, "copied");
            BuildSeedPair(legacy, copied);
            DirtySeed(legacy);
            DirtySeed(copied);

            Assert.Equal(RunReal(legacy, "status", "--porcelain=v1", "-z", "--untracked-files=all"),
                RunReal(copied, "status", "--porcelain=v1", "-z", "--untracked-files=all"));
            Assert.Equal(RunReal(legacy, "ls-files", "--stage"), RunReal(copied, "ls-files", "--stage"));
            Assert.Equal(RunReal(legacy, "fsck", "--strict"), RunReal(copied, "fsck", "--strict"));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void CopiedSeeds_LaunchNoGitAndStayIndependent()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            Seed(Path.Combine(root, "warmup"));
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            using (var observation = InProcessGitFunnel.Observe(realOnly: true))
            {
                Seed(first);
                Seed(second);
                Assert.Empty(observation.Launched);
                Assert.Empty(observation.Served);
            }

            var head = RunReal(first, "rev-parse", "HEAD");
            var config = File.ReadAllBytes(Path.Combine(first, ".git", "config"));
            var index = File.ReadAllBytes(Path.Combine(first, ".git", "index"));
            File.WriteAllText(Path.Combine(first, "isolation.txt"), "isolation\n");
            RunReal(first, "add", "isolation.txt");
            RunReal(first, "commit", "-m", "Isolation");
            RunReal(first, "config", "user.name", "Isolation Tests");
            Assert.NotEqual(head, RunReal(first, "rev-parse", "HEAD"));
            Assert.NotEqual(config, File.ReadAllBytes(Path.Combine(first, ".git", "config")));
            Assert.NotEqual(index, File.ReadAllBytes(Path.Combine(first, ".git", "index")));

            var third = Path.Combine(root, "third");
            Seed(third);
            foreach (var untouched in new[] { second, third })
            {
                Assert.Equal(head, RunReal(untouched, "rev-parse", "HEAD"));
                Assert.Equal(config, File.ReadAllBytes(Path.Combine(untouched, ".git", "config")));
                Assert.Equal(index, File.ReadAllBytes(Path.Combine(untouched, ".git", "index")));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static void BuildSeedPair(string legacy, string copied)
    {
        SeedWithRealGitSteps(legacy);
        using var observation = InProcessGitFunnel.Observe(realOnly: true);
        Seed(copied);
        Assert.Empty(observation.Launched);
        Assert.Empty(observation.Served);
    }

    private static void SeedWithRealGitSteps(string main)
    {
        Directory.CreateDirectory(main);
        RunReal(main, "init", "-b", "main");
        RunReal(main, "config", "user.name", "Census Tests");
        RunReal(main, "config", "user.email", "census@example.com");
        File.WriteAllText(Path.Combine(main, "seed.txt"), "seed\n", new UTF8Encoding(false));
        RunReal(main, "add", "seed.txt");
        RunReal(main, "commit", "-m", "Seed");
    }

    private static string[] HookEntries(string root)
    {
        var hooks = Path.Combine(root, ".git", "hooks");
        return Directory.EnumerateFileSystemEntries(hooks, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(hooks, path))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] WorkFilePaths(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Where(path => !path.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal).ToArray();

    private static void DirtySeed(string root)
    {
        File.WriteAllText(Path.Combine(root, "seed.txt"), "modified\n");
        File.WriteAllText(Path.Combine(root, "staged.txt"), "staged\n");
        RunReal(root, "add", "staged.txt");
        File.WriteAllText(Path.Combine(root, "untracked.txt"), "untracked\n");
    }

    internal static string RunReal(string root, params string[] arguments)
    {
        using var real = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments, IdentityDates);
        Assert.NotNull(result.ChildProcessId);
        Assert.True(result.Succeeded, result.ToString());
        return result.StandardOutput;
    }

    private static void Reset(string root)
    {
        SharedTestSupport.RemoveTempDirectory(root);
        Directory.CreateDirectory(root);
    }
}
