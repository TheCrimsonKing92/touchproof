using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static GitWorkspaceLaunchFixture;

public sealed class ConductorGitRevisionReaderTests
{
    [Fact]
    public void ReadRequiredCommitMissingReferenceNamesReferenceWithoutGitDiagnostics()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        const string missingReference = "refs/heads/reference-that-does-not-exist";

        var gitFailure = GitCli.RunDirect(repo, "rev-parse", "--verify", missingReference);
        Assert.False(gitFailure.Succeeded);
        var gitError = gitFailure.Error.Trim();
        Assert.NotEmpty(gitError);

        var thrown = Assert.Throws<InvalidOperationException>(
            () => ConductorGitRevisionReader.ReadRequiredCommit(repo, missingReference));

        Assert.Contains($"'{missingReference}'", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("in-process revision read could not resolve", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git exit code", thrown.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(gitError, thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadRequiredPairResolvesPackedRefsInMainCheckoutAndLinkedWorktree()
    {
        using var fixture = new GitWorkspaceLaunchFixture();
        var repo = fixture.CreateRepository();
        var worktree = GoalWorktrees.Ensure(repo, GoalId.New());
        Git(worktree, "-c", "user.name=Launch Tests", "-c", "user.email=launch@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(fixture.Root, "no-hooks"),
            "commit", "--allow-empty", "-m", "advance goal");
        Git(repo, "pack-refs", "--all");

        var mainPair = ReadGitPair(repo);
        var worktreePair = ReadGitPair(worktree);
        Assert.NotEqual(worktreePair.BranchRevision, worktreePair.MainRevision);

        const string mainRef = "refs/heads/main";
        var worktreeRef = Git(worktree, "symbolic-ref", "HEAD");
        var commonDirectory = CommonDirectory(repo);
        var packedRefs = File.ReadAllLines(Path.Combine(commonDirectory, "packed-refs"));
        Assert.False(File.Exists(Path.Combine(commonDirectory, mainRef)), $"Expected packed ref {mainRef}");
        Assert.False(File.Exists(Path.Combine(commonDirectory, worktreeRef)), $"Expected packed ref {worktreeRef}");
        Assert.Contains($"{mainPair.MainRevision} {mainRef}", packedRefs);
        Assert.Contains($"{worktreePair.BranchRevision} {worktreeRef}", packedRefs);

        foreach (var checkout in new[] { repo, worktree })
        {
            Assert.True(GitMetadataLookup.TryAnswerRead(checkout, ["rev-parse", "HEAD"],
                Environment.GetEnvironmentVariable, out _));
            Assert.True(GitMetadataLookup.TryAnswerRead(checkout, ["rev-parse", "main^{commit}"],
                Environment.GetEnvironmentVariable, out _));
        }

        Assert.Equal(mainPair, ConductorGitRevisionReader.ReadRequiredPair(repo, "main"));
        Assert.Equal(worktreePair, ConductorGitRevisionReader.ReadRequiredPair(worktree, "main"));
    }

    private static GateReadyCandidateRevisionPair ReadGitPair(string checkout)
    {
        var result = GitCli.RunDirect(checkout, "rev-parse", "HEAD", "main^{commit}");
        Assert.True(result.Succeeded, result.Error);
        var revisions = result.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(2, revisions.Length);
        return new(revisions[0], revisions[1]);
    }
}
