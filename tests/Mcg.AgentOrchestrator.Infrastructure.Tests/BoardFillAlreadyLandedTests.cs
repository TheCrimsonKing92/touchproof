using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Fixture = BoardFillAssessmentTestFixture;

// Parallel-safe: private draft stores and temporary git histories per case.
public sealed class BoardFillAlreadyLandedTests
{
    private const string Draft = Fixture.Brief + "\n`tests/Z.cs` `tests/A.cs:2`";
    private const string Reason = "already-landed:goal abcd1234 commit abc123 test tests/A.cs";
    private static readonly BoardFillLandedTestEvidence Match =
        new("abcd1234", "abc123", new HashSet<string>(StringComparer.Ordinal) { "tests/Z.cs", "tests/A.cs" });

    private static BoardFillDraftAssessment Evaluate(string markdown, IReadOnlyList<BoardFillLandedTestEvidence>? landed)
    {
        using var h = new Fixture();
        return BoardFillFileability.Evaluate(h.Finished(), markdown, Fixture.Verified,
            BoardFillPreflightChecks.Run(markdown), Fixture.NoDepends, h.Item, [], Fixture.Ready, landed);
    }

    [Fact]
    public void Only_completed_linked_match_refuses_the_draft_once()
    {
        using var h = new Fixture();
        var kernel = new AgentOrchestratorKernel();
        var id = kernel.CreateGoal("# Measured premise\nsrc/Feature/File.cs").Id.Value;
        var snapshot = kernel.ExportSnapshot();
        var round = h.Finished();
        BoardFillDraftAssessment Assess(GoalStatus status, params BoardFillLandedTestEvidence[] evidence)
        {
            var goals = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = snapshot.Goals.Select(goal => goal with
                    { SourceBacklogItemId = h.Item.Id, Status = status }).ToArray()
            }).Goals;
            return BoardFillFileability.Evaluate(round, Draft, Fixture.Verified,
                BoardFillPreflightChecks.Run(Draft), Fixture.NoDepends, h.Item, goals.ToArray(), Fixture.Ready, evidence);
        }

        var completed = Assess(GoalStatus.Completed);
        Assert.False(completed.Fileable);
        Assert.Equal($"already-landed:goal {id} near-duplicate", Assert.Single(completed.FailingReasons));
        var cancelled = Assess(GoalStatus.Cancelled);
        Assert.True(cancelled.Fileable);
        Assert.Empty(cancelled.FailingReasons);
        var covered = Assess(GoalStatus.Completed, Match with { GoalId = id[..8] });
        Assert.Equal(Reason.Replace("abcd1234", id[..8]), Assert.Single(covered.FailingReasons));
    }

    [Fact]
    public void One_goal_covering_scope_blocks_with_the_first_goal_commit_and_test()
    {
        Assert.True(Evaluate(Draft, []).Fileable);
        var assessment = Evaluate(Draft, [Match with { GoalId = "bbbb1234" }, Match with { Commit = "def456" }, Match]);
        Assert.False(assessment.Fileable);
        Assert.Equal(Reason, Assert.Single(assessment.FailingReasons));
    }

    [Fact]
    public void Partial_or_split_coverage_and_case_mismatches_do_not_block()
    {
        var partial = Match with { ChangedTests = new HashSet<string> { "tests/A.cs" } };
        Assert.True(Evaluate(Draft, [partial]).Fileable);
        Assert.True(Evaluate(Draft, [partial, new("bbbb1234", "def456", new HashSet<string> { "tests/Z.cs" })]).Fileable);
        Assert.True(Evaluate(Draft.Replace("tests/A.cs", "tests/a.cs"), [Match]).Fileable);
    }

    [Fact]
    public void Only_scope_tests_with_supplied_evidence_count()
    {
        Assert.True(Evaluate(Fixture.Brief, [Match]).Fileable);
        Assert.True(Evaluate(Fixture.Brief + "\n## Notes\n`tests/A.cs`", [Match]).Fileable);
        using var h = new Fixture();
        var assessment = BoardFillFileability.Evaluate(h.Finished(), Draft, Fixture.Verified,
            BoardFillPreflightChecks.Run(Draft), Fixture.NoDepends, h.Item, [], Fixture.Ready);
        Assert.True(assessment.Fileable);
    }

    [Fact]
    public void Unresolved_goal_skips_listing_and_a_broken_listing_preserves_other_evidence()
    {
        var calls = 0;
        var missing = BoardFillLandedTestEvidenceReader.FromLinked([new("abcd1234", "Feature", null)],
            _ => { calls++; return Match.ChangedTests.ToArray(); });
        Assert.Equal(0, calls);
        Assert.Empty(missing);
        Assert.True(Evaluate(Draft, missing).Fileable);

        var evidence = BoardFillLandedTestEvidenceReader.FromLinked(
            [new("deadbeef", "Other", "bad"), new("abcd1234", "Feature", "abc123")],
            sha => sha == "bad" ? throw new IOException() : Match.ChangedTests.ToArray());
        Assert.Equal(Reason, Assert.Single(Evaluate(Draft, evidence).FailingReasons));
    }

    [Fact]
    public void Integration_lists_only_surviving_test_changes_against_first_parent()
    {
        using var git = new InProcessGitFixture();
        var kernel = new AgentOrchestratorKernel();
        var id = kernel.CreateGoal("Feature").Id.Value[..8];
        var snapshot = kernel.ExportSnapshot();
        var goals = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with
                { SourceBacklogItemId = "item", Status = GoalStatus.Completed }).ToArray()
        }).Goals;
        Directory.CreateDirectory(Path.Combine(git.Repository, "tests"));
        File.WriteAllText(Path.Combine(git.Repository, "tests", "Old.cs"), "old");
        git.Git("add", "tests");
        git.Git("commit", "-m", "baseline");
        git.Git("checkout", "-b", "feature");
        git.Git("mv", "tests/Old.cs", "tests/New.cs");
        File.WriteAllText(Path.Combine(git.Repository, "other.txt"), "other");
        git.Git("add", "other.txt");
        git.Git("commit", "-m", "change");
        git.Git("checkout", "trunk");
        git.Git("merge", "--no-ff", "feature", "-m", $"Integrate goal/{id}");
        var entry = Assert.Single(BoardFillLandedTestEvidenceReader.Read("item", goals, git.Repository, "trunk"));
        Assert.Equal(git.Git("rev-parse", "HEAD"), entry.Commit);
        Assert.Equal("tests/New.cs", Assert.Single(entry.ChangedTests));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Harvest_stores_the_assessment_even_when_history_throws(bool throws)
    {
        using var h = new Fixture();
        File.WriteAllText(h.DraftPath, Draft);
        var calls = 0;
        var host = new ConductorBoardFillHost(h.Store, (_, _) => h.Draft(), () => [h.Item], (_, _) => Fixture.Ready,
            () => ConductorAutonomyPolicy.Permissive with { BoardFillMaxDraftsPerDay = 1 },
            new(h.EventPath, utcNow: () => h.Clock.UtcNow), items => items.Select(item => item.Id).ToHashSet(),
            () => h.Clock.UtcNow, new Fixture.Verifier((_, _, _) => Task.FromResult(Fixture.Verified)),
            landedTestEvidence: (itemId, _) =>
            {
                if (itemId == h.Item.Id) calls++;
                if (throws) throw new InvalidOperationException();
                return [Match];
            });
        try
        {
            host.ServiceTick(h.Kernel);
            await PanelTestHarness.Signal(host.CurrentRound!, "draft verification finished");
            host.ServiceTick(h.Kernel);
            Assert.Equal(1, calls);
            var assessment = Assert.Single(h.Store.ReadAll()).Assessment;
            Assert.NotNull(assessment);
            Assert.Equal(throws, assessment.Fileable);
            if (throws) Assert.Empty(assessment.FailingReasons);
            else Assert.Equal(Reason, Assert.Single(assessment.FailingReasons));
        }
        finally { host.Stop(); }
    }
}
