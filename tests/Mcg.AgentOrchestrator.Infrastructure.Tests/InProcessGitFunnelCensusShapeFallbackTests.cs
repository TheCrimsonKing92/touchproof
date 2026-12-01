using System.Security.Cryptography;
using static GoalRepositoryWorktreeProvisionerFixtureSeedTests;
using static InProcessGitFunnelCensusShapeParityTests;

public sealed class InProcessGitFunnelCensusShapeFallbackTests
{
    [Fact]
    public void CensusSequence_DoesNotLaunchGit()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithSeed((main, linked) =>
        {
            using var observation = InProcessGitFunnel.Observe();
            AssertServed(main, "worktree", "add", "--detach", linked, "HEAD");
            AssertServed(main, "worktree", "list", "--porcelain", "-z");
            AssertServed(linked, "diff", "HEAD");
            File.WriteAllText(Path.Combine(linked, "seed.txt"), "changed\n");
            AssertServed(linked, "status", "--porcelain=v2", "--branch");
            AssertServed(linked, "add", "seed.txt");
            Assert.Empty(observation.Launched);
            Assert.Equal(new[] { "worktree-add", "worktree-list-porcelain", "diff-head-clean", "status-porcelain", "add-detached-path" },
                observation.Served);
        });
    }

    [Theory]
    [InlineData("worktree-list")]
    [InlineData("worktree-add")]
    [InlineData("add")]
    [InlineData("status")]
    [InlineData("diff")]
    public void UnsupportedVariant_DeclinesWithoutWritesThenLaunchesGit(string variant)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithSeed((main, linked) =>
        {
            var checkout = main;
            if (variant == "add")
            {
                RunReal(main, "worktree", "add", "--detach", linked, "HEAD");
                checkout = linked;
            }
            File.WriteAllText(Path.Combine(checkout, "seed.txt"), "changed\n");
            string[] arguments = variant switch
            {
                "worktree-list" => ["worktree", "list"],
                "worktree-add" => ["worktree", "add", "--quiet", "--detach", linked, "HEAD"],
                "add" => ["add", "--force", "seed.txt"],
                "status" => ["status", "--short"],
                _ => ["diff", "--stat", "HEAD"]
            };

            var root = Path.GetDirectoryName(main)!;
            var before = Snapshot(root);
            using var observation = InProcessGitFunnel.Observe();
            Assert.False(InProcessGitFunnel.TryServe(checkout, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Equal(before, Snapshot(root));
            var result = InfrastructureTestSupport.RunGitProbe(checkout, arguments, IdentityDates);
            Assert.True(result.Succeeded, result.ToString());
            Assert.NotNull(result.ChildProcessId);
            Assert.Empty(observation.Served);
            Assert.Equal(new[] { arguments[0] }, observation.Launched);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorktreeAdd_RefNamespaceCollisionDeclinesWithoutWrites(bool reflogOnly)
    {
        if (!OperatingSystem.IsWindows()) return;
        WithSeed((main, linked) =>
        {
            RunReal(main, "branch", "topic/sub");
            if (reflogOnly) File.Delete(Path.Combine(main, ".git", "refs", "heads", "topic", "sub"));

            string[] arguments = ["worktree", "add", "-b", "topic", linked, "HEAD"];
            var root = Path.GetDirectoryName(main)!;
            var before = Snapshot(root);
            using var observation = InProcessGitFunnel.Observe();
            Assert.False(InProcessGitFunnel.TryServe(main, arguments, IdentityDates,
                () => throw new InvalidOperationException("Unexpected Git executable resolution."), out _));
            Assert.Equal(before, Snapshot(root));

            var result = InfrastructureTestSupport.RunGitProbe(main, arguments, IdentityDates);
            Assert.False(result.Succeeded, result.ToString());
            Assert.NotNull(result.ChildProcessId);
            Assert.Contains("refs/heads/topic", result.StandardError);
            Assert.Empty(observation.Served);
            Assert.Equal(new[] { "worktree" }, observation.Launched);
        });
    }

    [Fact]
    public void LaunchMeasurement_PreservesRealGitOnlyInsideItsScope()
    {
        if (!OperatingSystem.IsWindows()) return;
        WithSeed((main, _) =>
        {
            using var observation = InProcessGitFunnel.Observe();
            var launches = new GitLaunches();
            using (launches)
            {
                using var nestedObservation = InProcessGitFunnel.Observe();
                var result = InfrastructureTestSupport.RunGitProbe(main, ["status", "--porcelain"], IdentityDates);
                Assert.True(result.Succeeded, result.ToString());
                Assert.NotNull(result.ChildProcessId);
            }
            Assert.Equal(new[] { "status" }, launches.Commands);
            AssertServed(main, "status", "--porcelain");
            Assert.Equal(new[] { "status" }, observation.Launched);
            Assert.Equal(new[] { "status-porcelain" }, observation.Served);
        });
    }

    private static void AssertServed(string root, params string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(root, arguments, IdentityDates);
        Assert.True(result.Succeeded, result.ToString());
        Assert.Null(result.ChildProcessId);
        Assert.Contains("served=fixture-writer", result.EnvironmentContract);
    }

    private static string[] Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Directory.Exists(path) ? path : path + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
            .ToArray();

    private static void WithSeed(Action<string, string> test)
    {
        var root = InfrastructureTestSupport.CreateTempDirectory();
        try
        {
            var main = Path.Combine(root, "main");
            Seed(main);
            test(main, Path.Combine(root, "linked"));
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }
}
