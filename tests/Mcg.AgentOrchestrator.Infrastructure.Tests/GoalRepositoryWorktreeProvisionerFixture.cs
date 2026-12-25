using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

internal sealed class GoalRepositoryWorktreeProvisionerFixture : IDisposable
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, string>?> CommitEnvironment = new();

    internal string Root { get; } = SharedTestSupport.CreateTempDirectory();
    internal string CheckoutPath => Path.Combine(Root, "checkout");
    internal string IntegrationBranch { get; }

    internal GoalRepositoryWorktreeProvisionerFixture(string integrationBranch = "main",
        MultiRepositoryAcceptanceGateSeedTemplate.RepositoryRole? startingPoint = null)
    {
        IntegrationBranch = integrationBranch;
        try
        {
            if (startingPoint is { } role)
            {
                if (integrationBranch != "main")
                    throw new ArgumentException("Acceptance gate seed requires the main branch.", nameof(integrationBranch));
                MultiRepositoryAcceptanceGateSeedTemplate.CopyTo(CheckoutPath, role);
                return;
            }

            if (GoalRepositoryWorktreeProvisionerSeedTemplate.TryCopyTo(CheckoutPath, integrationBranch))
                return;

            Directory.CreateDirectory(CheckoutPath);
            Git("init", "-b", integrationBranch);
            Git("config", "user.name", "Worktree Provisioner Tests");
            Git("config", "user.email", "provisioner@example.com");
            Git("config", "commit.gpgsign", "false");
            Git("config", "core.autocrlf", "false");
            File.WriteAllText(Path.Combine(CheckoutPath, "example.txt"), "seed\n");
            Git("add", "example.txt");
            Git("commit", "-m", "Seed repository");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string WorktreePath(GoalId goal, string key) =>
        GoalRepositoryWorktreeLayout.WorktreePath(CheckoutPath, goal, key);

    internal string Branches() => Git("for-each-ref", "--format=%(refname) %(objectname)", "refs/heads");
    internal string Worktrees() => Git("worktree", "list", "--porcelain");
    internal string Git(params string[] arguments) => Run(CheckoutPath, arguments);

    internal string ReadTree(string revision) => ReadTree(revision, out _);

    internal string ReadTree(string revision, out GitCli.GitResult? fallback)
    {
        fallback = null;
        if (FixtureCommitTreeReader.TryRead(CheckoutPath, revision, out var tree)) return tree;
        fallback = GitCli.Run(CheckoutPath, "rev-parse", revision);
        return RevisionOutput(fallback.Value);
    }

    internal static string Run(string directory, params string[] arguments)
    {
        if (arguments.FirstOrDefault() != "rev-parse")
            return RunProbe(directory, arguments);

        // Landing checks use the product's revision lookup, including its metadata fast path.
        return RevisionOutput(GitCli.Run(directory, arguments));
    }

    private static string RevisionOutput(GitCli.GitResult result)
    {
        Assert.True(result.Succeeded && !result.DrainTimedOut && result.ProcessStarted, result.Error);
        return result.Output.TrimEnd('\r', '\n');
    }

    private static string RunProbe(string directory, string[] arguments)
    {
        var result = InfrastructureTestSupport.RunGitProbe(directory, arguments, CommitEnvironment.Value);
        Assert.True(result.Succeeded && !result.DrainTimedOut && result.ProcessStarted, result.StandardError);
        Assert.False(result.StandardOutputTruncated, result.Command);
        return result.StandardOutput.TrimEnd('\r', '\n');
    }

    internal static IDisposable WithCommitDates(string date) => new CommitDateScope(date);

    private sealed class CommitDateScope : IDisposable
    {
        private readonly IReadOnlyDictionary<string, string>? previous = CommitEnvironment.Value;

        internal CommitDateScope(string date) => CommitEnvironment.Value = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_DATE"] = date,
            ["GIT_COMMITTER_DATE"] = date
        };

        public void Dispose() => CommitEnvironment.Value = previous;
    }

    internal static string CommitChange(string path, string content = "changed\n")
    {
        File.WriteAllText(Path.Combine(path, "example.txt"), content);
        Run(path, "add", "example.txt");
        Run(path, "commit", "-m", "Change example");
        return !GitPathQuery.RefusingEnvironmentVariables.Any(name => Environment.GetEnvironmentVariable(name) is not null) &&
               FixtureRefFileReader.TryRead(path, "HEAD", out var head)
            ? head
            : RunProbe(path, ["rev-parse", "HEAD"]);
    }

    internal static Dictionary<string, string> Checkouts(
        GoalRepositoryWorktreeProvisionerFixture alpha, GoalRepositoryWorktreeProvisionerFixture beta) =>
        new(StringComparer.Ordinal) { ["beta"] = beta.CheckoutPath, ["alpha"] = alpha.CheckoutPath };

    internal void AssertAbsent(GoalId goal, string key)
    {
        var path = WorktreePath(goal, key);
        Assert.False(Path.Exists(path));
        var branch = GoalRepositoryWorktreeLayout.BranchName(goal, key);
        var result = GitCli.Run(CheckoutPath, "show-ref", "--verify", "--quiet", "refs/heads/" + branch);
        Assert.Equal(1, result.ExitCode);
        Assert.False(result.DrainTimedOut);
        Assert.DoesNotContain("branch refs/heads/" + branch + "\n", Worktrees() + "\n");
        var paths = Git("worktree", "list", "--porcelain", "-z").Split('\0')
            .Where(field => field.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(field => Path.GetFullPath(field[9..]));
        Assert.DoesNotContain(paths, registeredPath => string.Equals(Path.GetFullPath(path), registeredPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(Path.Combine(CheckoutPath, ".git"))) return;
            var fields = Git("worktree", "list", "--porcelain", "-z").Split('\0');
            foreach (var field in fields.Where(field => field.StartsWith("worktree ", StringComparison.Ordinal)))
            {
                var path = Path.GetFullPath(field[9..]);
                if (path.Equals(Path.GetFullPath(CheckoutPath), StringComparison.OrdinalIgnoreCase)) continue;
                Assert.StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, path, StringComparison.OrdinalIgnoreCase);
                Git("worktree", "remove", "--force", "--force", path);
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(Root); }
    }
}
