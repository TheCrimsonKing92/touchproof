using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

public sealed class InProcessGitFunnelGeneralFormsParityTests
{
    public static TheoryData<string, string> Forms => new()
    {
        { "add-paths", "add-ignore-aware" },
        { "add-directory", "add-ignore-aware" },
        { "add-dot", "add-ignore-aware" },
        { "add-A", "add-ignore-aware" },
        { "add-all", "add-ignore-aware" },
        { "add-linked", "add-ignore-aware" },
        { "add-detached-all", "add-ignore-aware" },
        { "add-beside-nested-worktree", "add-ignore-aware" },
        { "status-v1", "status-porcelain-general" },
        { "status-v2", "status-porcelain-general" },
        { "status-linked", "status-porcelain-general" },
        { "status-nested-worktree", "status-porcelain-general" },
        { "status-with-auto-merge-tree", "status-porcelain-general" },
        { "diff-context", "diff-head-patch" },
        { "diff-no-newline", "diff-head-patch" },
        { "diff-add", "diff-head-patch" },
        { "diff-delete", "diff-head-patch" },
        { "diff-with-auto-merge-tree", "diff-head-patch" }
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public void GeneralForm_MatchesRealGitOutputAndState(string variant, string shape)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var actual = Run(root, variant, realOnly: false);
            SharedTestSupport.RemoveTempDirectory(root);
            Directory.CreateDirectory(root);
            var expected = Run(root, variant, realOnly: true);

            Assert.Equal(new[] { shape }, actual.Served);
            Assert.Empty(actual.Launched);
            Assert.Null(actual.Result.ChildProcessId);
            Assert.Empty(expected.Served);
            Assert.Equal(new[] { expected.Command }, expected.Launched);
            Assert.NotNull(expected.Result.ChildProcessId);
            Assert.True(expected.Result.Succeeded, expected.Result.ToString());
            Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
            Assert.Equal(expected.Result.StandardOutput, actual.Result.StandardOutput);
            Assert.Equal(expected.Result.StandardError, actual.Result.StandardError);
            Assert.Equal(expected.Result.StandardOutputByteCount, actual.Result.StandardOutputByteCount);
            Assert.Equal(expected.Result.StandardErrorByteCount, actual.Result.StandardErrorByteCount);
            if (shape == "diff-head-patch") Assert.Contains("@@ ", actual.Result.StandardOutput);
            Assert.Equal(expected.State, actual.State);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Fact]
    public void AddExplicitPath_LeavesOtherCleanEntriesReadyForReadTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            Seed(root);
            RunReal(root, "switch", "-c", "candidate");
            File.WriteAllText(Path.Combine(root, "seed.txt"), "candidate content\n");
            RunReal(root, "commit", "-am", "Change seed");
            RunReal(root, "switch", "main");
            File.WriteAllText(Path.Combine(root, ".gitignore"), ".orchestrator/\n");
            File.WriteAllText(Path.Combine(root, "unrelated.txt"), "other goal\n");

            using var observation = InProcessGitFunnel.Observe();
            var result = InfrastructureTestSupport.RunGitProbe(root, ["add", "unrelated.txt"], IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            Assert.Equal(new[] { "add-ignore-aware" }, observation.Served);
            Assert.Empty(observation.Launched);

            RunReal(root, "read-tree", "-m", "-u", "HEAD", "candidate");
            Assert.Equal("candidate content\n", File.ReadAllText(Path.Combine(root, "seed.txt")));
            Assert.Equal("unrelated.txt", RunReal(root, "diff", "--cached", "--name-only", "candidate").TrimEnd('\r', '\n'));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static (GitProbeResult Result, string Command, string[] Served, string[] Launched, string[] State)
        Run(string root, string variant, bool realOnly)
    {
        var (checkout, arguments) = FixtureGeneralGitScenario.SeedForm(root, variant);
        GitProbeResult result;
        string[] served, launched;
        using (var observation = InProcessGitFunnel.Observe(realOnly))
        {
            result = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            served = observation.Served;
            launched = observation.Launched;
        }

        var main = Path.Combine(root, "main");
        var git = Path.Combine(main, ".git");
        var state = new List<string>
        {
            RunReal(main, "show-ref"),
            RunReal(main, "worktree", "list", "--porcelain", "-z"),
            RunReal(main, "cat-file", "--batch-all-objects", "--batch-check"),
            RunReal(main, "fsck", "--strict")
        };
        foreach (var directory in new[] { main, checkout }.Distinct(StringComparer.Ordinal))
        {
            var writer = new FixtureRepositoryWriter(directory);
            state.Add(File.ReadAllText(Path.Combine(writer.GitDirectory, "HEAD")));
            state.Add(RunReal(directory, "rev-parse", "HEAD"));
            state.Add(RunReal(directory, "ls-files", "--stage"));
            state.Add(RunReal(directory, "status", "--porcelain=v2", "--branch"));
            var autoMerge = Path.Combine(writer.GitDirectory, "AUTO_MERGE");
            state.Add(File.Exists(autoMerge) ? File.ReadAllText(autoMerge) : "");
        }
        foreach (var path in Directory.EnumerateFiles(git, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(git, path).Replace('\\', '/');
            if (relative.StartsWith("logs/", StringComparison.Ordinal) || relative.Contains("/logs/", StringComparison.Ordinal) ||
                relative.StartsWith("worktrees/", StringComparison.Ordinal) && Path.GetFileName(path) is "ORIG_HEAD" or "gitdir" or "commondir")
                state.Add(relative + "=" + File.ReadAllText(path));
        }
        return (result, arguments[0], served, launched, state.ToArray());
    }
}
