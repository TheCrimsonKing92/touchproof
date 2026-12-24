using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class GoalBuildRootIndexRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Creating_call_returns_with_durable_owner(bool createLease)
    {
        using var fixture = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        Assert.NotEqual(DotnetBuildStorageLayout.CaptureStorageRoot().RootPath, fixture.Storage.RootPath);
        var environment = Create(fixture, goal, createLease);
        var row = Assert.Single(new GoalBuildRootIndex(fixture.Db).ReadAll(fixture.Storage));
        Assert.Equal(environment.RootPath, row.RootPath);
        Assert.Equal(goal.Value, row.GoalId);
        Assert.Equal(fixture.Repo, row.RepositoryRoot);
        Assert.Equal(Environment.ProcessId, row.ProcessId);
        Assert.Equal(TerminalBuildRootOwnerIdentity.CurrentProcessStartedAt, row.StartedAt);
        Assert.True(row.HasOwner);

        Create(fixture, goal, createLease);
        Assert.Equal(row.Revision, Assert.Single(fixture.Index.ReadAll(fixture.Storage)).Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Creating_call_propagates_registration_failure(bool createLease)
    {
        using var fixture = new GoalBuildRootFixture();
        Assert.Empty(fixture.Index.ReadAll(fixture.Storage));
        using (var connection = StateDbConnectionFactory.Open(fixture.Db, StateDbConnectionProfile.ReadWrite))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_goal_root BEFORE INSERT ON goal_build_roots
                BEGIN SELECT RAISE(ABORT, 'fixture rejects goal root'); END;
                """;
            command.ExecuteNonQuery();
        }
        var goal = GoalBuildRootFixture.Id(2);
        var error = Assert.Throws<SqliteException>(() => Create(fixture, goal, createLease));
        Assert.Contains("fixture rejects goal root", error.Message);
        Assert.Empty(fixture.Index.ReadAll(fixture.Storage));
    }

    private static DotnetBuildEnvironment Create(GoalBuildRootFixture fixture, GoalId goal, bool createLease) =>
        createLease
            ? DotnetBuildEnvironmentManager.CreateAttempt(goal, "test", storageRoot: fixture.Storage, repositoryRoot: fixture.Repo)
            : DotnetBuildEnvironmentManager.ResolveGoalEnvironment(goal, fixture.Storage, repositoryRoot: fixture.Repo);
}
