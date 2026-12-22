using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.CliProcessEnvironment)]
public sealed class CliCommandTestsPersistentRunnerCommandsAdjudicate : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    [Xunit.Theory]
    [Xunit.InlineData("new-test-finding")]
    [Xunit.InlineData("not-a-cause")]
    [Xunit.InlineData("Unknown")]
    [Xunit.InlineData(null)]
    public async Task Adjudicate_route_with_non_retry_cause_fails_before_intent_is_written(string? cause)
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Reject invalid route causes", [new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer)]);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        kernel.ActivateGoal(goal.Id, agents);
        kernel.ReportTaskProgress(goal.Id, goal.Tasks.Single().Id, WorkTaskStatus.Failed, "failed");
        await repository.SaveAsync(kernel);
        var textFile = Path.Combine(root, "route.txt");
        File.WriteAllText(textFile, "Route the work to the Developer.");
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;
        string[] args = ["adjudicate", "1", "route", "--text-file", textFile, "--evidence", "receipt-1"];
        if (cause is not null)
            args = [.. args, "--cause", cause];

        var error = Assert.Throws<ArgumentException>(() => CliPersistentStateRunner.ExecuteCommand(
            args, repository, workspace, ref agents, providers, ref profiles, ref currentGoal));

        const string prefix = "Adjudicate route --cause must be one of <";
        Assert.StartsWith(prefix, error.Message, StringComparison.Ordinal);
        var names = error.Message[prefix.Length..error.Message.IndexOf('>')].Split('|');
        Assert.Equal(Enum.GetNames<RetryCause>().Where(name => name != nameof(RetryCause.Unknown)).ToArray(), names);
        Assert.EndsWith(CliCommandHelp.AdjudicateUsage, error.Message, StringComparison.Ordinal);
        if (File.Exists(Path.Combine(workspace.OrchestratorDirectory, SqliteOperatorIntentStore.DatabaseFileName)))
        {
            var inbox = SqliteOperatorIntentStore.OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory);
            Assert.Empty(await inbox.ListForGoalAsync(goal.Id.Value));
        }
    }

    [Xunit.Fact]
    public async Task Adjudicate_cli_queues_typed_versioned_agent_intent_without_mutating_goal()
    {
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Queue atomic adjudication", [new TaskSpec(TaskId.New(), "Do work", AgentRole.Developer)]);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        kernel.ActivateGoal(goal.Id, agents);
        var task = goal.Tasks.Single();
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
        await repository.SaveAsync(kernel);
        var textFile = Path.Combine(root, "adjudication.txt");
        File.WriteAllText(textFile, "Close using operator evidence.");
        var providers = new InMemoryModelProviderRegistry([]);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = goal;

        var changed = CliPersistentStateRunner.ExecuteCommand(
            ["adjudicate", "1", "close", "--text-file", textFile, "--evidence", "receipt-1", "--actor-kind", "agent"],
            repository,
            workspace,
            ref agents,
            providers,
            ref profiles,
            ref currentGoal);

        var intent = Assert.Single(await SqliteOperatorIntentStore
            .OpenExisting(workspace.OrchestratorDirectory, workspace.LogDirectory)
            .ListForGoalAsync(goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(
            intent.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var currentVersion = await SqliteOrchestratorStateRepository.TryLoadGoalStateVersionAsync(
            workspace.SqliteStatePath,
            goal.Id.Value);
        Assert.False(changed);
        Assert.Equal(OperatorActorKind.Agent, intent.ActorKind);
        Assert.Equal(currentVersion, payload.ExpectedGoalStateVersion);
        Assert.Equal(["receipt-1"], payload.EvidenceReferences);
        Assert.Equal("Close using operator evidence.", payload.Text);
        Assert.Equal(WorkTaskStatus.Failed, (await repository.LoadGoalAsync(goal.Id))!.Tasks.Single().Status);
    }
}
