using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: private repositories and memos, execution-flow-local launch windows.
public sealed class BaseClosureInProcessTreeReadTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "mcg-closure-tree", Guid.NewGuid().ToString("N"));

    [Fact]
    public void InProcessTreeRead_NestedTree_MatchesGitFallbackHash()
    {
        var commit = Seed();
        Git("config", "core.hooksPath", Path.Combine(root, "no-hooks"));
        string[] changed = ["src/App/App.cs", "notes.txt"];
        var direct = Compute(commit, changed);
        Assert.DoesNotContain("ls-tree", direct.Commands);
        Assert.Contains("cat-file", direct.Commands);

        // The stored-object reader declines replace refs. An empty directory leaves Git's view intact.
        Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "replace"));
        var fallback = Compute(commit, changed);
        Assert.Contains("ls-tree", fallback.Commands);
        Assert.Equal(fallback.Hash, direct.Hash);
    }

    [Fact]
    public void UnreadableTreeObject_FallsBackToLsTreeWithSameFailureReason()
    {
        var commit = Seed();
        var subtree = Git("rev-parse", commit + ":src/Lib");
        var path = Path.Combine(root, ".git", "objects", subtree[..2], subtree[2..]);
        var memo = new GitBaseClosureHashMemo();
        File.Move(path, path + ".held");
        try
        {
            Assert.False(InfrastructureTestSupport.RunGitProbe(root, ["ls-tree", "-r", "--full-tree", commit]).Succeeded);
            using var census = GitLaunchWindowCensus.Install();
            using var window = census.OpenWindow(nameof(UnreadableTreeObject_FallsBackToLsTreeWithSameFailureReason));
            Assert.False(GoalWorktrees.TryHashBaseClosure(root, commit, ["src/App/App.cs"], memo,
                out _, out var failure));
            Assert.Contains("ls-tree", window.Close().Subcommands.Keys);
            Assert.Equal("base-tree-unavailable", failure);
        }
        finally
        {
            File.Move(path + ".held", path);
        }
        using var recovery = GitLaunchWindowCensus.Install();
        using var retry = recovery.OpenWindow("restored subtree");
        Assert.True(GoalWorktrees.TryHashBaseClosure(root, commit, ["src/App/App.cs"], memo,
            out _, out var recoveryFailure), recoveryFailure);
        Assert.DoesNotContain("ls-tree", retry.Close().Subcommands.Keys);
    }

    [Fact]
    public void QuotedPathName_FallsBackToLsTreeWithSameHash()
    {
        var commit = Seed(includeQuotedPath: true);
        string[] changed = ["src/App/App.cs"];
        var quoted = Compute(commit, changed);
        Assert.Contains("ls-tree", quoted.Commands);
        Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "replace"));
        var fallback = Compute(commit, changed);
        Assert.Contains("ls-tree", fallback.Commands);
        Assert.Equal(fallback.Hash, quoted.Hash);
    }

    [Fact]
    public async Task SoloFixtureProduceThenBaseClosureHash_LaunchesNoLsTree()
    {
        using var fixture = new SoloAttributedFailureRouteFixture();
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow(nameof(SoloFixtureProduceThenBaseClosureHash_LaunchesNoLsTree));
        await fixture.Produce();
        Assert.True(GoalWorktrees.TryHashBaseClosure(fixture.Repo, fixture.Context.MainSha, ["README.md"],
            new GitBaseClosureHashMemo(), out _, out var failure), failure);
        Assert.DoesNotContain("ls-tree", window.Close().Subcommands.Keys);
    }

    private (string Hash, IEnumerable<string> Commands) Compute(string commit, string[] changed)
    {
        using var census = GitLaunchWindowCensus.Install();
        using var window = census.OpenWindow(nameof(Compute));
        Assert.True(GoalWorktrees.TryHashBaseClosure(root, commit, changed, new GitBaseClosureHashMemo(),
            out var hash, out var failure), failure);
        return (hash, window.Close().Subcommands.Keys);
    }

    private string Seed(bool includeQuotedPath = false)
    {
        var writer = new FixtureRepositoryWriter(root);
        writer.Initialize();
        var identity = new FixtureRepositoryWriter.Identity("Closure", "closure@example.test", DateTimeOffset.UnixEpoch);
        var baseline = writer.WriteSnapshot(new Dictionary<string, byte[]>
        {
            ["src/App/App.csproj"] = "<Project><ItemGroup><ProjectReference Include='../Lib/Lib.csproj'/></ItemGroup></Project>"u8.ToArray(),
            ["src/App/App.cs"] = "// app"u8.ToArray(),
            ["src/Lib/Lib.csproj"] = "<Project />"u8.ToArray(),
            ["src/Lib/Lib.cs"] = "// lib"u8.ToArray(),
            ["Fixture.sln"] = "solution"u8.ToArray(),
            ["notes.txt"] = "notes"u8.ToArray()
        }, [], "baseline", identity);
        Git("read-tree", baseline);
        // Stage special modes without requiring Windows symlink privileges or a submodule checkout.
        var target = writer.WriteBlob("App.cs"u8.ToArray());
        Git("update-index", "--add", "--cacheinfo", "120000", target, "src/App/link");
        Git("update-index", "--add", "--cacheinfo", "160000", baseline, "src/App/module");
        if (includeQuotedPath)
            Git("update-index", "--add", "--cacheinfo", "100644", target, "src/App/café.cs");
        return writer.WriteCommit(Git("write-tree"), [baseline], "fixture", identity, identity);
    }

    private string Git(params string[] args)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
}
