using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Repository setup and direct Git oracles run outside the measured windows.
public sealed class GitMetadataLookupQuietVerifyParityTests
{
    [Theory]
    [InlineData("loose", "HEAD^{commit}")]
    [InlineData("loose", "branch^{commit}")]
    [InlineData("loose", "HEAD^{tree}")]
    [InlineData("packed", "HEAD^{commit}")]
    [InlineData("packed", "branch^{commit}")]
    [InlineData("packed", "HEAD^{tree}")]
    [InlineData("linked", "HEAD^{commit}")]
    [InlineData("linked", "branch^{commit}")]
    [InlineData("linked", "HEAD^{tree}")]
    public void VerifiedPeelMatchesGitWithoutLaunching(string layout, string expression)
    {
        using var fixture = new InProcessGitFixture(layout);
        var operand = expression == "branch^{commit}" ? $"refs/heads/{fixture.Branch}^{{commit}}" : expression;
        string[] arguments = ["rev-parse", "--verify", operand];
        var expected = GitCli.RunDirect(fixture.Worktree, arguments);
        Assert.True(expected.Succeeded, expected.Error);
        using var census = InProcessGitFunnel.PreserveCensusLaunches();
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        using (FixtureGitLaunchBudget.ObserveThreadStarts(starts.Add))
        {
            Assert.True(GitMetadataLookup.TryAnswerRead(fixture.Worktree, arguments, Environment.GetEnvironmentVariable,
                out var answer));
            Assert.Equal(new GitMetadataLookup.Answer(expected.ExitCode, expected.Output, expected.Error), answer);
            GitMetadataLookupFixture.EqualBytes(expected, InfrastructureTestSupport.RunFixtureGit(fixture.Worktree, arguments));
            GitMetadataLookupFixture.EqualBytes(expected, GitMetadataLookup.Run(fixture.Worktree, arguments, GitCli.Run));
        }
        Assert.Empty(starts);
    }

    [Fact]
    public void LinkedHeadCommitIsVerifiedInProcess()
    {
        using var fixture = new GitMetadataLookupFixture();
        GitMetadataLookupFixture.AssertInProcess(fixture.Linked, "rev-parse", "--verify", "HEAD^{commit}");
    }

    [Fact]
    public void UnprovedPeelsPreserveGitLaunchAndOutput()
    {
        using var fixture = new InProcessGitFixture();
        fixture.Git("-c", "tag.gpgSign=false", "tag", "-a", "annotated", "-m", "tag object");
        fixture.Git("branch", "duplicate", "topic");
        fixture.Git("tag", "duplicate", "trunk");
        void Check(string[] arguments, Dictionary<string, string>? environment = null)
        {
            Assert.False(GitMetadataLookup.TryAnswerRead(fixture.Worktree, arguments,
                key => environment?.GetValueOrDefault(key), out _));
            GitMetadataLookupFixture.Fallback(fixture.Worktree, arguments, environment);
        }

        Check(["rev-parse", "--verify", "refs/tags/annotated^{commit}"]);
        Check(["rev-parse", "--verify", "refs/heads/missing^{commit}"]);
        Check(["rev-parse", "--verify", "duplicate^{commit}"]);
        Check(["rev-parse", "--verify", "trunk^{commit}"]);
        Check(["rev-parse", "--verify", fixture.Git("rev-parse", "HEAD") + "^{commit}"]);
        Check(["rev-parse", "--verify", "HEAD^{commit}"], new() { ["GIT_DIR"] = Path.Combine(fixture.Worktree, ".git") });
        Check(["rev-parse", "--verify", "--quiet", "HEAD^{commit}"]);
        fixture.Git("update-ref", "refs/heads/refs/heads/trunk", "HEAD");
        Check(["rev-parse", "--verify", "refs/heads/trunk^{commit}"]);
    }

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
