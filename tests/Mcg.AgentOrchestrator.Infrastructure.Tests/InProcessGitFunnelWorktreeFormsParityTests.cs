using System.Security.Cryptography;
using System.Text;
using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

// Parallel safe. Each case owns its repository and the launch scopes are AsyncLocal.
public sealed class InProcessGitFunnelWorktreeFormsParityTests
{
    public static TheoryData<string, string, int> Forms => new()
    {
        { "remove", "worktree-remove", 0 },
        { "remove-force", "worktree-remove", 0 },
        { "add-ambiguous-start", "worktree-add-ambiguous", 0 },
        { "add-occupied-file", "worktree-add-occupied", 128 },
        { "add-occupied-directory", "worktree-add-occupied", 128 },
        { "list-locked", "worktree-list-porcelain", 0 },
        { "list-z-locked", "worktree-list-porcelain", 0 },
        { "list-prunable", "worktree-list-porcelain", 0 },
        { "list-z-prunable", "worktree-list-porcelain", 0 }
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public void WorktreeForm_MatchesRealGitAndPreservesMeasuredLaunches(string variant, string shape, int expectedExit)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (main, arguments) = SeedForm(root, variant);
            var actual = RunForm(main, arguments, realOnly: false);
            Assert.Equal(new[] { shape }, actual.Served);
            Assert.Empty(actual.Launched);
            Assert.Null(actual.Result.ChildProcessId);
            var actualState = ReadState(root, main);

            Reset(root);
            (main, arguments) = SeedForm(root, variant);
            var expected = RunForm(main, arguments, realOnly: true);
            Assert.Empty(expected.Served);
            Assert.Equal(new[] { "worktree" }, expected.Launched);
            Assert.NotNull(expected.Result.ChildProcessId);
            Assert.Equal(expectedExit, expected.Result.ExitCode);
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.Classification, actual.Result.Classification);
            Assert.Equal(expected.Result.StandardOutputByteCount, actual.Result.StandardOutputByteCount);
            Assert.Equal(expected.Result.StandardErrorByteCount, actual.Result.StandardErrorByteCount);
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Result.StandardOutput), Encoding.UTF8.GetBytes(actual.Result.StandardOutput));
            Assert.Equal(Encoding.UTF8.GetBytes(expected.Result.StandardError), Encoding.UTF8.GetBytes(actual.Result.StandardError));
            Assert.Equal(ReadState(root, main), actualState);
            AssertMeasuredLaunches(root, variant, expectedExit);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Theory]
    [InlineData("remove-dirty", 128, "contains modified or untracked files")]
    [InlineData("remove-dirty-force", 0, "")]
    [InlineData("remove-double-force", 0, "")]
    [InlineData("remove-locked", 128, "cannot remove a locked working tree")]
    [InlineData("remove-ignored", 0, "")]
    [InlineData("add-occupied-new-branch", 128, "already exists")]
    public void UnsupportedWorktreeForm_DeclinesWithoutWritesThenLaunchesGit(string variant, int expectedExit, string diagnostic)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var (main, arguments) = SeedForm(root, variant);
            var before = SnapshotFiles(root, includeIndexBytes: true);
            using var observation = InProcessGitFunnel.Observe();
            Assert.False(InProcessGitFunnel.TryServe(main, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Equal(before, SnapshotFiles(root, includeIndexBytes: true));
            Assert.Empty(observation.Launched);

            var result = InfrastructureTestSupport.RunGitProbe(main, arguments, IdentityDates);
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(expectedExit, result.ExitCode);
            if (diagnostic.Length != 0) Assert.Contains(diagnostic, result.StandardError);
            Assert.Equal(new[] { "worktree" }, observation.Launched);
            Assert.Empty(observation.Served);
            if (variant == "add-occupied-new-branch")
                Assert.True(File.Exists(Path.Combine(main, ".git", "refs", "heads", "topic")));
            if (variant == "remove-dirty")
            {
                var linked = arguments[^1];
                File.WriteAllText(Path.Combine(linked, "seed.txt"), "seed\n");
                var clean = RunForm(main, arguments, realOnly: false);
                Assert.Equal(0, clean.Result.ExitCode);
                Assert.Equal(new[] { "worktree-remove" }, clean.Served);
                Assert.Empty(clean.Launched);
                Assert.False(Directory.Exists(linked));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static void AssertMeasuredLaunches(string root, string variant, int expectedExit)
    {
        Reset(root);
        var (main, arguments) = SeedForm(root, variant);
        using (var observation = InProcessGitFunnel.Observe())
        using (var counter = InfrastructureTestSupport.CountGitProbeLaunches())
        {
            var result = InfrastructureTestSupport.RunGitProbe(main, arguments, IdentityDates);
            Assert.Equal(expectedExit, result.ExitCode);
            Assert.NotNull(result.ChildProcessId);
            Assert.Equal(1, counter.Count);
            Assert.Equal(new[] { "worktree" }, observation.Launched);
            Assert.Empty(observation.Served);
        }

        Reset(root);
        (main, arguments) = SeedForm(root, variant);
        using var launches = new GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches();
        var measured = RunForm(main, arguments, realOnly: false);
        Assert.NotNull(measured.Result.ChildProcessId);
        Assert.Equal(expectedExit, measured.Result.ExitCode);
        Assert.Equal(new[] { "worktree" }, launches.Commands);
        Assert.Equal(new[] { "worktree" }, measured.Launched);
        Assert.Empty(measured.Served);
    }

    private static (string Main, string[] Arguments) SeedForm(string root, string variant)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        Seed(main);
        if (variant == "remove-force")
        {
            RunReal(main, "branch", "spare");
            RunReal(main, "worktree", "add", linked, "spare");
            RunReal(main, "worktree", "add", "--detach", Path.Combine(root, "sibling"), "HEAD");
        }
        else if (variant.StartsWith("remove", StringComparison.Ordinal) || variant.StartsWith("list", StringComparison.Ordinal))
            RunReal(main, "worktree", "add", "--detach", linked, "HEAD");

        switch (variant)
        {
            case "remove":
                return (main, ["worktree", "remove", linked]);
            case "remove-force":
                return (main, ["worktree", "remove", "--force", linked]);
            case "remove-dirty":
            case "remove-dirty-force":
                File.WriteAllText(Path.Combine(linked, "seed.txt"), "dirty\n");
                return (main, variant == "remove-dirty"
                    ? ["worktree", "remove", linked] : ["worktree", "remove", "--force", linked]);
            case "remove-double-force":
                return (main, ["worktree", "remove", "--force", "--force", linked]);
            case "remove-locked":
                RunReal(main, "worktree", "lock", linked);
                return (main, ["worktree", "remove", linked]);
            case "remove-ignored":
                File.AppendAllText(Path.Combine(main, ".git", "info", "exclude"), "\nignored.txt\n");
                File.WriteAllText(Path.Combine(linked, "ignored.txt"), "ignored\n");
                return (main, ["worktree", "remove", linked]);
            case "add-ambiguous-start":
                RunReal(main, "tag", "spare");
                RunReal(main, "commit", "--allow-empty", "-m", "Second");
                RunReal(main, "branch", "spare");
                return (main, ["worktree", "add", "--detach", linked, "spare"]);
            case "add-occupied-file":
                File.WriteAllText(linked, "occupied\n");
                return (main, ["worktree", "add", "--detach", linked, "HEAD"]);
            case "add-occupied-directory":
            case "add-occupied-new-branch":
                Directory.CreateDirectory(linked);
                File.WriteAllText(Path.Combine(linked, "existing.txt"), "occupied\n");
                RunReal(main, "branch", "spare");
                return (main, variant == "add-occupied-directory"
                    ? ["worktree", "add", linked, "spare"] : ["worktree", "add", "-b", "topic", linked, "HEAD"]);
            case "list-locked":
                RunReal(main, "worktree", "lock", "--reason", "Fixture lock", linked);
                return (main, ["worktree", "list", "--porcelain"]);
            case "list-z-locked":
                RunReal(main, "worktree", "lock", linked);
                return (main, ["worktree", "list", "--porcelain", "-z"]);
            case "list-prunable":
            case "list-z-prunable":
                SharedTestSupport.RemoveTempDirectory(linked);
                return (main, variant == "list-prunable"
                    ? ["worktree", "list", "--porcelain"] : ["worktree", "list", "--porcelain", "-z"]);
            default:
                throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown worktree form.");
        }
    }

    private static (GitProbeResult Result, string[] Served, string[] Launched)
        RunForm(string main, string[] arguments, bool realOnly)
    {
        using var observation = InProcessGitFunnel.Observe(realOnly);
        var result = InfrastructureTestSupport.RunGitProbe(main, arguments, IdentityDates);
        return (result, observation.Served, observation.Launched);
    }

    private static string[] ReadState(string root, string main)
    {
        var state = new List<string>
        {
            RunReal(main, "show-ref"),
            RunReal(main, "worktree", "list", "--porcelain", "-z"),
            RunReal(main, "cat-file", "--batch-all-objects", "--batch-check"),
            RunReal(main, "fsck", "--strict")
        };
        foreach (var checkout in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (!Path.Exists(Path.Combine(checkout, ".git"))) continue;
            state.Add(RunReal(checkout, "rev-parse", "HEAD"));
            state.Add(RunReal(checkout, "status", "--porcelain=v2", "--branch"));
        }
        // As in the census parity harness, use Git's index entries because the raw index contains checkout stat times.
        state.Add(RunReal(main, "ls-files", "--stage", "-z"));
        var registrations = Path.Combine(main, ".git", "worktrees");
        if (Directory.Exists(registrations))
            foreach (var registration in Directory.EnumerateDirectories(registrations).Order(StringComparer.Ordinal))
                state.Add(RunReal(main, "--git-dir=" + registration, "--work-tree=" + main, "ls-files", "--stage", "-z"));
        state.AddRange(SnapshotFiles(root, includeIndexBytes: false));
        return state.ToArray();
    }

    private static string[] SnapshotFiles(string root, bool includeIndexBytes) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path =>
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                return Directory.Exists(path) ? relative + "/" :
                    !includeIndexBytes && (relative == "main/.git/index" ||
                        relative.StartsWith("main/.git/worktrees/", StringComparison.Ordinal) && Path.GetFileName(path) == "index")
                        ? relative : relative + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            }).ToArray();

    private static void Reset(string root)
    {
        SharedTestSupport.RemoveTempDirectory(root);
        Directory.CreateDirectory(root);
    }
}
