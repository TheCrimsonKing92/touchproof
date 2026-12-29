using Mcg.AgentOrchestrator.Infrastructure;

public sealed class AcceptanceGitScalarResolverInProcessTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void Resolve_OutsideAnyRepository_ReturnsNullWithoutLaunch()
    {
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            var result = GitCli.RunDirect(directory, "rev-parse", "HEAD");
            Assert.NotEqual(0, result.ExitCode);

            using var capture = LaunchLockTelemetry.BeginCapture();
            foreach (var revision in new[] { "HEAD", "HEAD^{tree}", "main", new string('a', 40) })
                Assert.Null(GoalAcceptanceVerifier.ResolveGitScalar(directory, "rev-parse", revision));
            Assert.Equal(0, capture.Snapshot().Launches);
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void Resolve_UntrackedSubdirectoryInRepository_LaunchesGitOnce()
    {
        using var fixture = new InProcessGitFixture();
        var subdirectory = Directory.CreateDirectory(Path.Combine(fixture.Worktree, "untracked")).FullName;
        Assert.False(GitRepositoryAbsenceProof.TryConfirmAbsent(subdirectory, _ => null));
        AssertHeadFallback(subdirectory);
    }

    [Fact(Skip = "Requires Windows launch telemetry.", SkipUnless = nameof(IsWindows))]
    public void Resolve_RepositoryConfigDeclined_LaunchesGitOnce()
    {
        using var fixture = new InProcessGitFixture();
        fixture.Git("config", "core.untrackedCache", "true");
        Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, ["rev-parse", "HEAD"], _ => null, out _));
        Assert.False(GitRepositoryAbsenceProof.TryConfirmAbsent(fixture.Worktree, _ => null));
        AssertHeadFallback(fixture.Worktree);
    }

    private static void AssertHeadFallback(string directory)
    {
        var expected = InProcessGitFixture.Run(directory, "rev-parse", "HEAD");
        using var capture = LaunchLockTelemetry.BeginCapture();
        Assert.Equal(expected, GoalAcceptanceVerifier.ResolveGitScalar(directory, "rev-parse", "HEAD"));
        Assert.Equal(1, capture.Snapshot().Launches);
    }

    [Fact]
    public void TryConfirmAbsent_EnvironmentOverrides_RefuseProof()
    {
        var directory = SharedTestSupport.CreateTempDirectory();
        try
        {
            Assert.True(GitRepositoryAbsenceProof.TryConfirmAbsent(directory, _ => null));
            Assert.False(GitRepositoryAbsenceProof.TryConfirmAbsent(directory, name => name == "GIT_DIR" ? directory : null));
            Assert.False(GitRepositoryAbsenceProof.TryConfirmAbsent(directory,
                name => name == "GIT_CEILING_DIRECTORIES" ? directory : null));
        }
        finally
        {
            SharedTestSupport.RemoveTempDirectory(directory);
        }
    }
}
