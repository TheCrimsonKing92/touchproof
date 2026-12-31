using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;
using GitLaunches = GoalRepositoryWorktreeProvisionerFixtureSeedTests.GitLaunches;

[Collection(TestCollections.GoalAcceptanceVerifier)]
[Trait("Isolation", "GoalAcceptanceVerifier")]
public sealed class GateWorktreeTrackedPathsTests : GoalAcceptanceVerifierTestBase
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "index version")]
    [InlineData(false, "assume-valid index entry")]
    public void SnapshotMatchesGitAndLaunchesCachedOnlyOnDecline(bool linked, string? problem)
    {
        var temp = SharedTestSupport.CreateTempDirectory();
        try
        {
            var main = Directory.CreateDirectory(Path.Combine(temp, "main")).FullName;
            Git(main, "init", "--object-format=sha1");
            File.WriteAllText(Path.Combine(main, "tracked.txt"), "tracked");
            Git(main, "add", "-f", "tracked.txt");
            Git(main, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "seed");
            var root = main;
            if (linked)
            {
                root = Path.Combine(temp, "linked");
                Git(main, "worktree", "add", "--detach", root, "HEAD");
                File.WriteAllText(Path.Combine(root, "linked.txt"), "linked only");
                Git(root, "add", "-f", "linked.txt");
            }

            Git(root, "update-index", "--index-version", problem == "index version" ? "4" : "2");
            if (problem == "assume-valid index entry")
                Git(root, "update-index", "--assume-unchanged", "tracked.txt");

            var expected = Git(root, "ls-files", "-z", "--cached").Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var paths = GateWorktreeTrackedPaths.Read(root);
            if (problem is null)
            {
                Assert.NotNull(paths);
                Assert.True(paths.SetEquals(expected));
            }
            else
            {
                var bytes = File.ReadAllBytes(Path.Combine(root, ".git", "index"));
                Assert.Equal(problem, GitIndexFileReader.ReadIndex(bytes, out _, out _));
                Assert.Null(paths);
            }

            var verifier = new GoalAcceptanceVerifier((_, _, _) =>
                Task.FromResult(new GoalAcceptanceVerifier.CommandResult(0, "")), TimeProvider.System, testOverrides: TestOverrides);
            using var launches = new GitLaunches();
            var previous = GitCli.StartedInfoObserver;
            var cached = false;
            GitCli.StartedInfoObserver = start =>
            {
                previous?.Invoke(start);
                if (start.WorkingDirectory == root && start.ArgumentList.Contains("ls-files") &&
                    start.ArgumentList.Contains("--cached"))
                    cached = true;
            };
            try
            {
                var snapshot = verifier.CaptureGateWorktreeUntrackedSnapshot(root, null);
                Assert.NotNull(snapshot);
                Assert.True(snapshot.Paths.SetEquals(expected));
                Assert.Contains("ls-files", launches.Commands);
                Assert.Equal(problem is not null, cached);
            }
            finally
            {
                GitCli.StartedInfoObserver = previous;
            }
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(temp);
        }
    }

    private static string Git(string root, params string[] args)
    {
        using var realGit = InProcessGitFunnel.Observe(realOnly: true);
        var result = InfrastructureTestSupport.RunGitProbe(root, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput;
    }
}
