using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: isolated repositories, unique tree ids and thread-local launch observation.
public sealed class HeadTreeInProcessListingTests
{
    public HeadTreeInProcessListingTests() =>
        RuntimeHelpers.RunModuleConstructor(typeof(GoalWorktrees).Module.ModuleHandle);

    [Fact]
    public void ReadHead_DefaultLauncher_NestedSpecialEntries_ListsInProcessWithGitParity()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var blob = UniqueBlob(fixture);
        fixture.Git("update-index", "--add", "--cacheinfo", "100755," + blob + ",src/bin/tool");
        fixture.Git("update-index", "--add", "--cacheinfo", "120000," + blob + ",src/link");
        fixture.Git("update-index", "--add", "--cacheinfo", "160000," + GitId(fixture, "rev-parse", "HEAD") + ",vendor/module");
        var tree = GitId(fixture, "write-tree");

        var actual = MeasureWithoutListing(() =>
            WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, tree, WorktreeTreeDigest.Run));
        Assert.NotNull(actual);
        Assert.Equal("100755", actual["src/bin/tool"].Mode);
        Assert.Equal("120000", actual["src/link"].Mode);
        Assert.Equal("160000", actual["vendor/module"].Mode);
        EvictHeadCache();
        var expected = ReadThroughGit(fixture, tree);
        Assert.NotNull(expected);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ReadHead_NonEmptyReplaceRefs_LaunchesLsTreeWithLaunchPathEntries()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tree = UniqueTree(fixture);
        fixture.Git("replace", UniqueBlob(fixture), UniqueBlob(fixture));
        var expected = ReadThroughGit(fixture, tree);
        Assert.NotNull(expected);
        EvictHeadCache();
        var (actual, commands) = CaptureStarts(() =>
            WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, tree, WorktreeTreeDigest.Run));
        Assert.Contains("ls-tree", commands);
        Assert.NotNull(actual);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ReadHead_UnreadableSubtree_LaunchesLsTreeAndReturnsLaunchPathNull()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tree = UniqueTree(fixture);
        var subtree = GitId(fixture, "rev-parse", tree + ":nested");
        var path = Path.Combine(fixture.Repo, ".git", "objects", subtree[..2], subtree[2..]);
        File.Move(path, path + ".held");
        Assert.Null(ReadThroughGit(fixture, tree));
        var (actual, commands) = CaptureStarts(() =>
            WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, tree, WorktreeTreeDigest.Run));
        Assert.Contains("ls-tree", commands);
        Assert.Null(actual);
    }

    [Fact]
    public void ReadHead_CallerSuppliedRunner_InvokedOnceWithLsTree()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        var tree = UniqueTree(fixture);
        var actual = ReadThroughGit(fixture, tree);
        Assert.NotNull(actual);
        var records = fixture.Git("ls-tree", "-r", "-z", "--full-tree", tree)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(records.Length, actual.Count);
        foreach (var record in records)
        {
            var tab = record.IndexOf('\t');
            var entry = actual[record[(tab + 1)..]];
            Assert.Equal(record[..6], entry.Mode);
            Assert.Equal(record[(tab - 40)..tab], entry.Id);
        }
    }

    [Fact]
    public void TryCompute_DirtyPrimaryAndLinkedWorktrees_MatchForcedLaunchDigestWithoutLsTree()
    {
        using var fixture = new WorktreeTreeDigestFixture();
        CheckDirtyDigest(fixture);
        var linked = Path.Combine(fixture.Root, "linked");
        fixture.Git("worktree", "add", "--detach", linked, "HEAD");
        fixture.Repo = linked;
        CheckDirtyDigest(fixture);
    }

    private static void CheckDirtyDigest(WorktreeTreeDigestFixture fixture)
    {
        var tracked = Path.Combine(fixture.Repo, "tracked.txt");
        File.WriteAllText(tracked, Guid.NewGuid().ToString("N") + "\n");
        fixture.Git("commit", "-am", "unique head");
        File.AppendAllText(tracked, "dirty\n");
        var tree = GitId(fixture, "rev-parse", "HEAD^{tree}");

        // Injecting a digest runner bypasses the scan. Prime only its listing via real Git.
        Assert.NotNull(ReadThroughGit(fixture, tree));
        var expected = fixture.Compute();
        EvictHeadCache();
        var actual = MeasureWithoutListing(() => fixture.Compute());
        Assert.Equal(expected, actual);
    }

    private static IReadOnlyDictionary<string, WorktreeDirtyTreeHasher.Entry>? ReadThroughGit(
        WorktreeTreeDigestFixture fixture, string tree)
    {
        var calls = new List<string[]>();
        var (entries, commands) = CaptureStarts(() => WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, tree,
            (root, environment, args) =>
            {
                calls.Add(args);
                return WorktreeTreeDigest.Run(root, environment, args);
            }));
        Assert.Equal("ls-tree", Assert.Single(calls)[0]);
        Assert.Contains("ls-tree", commands);
        return entries;
    }

    private static T MeasureWithoutListing<T>(Func<T> operation)
    {
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow(nameof(HeadTreeInProcessListingTests));
        var (result, commands) = CaptureStarts(operation);
        Assert.DoesNotContain("ls-tree", window.Close().Subcommands.Keys);
        Assert.DoesNotContain("ls-tree", commands);
        return result;
    }

    private static (T Result, List<string> Commands) CaptureStarts<T>(Func<T> operation)
    {
        var commands = new List<string>();
        var previous = GitCli.StartInfoObserver;
        GitCli.StartInfoObserver = start =>
        {
            commands.Add(start.ArgumentList[GitCli.HardeningArguments.Count]);
            previous?.Invoke(start);
        };
        try { return (operation(), commands); }
        finally { GitCli.StartInfoObserver = previous; }
    }

    private static void EvictHeadCache()
    {
        // UniqueTree stages a file, so keep eviction writes out of the measured worktree.
        using var fixture = new WorktreeTreeDigestFixture();
        // Eight distinct successful fills displace the prior id without a global reset.
        for (var i = 0; i < 8; i++)
            Assert.NotNull(WorktreeDirtyTreeHasher.ReadHead(fixture.Repo, UniqueTree(fixture), WorktreeTreeDigest.Run));
    }

    private static string UniqueTree(WorktreeTreeDigestFixture fixture)
    {
        fixture.Git("update-index", "--add", "--cacheinfo", "100644," + UniqueBlob(fixture) + ",nested/file");
        return GitId(fixture, "write-tree");
    }

    private static string UniqueBlob(WorktreeTreeDigestFixture fixture)
    {
        File.WriteAllText(Path.Combine(fixture.Repo, "identity"), Guid.NewGuid().ToString("N"));
        return GitId(fixture, "hash-object", "-w", "identity");
    }

    private static string GitId(WorktreeTreeDigestFixture fixture, params string[] args) => fixture.Git(args).Trim();
}
