using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = InProcessRefReadParityTests.Repository;

// Parallel-safe: fixture-owned repositories and invocation-local launch captures.
public sealed class InProcessRefReadSiteLaunchTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void RepositoryIntegrationLanding_ReadsBranchTipWithoutLaunching()
    {
        using var repository = new Repository("packed-only");
        string[] arguments = ["rev-parse", "refs/heads/main"];
        var expected = GitOutput(repository.Root, arguments);
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected.Trim(), RepositoryIntegrationLanding.Git(repository.Root, arguments));
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void AcceptanceVerifier_ReadsVerifiedScalarWithoutLaunching()
    {
        using var repository = new Repository();
        string[] arguments = ["rev-parse", "--verify", "HEAD"];
        var expected = GitOutput(repository.Root, arguments);
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected.Trim(), GoalAcceptanceVerifier.ResolveGitScalar(repository.Root, arguments));
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void CleanupSnapshot_ReadsWorktreeTopLevelWithoutLaunching()
    {
        using var repository = new Repository();
        var expected = GitOutput(repository.Root, "rev-parse", "--show-toplevel");
        using var capture = LaunchLockTelemetry.BeginCapture();
        var actual = GoalAcceptanceVerifier.ReadGateWorktreeTopLevel(repository.Root);
        Assert.True(actual.Succeeded, actual.Error);
        Assert.Equal(expected, actual.Output);
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void RevisionReader_ReadsBranchTipWithoutLaunching()
    {
        using var repository = new Repository("packed-only");
        const string reference = "refs/heads/main";
        var expected = GitOutput(repository.Root, "rev-parse", "--verify", reference);
        using var reader = new GitRevisionReader();
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.True(reader.TryResolve(repository.Root, reference, out var actual));
        Assert.Equal(expected.Trim(), actual);
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void RootCheckoutGuard_ReadsSymbolicHeadWithoutLaunching()
    {
        using var repository = new Repository("unborn");
        var expected = GitOutput(repository.Root, "symbolic-ref", "-q", "HEAD");
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected.Trim(), RootCheckoutLandingGuard.ReadSymbolicHead(LandingExecutor.GitRunner, repository.Root));
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void RepositoryBinding_ReadsShortSymbolicHeadWithoutLaunching()
    {
        using var repository = new Repository("packed-only");
        const string key = "repo";
        var repositories = new GoalRepositorySet([key]);
        var goal = GoalId.New();
        var worktree = GoalRepositoryWorktreeLayout.WorktreePath(repository.Root, goal, key);
        Directory.CreateDirectory(worktree);
        var expected = GitOutput(repository.Root, "symbolic-ref", "--quiet", "--short", "HEAD");
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.True(GoalRepositoryBindingResolver.TryResolve(repositories, goal,
            new Dictionary<string, string> { [key] = repository.Root }, out var bindings, out var failure), failure);
        Assert.NotNull(bindings);
        Assert.Equal((worktree, expected.Trim()), bindings[key]);
        Assert.Equal(0, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void ReplaceRef_InProcessDeclines_SiteLaunchesGitAndReturnsGitAnswer()
    {
        using var repository = new Repository();
        var replacementTree = repository.ReplaceHead();
        string[] arguments = ["rev-parse", "HEAD^{tree}"];
        var expected = GitOutput(repository.Root, arguments).Trim();
        Assert.Equal(replacementTree, expected);
        Assert.False(GitMetadataLookup.TryAnswerRead(repository.Root, arguments, Environment.GetEnvironmentVariable, out _));
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected, RepositoryIntegrationLanding.Git(repository.Root, arguments));
        Assert.Equal(1, capture.Snapshot().Launches);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void UnsupportedForm_InProcessDeclines_SiteLaunchesGitAndReturnsGitAnswer()
    {
        using var repository = new Repository();
        string[] arguments = ["rev-parse", "HEAD^0"];
        var expected = GitOutput(repository.Root, arguments).Trim();
        Assert.Equal(repository.Commit, expected);
        Assert.False(GitMetadataLookup.TryAnswerRead(repository.Root, arguments, Environment.GetEnvironmentVariable, out _));
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected, RepositoryIntegrationLanding.Git(repository.Root, arguments));
        Assert.Equal(1, capture.Snapshot().Launches);
    }

    private static string GitOutput(string root, params string[] arguments)
    {
        var result = GitCli.RunDirect(root, arguments);
        Assert.True(result.ProcessStarted && result.Succeeded && !result.DrainTimedOut, result.Error);
        return result.Output;
    }
}
