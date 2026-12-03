using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class ConductorStartupSweepVisitationTests : CliCommandTestBase
{
    [Fact]
    public async Task Startup_VisitsOpenWorkAndPersistsOnlyItsTerminalTaskClosure()
    {
        var root = CreateAcceptanceRepository();
        try
        {
            using var fixture = new ProviderHoldSeedFixture();
            var workspace = OrchestratorWorkspace.ForDirectory(root) with { SqliteStatePath = fixture.Database };
            var source = new AgentOrchestratorKernel();
            var open = source.CreateGoal("Finished with open work",
                [new TaskSpec(TaskId.New(), "Close stale task", AgentRole.Developer)]);
            source.ActivateGoal(open.Id, AgentCatalog.Default().Agents);
            var openSnapshot = source.ExportGoalSnapshot(open.Id) with { Status = GoalStatus.Cancelled };
            var closed = source.CreateGoal("Finished without open work",
                [new TaskSpec(TaskId.New(), "Finished task", AgentRole.Developer)]);
            var closedSnapshot = source.ExportGoalSnapshot(closed.Id);
            closedSnapshot = closedSnapshot with
            {
                Status = GoalStatus.Completed,
                Tasks = [closedSnapshot.Tasks[0] with { Status = WorkTaskStatus.Completed }]
            };
            var archived = closedSnapshot with { Id = GoalId.New().Value, Objective = "Archived metadata" };
            archived = archived with
            {
                Timeline = [new(archived.Id, null, ProgressKind.GoalPolicyDecision,
                    "Fixture archived goal", ProviderHoldSeedFixture.At)]
            };
            var token = TestContext.Current.CancellationToken;
            await fixture.Repository.SaveGoalSnapshotsAsync([archived], token);
            Assert.Equal(1, await fixture.Repository.ArchiveTerminalGoalSnapshotsAsync(
                ProviderHoldSeedFixture.At.AddDays(1), cancellationToken: token));
            await fixture.Repository.SaveGoalSnapshotsAsync([openSnapshot, closedSnapshot], token);
            var unchangedClosed = ReadStoredSnapshot(fixture.Database, closed.Id);
            var archivedId = new GoalId(archived.Id);
            var unchangedMetadata = ReadStoredSnapshot(fixture.Database, archivedId);
            var before = (await fixture.Repository.LoadGoalsAsync([open.Id], token)).ExportGoalSnapshot(open.Id);
            Assert.Equal(WorkTaskStatus.Assigned, Assert.Single(before.Tasks).Status);

            AgentOrchestratorKernel LoadLoopKernel() => CliPersistentStateRunner.LoadConductLoopKernel(
                fixture.Repository, executionDirectory: root);
            var (_, sweep) = CliPersistentStateRunner.RunConductStartupSweep(
                ["conduct", "--loop"], fixture.Repository, workspace, LoadLoopKernel(), null,
                CreateIsolatedCleanupContext(workspace), LoadLoopKernel, _ => { });

            var result = Assert.IsType<TerminalGoalSweepResult>(sweep);
            Assert.Equal(open.Id, Assert.Single(result.ExplicitlySweptGoalIds));
            Assert.Equal(2, result.ExcludedGoalCount);
            var persisted = (await fixture.Repository.LoadGoalsAsync([open.Id], token)).ExportGoalSnapshot(open.Id);
            Assert.Equal(GoalStatus.Cancelled, persisted.Status);
            Assert.Equal(WorkTaskStatus.Cancelled, Assert.Single(persisted.Tasks).Status);
            Assert.Equal(before.Timeline, persisted.Timeline.Take(before.Timeline.Count));
            Assert.Collection(persisted.Timeline.Skip(before.Timeline.Count),
                cancelled =>
                {
                    Assert.Equal(ProgressKind.TaskCancelled, cancelled.Kind);
                    Assert.Equal(before.Tasks[0].Id, cancelled.TaskId);
                    Assert.Equal("terminal stale-goal sweep: goal is Cancelled; cancelled stale non-terminal task.", cancelled.Message);
                },
                decision =>
                {
                    Assert.Equal(ProgressKind.GoalPolicyDecision, decision.Kind);
                    Assert.Null(decision.TaskId);
                    Assert.Equal("terminal stale-goal sweep: goal is Cancelled; cancelled 1 stale non-terminal task(s); goal status unchanged.", decision.Message);
                });
            Assert.Equal(unchangedClosed, ReadStoredSnapshot(fixture.Database, closed.Id));
            Assert.Equal(unchangedMetadata, ReadStoredSnapshot(fixture.Database, archivedId));
        }
        finally { CleanupAcceptanceRepository(root, null); }
    }

    private static string ReadStoredSnapshot(string database, GoalId id)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT snapshot_json FROM goals WHERE id = $id";
        query.Parameters.AddWithValue("$id", id.Value);
        return Assert.IsType<string>(query.ExecuteScalar());
    }
}
