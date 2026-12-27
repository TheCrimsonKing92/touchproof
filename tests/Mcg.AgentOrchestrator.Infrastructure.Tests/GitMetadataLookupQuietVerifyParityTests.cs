using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Repository setup and direct Git oracles run outside the measured windows.
public sealed class GitMetadataLookupQuietVerifyParityTests
{
    [Theory]
    [InlineData("loose", "refs/heads/trunk")]
    [InlineData("loose", "HEAD")]
    [InlineData("packed", "refs/heads/trunk")]
    [InlineData("linked", "refs/heads/topic")]
    public void ResolvedReferenceMatchesGitWithoutLaunching(string layout, string reference)
    {
        using var fixture = new InProcessGitFixture(layout);
        string[] arguments = ["rev-parse", "--verify", "--quiet", reference];
        var expected = GitCli.RunDirect(fixture.Worktree, arguments);
        Assert.True(expected.Succeeded, expected.Error);
        Assert.True(GitMetadataLookup.TryAnswerRead(fixture.Worktree, arguments, Environment.GetEnvironmentVariable,
            out var answer));
        Assert.Equal(new GitMetadataLookup.Answer(0, expected.Output, string.Empty), answer);
        // Bypass fixture shortcuts so the production GitCli interception handles the request.
        using var census = InProcessGitFunnel.PreserveCensusLaunches();
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        using (FixtureGitLaunchBudget.ObserveThreadStarts(starts.Add))
            GitMetadataLookupFixture.EqualBytes(expected, InfrastructureTestSupport.RunFixtureGit(fixture.Worktree, arguments));
        Assert.Empty(starts);
    }

    [Fact]
    public void MissingAndAmbiguousReferencesUseGit()
    {
        using var fixture = new InProcessGitFixture();
        fixture.Git("branch", "duplicate", "topic");
        fixture.Git("tag", "duplicate", "trunk");
        foreach (var reference in new[] { "refs/heads/absent", "duplicate" })
        {
            string[] arguments = ["rev-parse", "--verify", "--quiet", reference];
            Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, arguments, Environment.GetEnvironmentVariable,
                out _));
            var expected = GitCli.RunDirect(fixture.Worktree, arguments);
            Assert.Equal(reference == "duplicate" ? 0 : 1, expected.ExitCode);
            var starts = new List<System.Diagnostics.ProcessStartInfo>();
            using (FixtureGitLaunchBudget.ObserveThreadStarts(starts.Add))
                GitMetadataLookupFixture.EqualBytes(expected, GitMetadataLookup.Run(fixture.Worktree, arguments, GitCli.Run));
            Assert.Equal("rev-parse", Assert.Single(starts).ArgumentList[GitCli.HardeningArguments.Count]);
        }
    }

    [Fact]
    public void ReadReference_NonBranchRef_StartsNoGitAndAbsentReturnsNull()
    {
        using var fixture = new GitMetadataLookupFixture();
        const string reference = "refs/tags/lightweight";
        var expected = GitCli.RunDirect(fixture.Main, "rev-parse", "--verify", "--quiet", reference);
        Assert.True(expected.Succeeded, expected.Error);
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        using (FixtureGitLaunchBudget.ObserveThreadStarts(starts.Add))
            Assert.Equal(expected.Output.Trim(), ConductorConflictIntegration.ReadReference(fixture.Main, reference, "main"));
        Assert.Empty(starts);
        Assert.Null(ConductorConflictIntegration.ReadReference(fixture.Main, "refs/tags/absent", "main"));
    }
}
