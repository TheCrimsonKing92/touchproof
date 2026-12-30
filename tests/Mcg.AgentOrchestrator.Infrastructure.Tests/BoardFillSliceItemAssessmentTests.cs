using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each case owns its backlog, claim database and finished draft.
public sealed class BoardFillSliceItemAssessmentTests
{
    [Fact]
    public async Task Completed_slice_owner_remains_fileable_at_harvest()
    {
        // No input difference rejects the unchanged slice. Stale retirement can add
        // author-refused during drafting, which the named rejection cases distinguish.
        var assessment = await Harvest("unchanged");
        Assert.DoesNotContain(assessment.FailingReasons, IsIneligible);
        Assert.Empty(assessment.FailingReasons);
        Assert.True(assessment.Fileable);
    }

    [Theory]
    [InlineData("closed", "backlog-ineligible:status")]
    [InlineData("owner-gated", "backlog-ineligible:owner-gated")]
    [InlineData("author-refused", "backlog-ineligible:author-refused")]
    [InlineData("contradiction-hold", "backlog-ineligible:contradiction-hold")]
    [InlineData("active-source-goal", "backlog-ineligible:active-source-goal")]
    [InlineData("invalid-coverage", "backlog-ineligible:readiness [Blocked: source already claimed or unresolved]")]
    public async Task Harvest_names_current_rejection(string change, string expected)
    {
        var assessment = await Harvest(change);
        Assert.Equal(expected, Assert.Single(assessment.FailingReasons, IsIneligible));
    }

    [Fact]
    public async Task Status_precedes_owner_gate()
    {
        var assessment = await Harvest("closed-and-gated");
        Assert.Equal("backlog-ineligible:status", Assert.Single(assessment.FailingReasons, IsIneligible));
    }

    private static bool IsIneligible(string reason) => reason.StartsWith("backlog-ineligible", StringComparison.Ordinal);

    private static async Task<BoardFillDraftAssessment> Harvest(string change)
    {
        using var fixture = new CliAuthorDraftCommandTests.Fixture();
        using var draft = new BoardFillAssessmentTestFixture();
        var workspace = fixture.Workspace;
        var id = fixture.Item.Id;
        var kernel = new AgentOrchestratorKernel();
        var owner = kernel.CreateGoal("Landed slice\nFollow-up slices: remaining scope").Id;
        kernel.SetGoalSourceBacklogItemLink(owner, id, SourceBacklogCoverage.Slice);
        var snapshot = kernel.ExportSnapshot();
        kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(goal => goal with { Status = GoalStatus.Completed }).ToArray()
        });
        _ = StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        await repository.TransactAsync((current, _) =>
        {
            var claims = new SourceBacklogClaimStore(workspace.SqliteStatePath);
            claims.EnsureClaimForNewGoal(current, id, owner.Value, SourceBacklogCoverage.Slice);
            return Task.FromResult((ShouldSave: true, Result: true));
        });
        Assert.False(GoalLandingPostActions.AutoCloseSourceBacklogItem(kernel.GetGoal(owner), workspace.BacklogStorePath,
            kernel: kernel, integrateCommitSha: BoardFillAssessmentTestFixture.Head, stateDbPath: workspace.SqliteStatePath));
        var landed = (await fixture.Store.GetByExactIdAsync(id))!;
        Assert.Equal(BacklogItemStatus.Open, landed.Status);
        Assert.Contains(landed.Notes, note => note.Text.Contains("Recorded slice landing", StringComparison.Ordinal));

        var policy = ConductorAutonomyPolicy.Permissive with
        { BoardFillMode = ConductorBoardFillMode.Shadow, BoardFillMaxDraftsPerDay = 1, BoardFillTargetActiveGoals = 10 };
        var defaults = ConductorBoardFillHost.CreateDefault(workspace, () => policy);
        var host = new ConductorBoardFillHost(draft.Store, (_, _) => draft.Draft(),
            () => BoardFillBacklogSnapshot.Read(workspace.BacklogStorePath), defaults._readiness,
            () => policy, new(draft.EventPath), items => items.Select(item => item.Id).ToHashSet(StringComparer.Ordinal),
            verifier: new BoardFillAssessmentTestFixture.Verifier((_, _, _) => Task.FromResult(BoardFillAssessmentTestFixture.Verified)),
            mainHead: () => BoardFillAssessmentTestFixture.Head);
        try
        {
            host.ServiceTick(kernel);
            await PanelTestHarness.Signal(host.CurrentRound!, "slice draft completed");
            switch (change)
            {
                case "unchanged":
                    break;
                case "closed":
                    await fixture.Store.CloseAsync(id);
                    break;
                case "closed-and-gated":
                    await fixture.Store.UpdateAsync(id, new(Tags: "owner-gated"));
                    await fixture.Store.CloseAsync(id);
                    break;
                case "owner-gated":
                case "author-refused":
                    await fixture.Store.UpdateAsync(id, new(Tags: change));
                    break;
                case "contradiction-hold":
                    await fixture.Store.AppendNoteAsync(id, BoardFillContradictionHold.Format(
                        BoardFillAssessmentTestFixture.Head, BoardFillReadyItemSelector.ChangeStamp(landed),
                        "- Claim.", [new(1, "contradicted", "src/Feature/File.cs:1")]));
                    break;
                case "active-source-goal":
                    var active = kernel.CreateGoal("Next slice").Id;
                    kernel.SetGoalSourceBacklogItemLink(active, id, SourceBacklogCoverage.Slice);
                    break;
                case "invalid-coverage":
                    using (var connection = new SqliteConnection("Data Source=" + workspace.SqliteStatePath + ";Pooling=False"))
                    {
                        connection.Open();
                        using var command = connection.CreateCommand();
                        command.CommandText = "UPDATE source_backlog_claims SET coverage='Bogus' WHERE backlog_item_id=$id";
                        command.Parameters.AddWithValue("$id", id);
                        Assert.Equal(1, command.ExecuteNonQuery());
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }
            host.ServiceTick(kernel);
            var round = Assert.Single(draft.Store.ReadAll());
            Assert.Equal(id, round.BacklogItemId);
            Assert.Equal("draft", round.Outcome);
            return Assert.IsType<BoardFillDraftAssessment>(round.Assessment);
        }
        finally
        {
            host.Stop();
            defaults.Stop();
        }
    }
}
