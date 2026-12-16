using System.Globalization;
using System.Text;
using static InProcessGitFunnelCensusShapeParityTests;
using static WorkerDispatchTestsSeededRepositoryFactory;

[LiveTreeStructural]
public sealed class InProcessGitFunnelCheckoutRepositoryStateParityTests
{
    [Fact]
    public void Census_RanksLaunchRowsByCountAndNamesCheckoutRefusals()
    {
        var path = Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "docs", "triage",
            "git-funnel-fallthrough-census-2026-12-15.md");
        var rows = File.ReadLines(path).Where(line => line.StartsWith("| ", StringComparison.Ordinal)).Skip(2).ToArray();
        Assert.NotEmpty(rows);
        var previousCount = int.MaxValue;
        var checkoutRows = new HashSet<(string Shape, string Cause)>();
        foreach (var row in rows)
        {
            var cells = row.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            Assert.Equal(7, cells.Length);
            var count = int.Parse(cells[3], CultureInfo.InvariantCulture);
            Assert.InRange(count, 1, previousCount);
            previousCount = count;
            if (cells[0] == "checkout")
            {
                var cause = cells[2].Trim('`');
                if (cause == "-")
                {
                    Assert.Equal($"unsupported-shape {count}", cells[6]);
                }
                else
                {
                    Assert.Contains(cause, new[] { "registered-linked-worktrees", "packed-refs",
                        "linked-worktree-caller", "dirty-or-unreadable-working-tree", "other" });
                    Assert.Equal($"repository-state {count}", cells[6]);
                }
                Assert.True(checkoutRows.Add((cells[1], cells[2])), row);
            }
        }
        Assert.NotEmpty(checkoutRows);
    }

    [Theory]
    [InlineData("checkout-existing", "checkout main")]
    [InlineData("checkout-existing", "checkout topic")]
    [InlineData("checkout-new", "checkout -b feature topic")]
    public void UnoccupiedCheckout_MatchesRealGitWithoutLaunching(string shape, string command)
    {
        if (!OperatingSystem.IsWindows()) return;
        AssertServedParity(shape, command);
    }

    [Theory]
    [InlineData("checkout-existing", "checkout spare", "checkout held")]
    [InlineData("checkout-new", "checkout -b feature main", "checkout -b held main")]
    public void OccupiedCheckout_LaunchesRealGitBeforeWriting(string shape, string unoccupied, string occupied)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Use the same seeded layout to show that occupancy changes the dispatch decision.
        AssertServedParity(shape, unoccupied);

        var (actual, expected) = RunPair(occupied, checkBeforeLaunch: true);
        Assert.Empty(actual.Served);
        Assert.Equal(new InProcessGitFunnel.LaunchRecord("checkout", "repository-state", shape), Assert.Single(actual.Launches));
        Assert.NotNull(actual.Result.ChildProcessId);
        Assert.Equal(128, actual.Result.ExitCode);
        AssertParity(expected, actual);
    }

    private static void AssertServedParity(string shape, string command)
    {
        var (actual, expected) = RunPair(command, checkBeforeLaunch: false);
        Assert.Equal(shape, Assert.Single(actual.Served));
        Assert.Empty(actual.Launches);
        Assert.Null(actual.Result.ChildProcessId);
        Assert.Equal(0, actual.Result.ExitCode);
        AssertParity(expected, actual);
    }

    private static void AssertParity(CheckoutRun expected, CheckoutRun actual)
    {
        Assert.Empty(expected.Served);
        Assert.Equal("checkout", Assert.Single(expected.Launches).Command);
        Assert.NotNull(expected.Result.ChildProcessId);
        Assert.Equal(expected.Result.ExitCode, actual.Result.ExitCode);
        AssertStreamsEqual(expected.Result, actual.Result);
        Assert.Equal(expected.State, actual.State);
    }

    private static void AssertStreamsEqual(GitProbeResult expected, GitProbeResult actual)
    {
        Assert.False(expected.StandardOutputTruncated || expected.StandardErrorTruncated);
        Assert.False(actual.StandardOutputTruncated || actual.StandardErrorTruncated);
        var stdout = Encoding.UTF8.GetBytes(actual.StandardOutput);
        var stderr = Encoding.UTF8.GetBytes(actual.StandardError);
        Assert.Equal(Encoding.UTF8.GetBytes(expected.StandardOutput), stdout);
        Assert.Equal(Encoding.UTF8.GetBytes(expected.StandardError), stderr);
        Assert.Equal(expected.StandardOutputByteCount, stdout.LongLength);
        Assert.Equal(expected.StandardErrorByteCount, stderr.LongLength);
        Assert.Equal(expected.StandardOutputByteCount, actual.StandardOutputByteCount);
        Assert.Equal(expected.StandardErrorByteCount, actual.StandardErrorByteCount);
    }

    private static (CheckoutRun Actual, CheckoutRun Expected) RunPair(string command, bool checkBeforeLaunch)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var args = command.Split(' ');
            var actual = Run(root, args, realOnly: false, checkBeforeLaunch);
            SharedTestSupport.RemoveTempDirectory(root);
            return (actual, Run(root, args, realOnly: true, checkBeforeLaunch: false));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static CheckoutRun Run(string root, string[] args, bool realOnly, bool checkBeforeLaunch)
    {
        var main = Path.Combine(root, "main");
        var linked = Path.Combine(root, "linked");
        var detached = Path.Combine(root, "detached");
        Seed(main);
        RunReal(main, "branch", "spare");
        RunReal(main, "branch", "held");
        var tree = RunReal(main, "rev-parse", "HEAD^{tree}").Trim();
        var topic = RunReal(main, "commit-tree", tree, "-p", "HEAD", "-m", "Same tree").Trim();
        RunReal(main, "branch", "topic", topic);
        RunReal(main, "worktree", "add", linked, "held");
        RunReal(main, "worktree", "add", "--detach", detached, "HEAD");
        string[] worktrees = [main, linked, detached];
        var fixedTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        // These cases keep the tree, so refreshed stat data and the cache tree can match byte for byte.
        foreach (var worktree in worktrees)
        {
            var seed = Path.Combine(worktree, "seed.txt");
            File.SetCreationTimeUtc(seed, fixedTime);
            File.SetLastWriteTimeUtc(seed, fixedTime);
            RunReal(worktree, "update-index", "--refresh");
        }

        using var observation = InProcessGitFunnel.Observe(realOnly);
        if (checkBeforeLaunch)
        {
            var before = Snapshot(worktrees);
            observation.Launching += () => Assert.Equal(before, Snapshot(worktrees));
        }
        var result = InfrastructureTestSupport.RunGitProbe(main, args, IdentityDates);
        return new(result, observation.Served, observation.LaunchRecords, Snapshot(worktrees));
    }

    private static string[] Snapshot(string[] worktrees)
    {
        var state = new List<string>();
        foreach (var worktree in worktrees)
        {
            var name = Path.GetFileName(worktree);
            var git = new FixtureRepositoryWriter(worktree).GitDirectory;
            AddFile(state, $"{name}/.git/HEAD", Path.Combine(git, "HEAD"));
            AddFile(state, $"{name}/.git/index", Path.Combine(git, "index"));
            foreach (var metadata in new[] { "refs", "logs" })
            {
                var directory = Path.Combine(git, metadata);
                if (Directory.Exists(directory)) AddDirectory(state, $"{name}/.git/{metadata}", directory);
            }
            foreach (var entry in Directory.EnumerateFileSystemEntries(worktree))
            {
                var leaf = Path.GetFileName(entry);
                if (leaf == ".git") continue;
                if (Directory.Exists(entry)) AddDirectory(state, $"{name}/{leaf}", entry);
                else AddFile(state, $"{name}/{leaf}", entry);
            }
        }
        return state.Order(StringComparer.Ordinal).ToArray();
    }

    private static void AddDirectory(List<string> state, string key, string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            AddFile(state, $"{key}/{Path.GetRelativePath(directory, file)}", file);
    }

    private static void AddFile(List<string> state, string key, string file) =>
        state.Add(key + "=" + Convert.ToBase64String(File.ReadAllBytes(file)));

    private sealed record CheckoutRun(GitProbeResult Result, string[] Served,
        InProcessGitFunnel.LaunchRecord[] Launches, string[] State);
}
