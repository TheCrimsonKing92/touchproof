using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;
using static AdditiveConflictGitFixture;
using static ConductorConflictIntegrationRecordTests;

// Parallel-safe: each test owns an isolated real merge and journal; builds are injected.
public sealed class ConductorConflictIntegrationValidateTests
{
    [Fact]
    public void Validate_CommittedResolution_CompletesRoundAfterBuild()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var head = fixture.Resolve();
        Assert.Equal(new[] { head, fixture.GitFixture.OriginalHead, fixture.GitFixture.MainHead },
            Git(fixture.GitFixture.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' '));
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(1, fixture.BuildCalls);
        Assert.Equal(GoalOperationStatus.Completed, fixture.Entry.Status);
        Assert.False(File.Exists(MarkerPath(fixture.GitFixture.Worktree)));
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(1, fixture.BuildCalls);
    }

    [Fact]
    public void Validate_NoRecord_DoesNotBuild()
    {
        using var fixture = new Fixture();
        Assert.Null(fixture.Coordinator.Validate(fixture.Goal));
        Assert.Equal(0, fixture.BuildCalls);
        fixture.GitFixture.AssertRestored();
    }

    [Theory]
    [InlineData("outside", "src/Other.cs", 0)]
    [InlineData("marker", "conflict marker", 0)]
    [InlineData("build", "CS0103", 1)]
    [InlineData("uncommitted", "merge still in progress", 0)]
    public void Validate_InvalidResolution_RestoresAndFailsRound(string kind, string detail, int builds)
    {
        using var fixture = new Fixture(failBuild: kind == "build");
        fixture.Admit();
        if (kind != "uncommitted") fixture.Resolve(outside: kind == "outside", marker: kind == "marker");
        var reason = fixture.Coordinator.Validate(fixture.Goal);
        Assert.StartsWith("pre-landing rebase conflict (src/Widget.cs)", reason);
        Assert.DoesNotContain("workspace rebase", reason);
        Assert.Contains(detail, reason);
        fixture.GitFixture.AssertRestored();
        Assert.Equal(builds, fixture.BuildCalls);
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
        Assert.False(File.Exists(MarkerPath(fixture.GitFixture.Worktree)));
    }

    [Fact]
    public void Validate_ScopeRejectedCandidate_PreservesCandidateUnderNamedRef()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", reference).Trim());
        Assert.Equal("commit", Git(fixture.GitFixture.Repository, "cat-file", "-t", reference).Trim());
        Assert.Equal("src/Other.cs", Git(fixture.GitFixture.Repository, "ls-tree", "--name-only", reference, "--", "src/Other.cs").Trim());
        fixture.GitFixture.AssertRestored();
    }

    [Fact]
    public void Validate_ScopeRejectedCandidate_EscalationNamesRefAndFullSha()
    {
        using var fixture = new Fixture();
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.StartsWith("pre-landing rebase conflict (src/Widget.cs)", reason);
        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        Assert.Contains("branch restored to " + fixture.GitFixture.OriginalHead[..12], reason);
        Assert.Contains($"rejected candidate {candidate} preserved at {reference}", reason);
        Assert.Contains($"available for adoption by merging or cherry-picking {reference}", reason);
    }

    [Fact]
    public void Validate_PreservationRefWriteFails_LeavesBranchOnCandidate()
    {
        var commands = new List<string[]>();
        using var fixture = new Fixture(restoreGit: (worktree, args) =>
        {
            commands.Add(args);
            if (args[0] == "update-ref" && args.Any(arg => arg.StartsWith("refs/orchestrator/rejected-integration/", StringComparison.Ordinal)))
                return new GitCli.GitResult(1, "", "preservation write denied");

            var probe = InfrastructureTestSupport.RunGitProbe(worktree, args);
            return new GitCli.GitResult(probe.ExitCode!.Value, probe.StandardOutput, probe.StandardError);
        });
        fixture.Admit();
        var candidate = fixture.Resolve(outside: true);
        var reference = ExpectedPreservationRef(fixture, candidate);
        var branch = "refs/heads/" + GoalWorktrees.BranchName(fixture.Goal.Id);

        var reason = fixture.Coordinator.Validate(fixture.Goal);

        Assert.Contains("scope check: changed outside recorded paths: src/Other.cs", reason);
        var attemptedWrite = Assert.Single(commands);
        Assert.Equal("update-ref", attemptedWrite[0]);
        Assert.Contains(reference, attemptedWrite);
        Assert.Equal(candidate, Git(fixture.GitFixture.Repository, "rev-parse", "--verify", branch).Trim());
        Assert.Equal(candidate, Git(fixture.GitFixture.Worktree, "rev-parse", "--verify", "HEAD").Trim());
        Assert.Equal(1, InfrastructureTestSupport.RunGitProbe(fixture.GitFixture.Repository,
            ["rev-parse", "--verify", "--quiet", reference]).ExitCode);
        Assert.Contains("candidate preservation failed (preservation write denied)", reason);
        Assert.Contains($"rejected candidate {candidate}", reason);
        Assert.DoesNotContain("branch restored to", reason);
        Assert.DoesNotContain(reference, reason);
        Assert.Equal(GoalOperationStatus.Failed, fixture.Entry.Status);
    }

    private static string ExpectedPreservationRef(Fixture fixture, string candidate)
    {
        using var round = JsonDocument.Parse(fixture.Entry.Detail!);
        var roundId = round.RootElement.GetProperty("RoundId").GetString();
        Assert.False(string.IsNullOrEmpty(roundId));
        return $"refs/orchestrator/rejected-integration/{fixture.Goal.Id.Value}/{roundId}/{candidate}";
    }

    internal static string MarkerPath(string worktree) => Path.GetFullPath(
        Git(worktree, "rev-parse", "--git-path", "mcg-conductor-integration.json").Trim(), worktree);
}
