using Mcg.AgentOrchestrator.Infrastructure;
using static LandingExecutorGitFixture;

public sealed class CommitAncestryReaderTests
{
    [Xunit.Fact]
    public void IsAncestor_RealHistory_PreservesOperandOrder()
    {
        var repo = CreateGitRepository();
        try
        {
            var parent = ReadGit(repo, "rev-parse", "HEAD");
            AppendCommit(repo, "child.txt", "child");
            var child = ReadGit(repo, "rev-parse", "HEAD");

            var result = CommitAncestryReader.IsAncestor(repo, parent, child);

            Assert.Equal(CommitAncestryOutcome.Ancestor, result.Outcome);
            Assert.Null(result.FailedCommand);
            Assert.Equal(CommitAncestryOutcome.NotAncestor, CommitAncestryReader.IsAncestor(repo, child, parent).Outcome);
        }
        finally
        {
            TryDeleteDirectory(repo);
        }
    }

    [Xunit.Fact]
    public void IsAncestor_ExitOneWithEmptyError_ReturnsNotAncestor()
    {
        var result = ReadWith(new GitCli.GitResult(1, "", ""));

        Assert.Equal(CommitAncestryOutcome.NotAncestor, result.Outcome);
        Assert.Null(result.FailedCommand);
    }

    [Xunit.Theory]
    [Xunit.InlineData(128, "fatal: bad object", true, false)]
    [Xunit.InlineData(1, "git failed to start", false, false)]
    [Xunit.InlineData(0, "", true, true)]
    [Xunit.InlineData(1, "pipe error", true, false)]
    public void IsAncestor_IncompleteOrInvalidCommand_ReturnsFailed(int exitCode, string error, bool started, bool timedOut)
    {
        var command = new GitCli.GitResult(exitCode, "", error, DrainTimedOut: timedOut, ProcessStarted: started);

        var result = ReadWith(command);

        Assert.Equal(CommitAncestryOutcome.Failed, result.Outcome);
        Assert.Equal(command, result.FailedCommand);
    }

    private static CommitAncestryResult ReadWith(GitCli.GitResult command)
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        return CommitAncestryReader.IsAncestor(directory, "base", "tip", (_, _) => command);
    }
}
