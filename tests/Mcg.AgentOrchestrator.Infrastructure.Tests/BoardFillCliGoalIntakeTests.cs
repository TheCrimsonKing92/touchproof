using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Real in-process intake against a private SQLite workspace; no CLI/model child is launched.
[Collection(TestCollections.CliProcessEnvironment)]
public sealed class BoardFillCliGoalIntakeTests : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    [Fact]
    public async Task Real_adapter_replays_one_goal_with_full_backlog_link_and_applies_dependency()
    {
        var root = Path.Combine(Path.GetTempPath(), "board-fill-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var sandbox = ClearWorkerSandboxEnv();
            var workspace = CreateRefinedWorkspace(root);
            AgentCatalogStore.Save(workspace.AgentCatalogPath, AgentCatalog.Default());
            WorkerProfileStore.Save(workspace.WorkerProfilePath, WorkerProfileCatalog.Default());
            var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("File this tested backlog slice");
            SeedCreationEpic(workspace, item.Id);
            var path = Path.Combine(root, "draft.md");
            File.WriteAllText(path, BoardFillAssessmentTestFixture.Brief);
            var request = new BoardFillIntakeRequest("draft-identity", path, item.Id);
            var adapter = new BoardFillCliGoalIntake(workspace);
            var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
            Assert.Null(adapter.FindCreatedGoal(request.RequestKey));
            var queued = adapter.File(request, CancellationToken.None);
            Assert.True(queued.IsPending);
            Assert.Null(queued.GoalId);
            Assert.Contains("\"state\":\"still-committing\"", queued.Stdout);
            Assert.True(adapter.HasPendingCreation(request.RequestKey));
            Assert.Empty(await repository.ListGoalMetadataAsync());
            KeyedGoalCreationIntentTests.ApplyWorkspace(workspace);
            var createdId = adapter.FindCreatedGoal(request.RequestKey);
            Assert.NotNull(createdId);
            Assert.False(adapter.HasPendingCreation(request.RequestKey));
            Assert.Null(adapter.FindCreatedGoal("board-fill-unrelated-draft"));
            var replayed = adapter.File(request, CancellationToken.None);
            Assert.Equal("replayed", replayed.Kind);
            Assert.Equal(0, replayed.ExitCode);
            Assert.Equal(createdId, replayed.GoalId);
            var kernel = await repository.LoadAsync();
            var goal = Assert.Single(kernel.Goals);
            Assert.Equal(item.Id, goal.SourceBacklogItemId);
            Assert.Equal(SourceBacklogCoverage.Full, goal.SourceBacklogCoverage);
            Assert.Equal(goal.Id.Value, new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(request.RequestKey)!.GoalId);
            Assert.Contains("\"kind\":\"goal-intake-receipt\"", queued.Stdout);
            Assert.Contains(item.Id, adapter.ReadBoard().LinkedBacklogItemIds);
            var dependency = kernel.CreateGoal("Dependency fixture");
            await repository.SaveAsync(kernel);
            var applied = adapter.Depend(goal.Id.Value, dependency.Id.Value, CancellationToken.None);
            Assert.Equal("applied", applied.Kind);
            Assert.Equal(0, applied.ExitCode);
            var stored = (await repository.LoadAsync()).Goals.Single(row => row.Id == goal.Id);
            Assert.Equal(dependency.Id, Assert.Single(stored.DependsOn));
            // Only live links prevent a new filing of the same backlog item.
            var latest = await repository.LoadAsync();
            latest.CancelGoal(goal.Id, "Fixture terminal link");
            await repository.SaveAsync(latest);
            Assert.DoesNotContain(item.Id, adapter.ReadBoard().LinkedBacklogItemIds);
            Assert.Equal(1, adapter.ReadBoard().NonTerminalCount);
            File.WriteAllText(path, BoardFillAssessmentTestFixture.Brief + "\nChanged objective.");
            var conflict = adapter.File(request, CancellationToken.None);
            Assert.Equal("failed", conflict.Kind);
            Assert.Equal(1, conflict.ExitCode);
            Assert.Contains("GOAL_INTAKE_PAYLOAD_CONFLICT", conflict.Stderr);
            Assert.Equal(2, (await repository.LoadAsync()).Goals.Count);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
