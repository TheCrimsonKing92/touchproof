using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test has its own workspace and stores. Console capture and fault injection are execution-context scoped.
public sealed class WorkspaceIntentApplyTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private static readonly DateTimeOffset TranscriptTime = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OfflineWorkspaceApply_AppliesDriverUsageRegistrationAndCollection()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = CreateSetUpWorkspace(fixture.Workspace.RootDirectory);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var inbox = OpenInbox(workspace);
        var registration = await QueueDriverRegistration(workspace, inbox, TranscriptTime);
        var collection = await inbox.EnqueueAsync(new("collection", "collection", OperatorIntentVerbs.DriverUsageRecord,
            OperatorIntentScopes.Workspace, null,
            JsonSerializer.Serialize(new DriverUsageRecordOperatorIntentPayload(registration.Id), OperatorIntentJson.Options),
            [], "test", "cli", "local-process", TranscriptTime.AddSeconds(1)));
        Assert.Empty(await repository.ListGoalMetadataAsync());
        Assert.Equal(OperatorIntentStatus.Pending, registration.Status);
        Assert.Equal(OperatorIntentStatus.Pending, collection.Status);

        var receipt = KeyedGoalCreationIntentTests.ApplyWorkspace(workspace);

        await AssertApplied(inbox, registration, receipt);
        await AssertApplied(inbox, collection, receipt);
        var usage = SqliteDriverUsageStore.OpenReadOnly(workspace.DriverUsageStorePath);
        Assert.Single(Assert.IsType<DriverUsageCollection>(usage.ReadCollection(registration.Id)).Observations);
        Assert.Empty(await repository.ListGoalMetadataAsync());
    }

    [Fact]
    public async Task OfflineWorkspaceApply_AppliesGoalCreationAndOtherVerbsAndKeepsDeferredExitCode()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = CreateRefinedWorkspace(fixture.Workspace.RootDirectory);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var inbox = OpenInbox(workspace);
        var epicId = CliCommandTestBase.SeedCreationEpic(workspace);
        Goal? currentGoal = null;
        CaptureConsole(() => CliKeyedGoalCreationSubmission.Submit(
            ["goal", "Create a goal alongside a driver registration", "--request-key", "mixed-workspace", "--epic", epicId],
            repository, workspace, AgentCatalog.Default().Agents, ref currentGoal,
            CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli, allowTerminalSourceClaimTakeover: false));
        var goalCreation = Assert.Single(await inbox.ListForGoalAsync(OperatorIntentScopes.Workspace));
        var registration = await QueueDriverRegistration(workspace, inbox, goalCreation.CreatedAt.AddSeconds(-1));
        Assert.Equal(OperatorIntentVerbs.GoalCreate, goalCreation.Verb);
        Assert.Equal(OperatorIntentStatus.Pending, goalCreation.Status);
        Assert.Equal(OperatorIntentStatus.Pending, registration.Status);

        string receipt;
        using (GoalCreationSideEffectDelivery.UseBeforeEffectDelivery(_ => throw new IOException("test delivery interruption")))
            receipt = KeyedGoalCreationIntentTests.ApplyWorkspace(workspace, expectedExitCode: 1);

        await AssertApplied(inbox, registration, receipt);
        Assert.Contains($"id={goalCreation.Id} verb={goalCreation.Verb} scope=workspace result=deferred", receipt);
        Assert.Contains("test delivery interruption", receipt);
        Assert.Equal(OperatorIntentStatus.Claimed, (await inbox.GetAsync(goalCreation.Id))?.Status);

        var recovered = KeyedGoalCreationIntentTests.ApplyWorkspace(workspace);

        await AssertApplied(inbox, goalCreation, recovered, result: "applied-recovered");
        Assert.Single(await repository.ListGoalMetadataAsync());
        Assert.Equal("No pending workspace intents.", KeyedGoalCreationIntentTests.ApplyWorkspace(workspace).TrimEnd());
    }

    [Fact]
    public async Task GoallessLoop_AppliesDriverUsageRegistrationOnFirstTick()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = CreateSetUpWorkspace(fixture.Workspace.RootDirectory);
        var inbox = OpenInbox(workspace);
        var registration = await QueueDriverRegistration(workspace, inbox, TranscriptTime);
        var kernel = await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).LoadAsync();
        Assert.Empty(kernel.Goals);
        Assert.Equal(OperatorIntentStatus.Pending, registration.Status);
        var loop = new ConductorBatchLoop(operatorIntents: OperatorIntentCoordinator.CreateDefault(workspace));
        var ticks = 0;

        var receipt = CaptureConsole(() => ticks = loop.Run(kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative,
            Path.Combine(workspace.OrchestratorDirectory, "stop"), maxIterations: 1).Ticks);

        Assert.Equal(OperatorIntentStatus.Applied, (await inbox.GetAsync(registration.Id))?.Status);
        Assert.Equal(1, ticks);
        Assert.Contains("Max iterations (1) reached after 1 ticks.", receipt);
        Assert.DoesNotContain("loop complete after 0 ticks", receipt);
    }

    private static SqliteOperatorIntentStore OpenInbox(OrchestratorWorkspace workspace) =>
        SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);

    private static Task<OperatorIntentRecord> QueueDriverRegistration(OrchestratorWorkspace workspace,
        SqliteOperatorIntentStore inbox, DateTimeOffset createdAt)
    {
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var source = Path.Combine(workspace.RootDirectory, "driver-source.jsonl");
        File.WriteAllText(source, """
            {"type":"assistant","sessionId":"source","isSidechain":false,"timestamp":"2026-11-26T12:00:00.000Z","message":{"model":"alias","id":"m1","usage":{"input_tokens":10,"cache_read_input_tokens":2,"cache_creation_input_tokens":3,"output_tokens":4}}}
            """);
        var association = new DriverSessionAssociation("context", "driver", DriverSurface.ClaudeCode, "source", source,
            null, new DriverUsageInterval(TranscriptTime, TranscriptTime.AddSeconds(1)), null);
        return inbox.EnqueueAsync(new("registration", "registration", OperatorIntentVerbs.DriverSessionRegister,
            OperatorIntentScopes.Workspace, null, JsonSerializer.Serialize(association, OperatorIntentJson.Options),
            [], "test", "cli", "local-process", createdAt, DriverSessionId: association.DriverSessionId));
    }

    private static async Task AssertApplied(SqliteOperatorIntentStore inbox, OperatorIntentRecord intent, string receipt,
        string result = "applied")
    {
        Assert.Equal(OperatorIntentStatus.Applied, (await inbox.GetAsync(intent.Id))?.Status);
        Assert.Contains($"id={intent.Id} verb={intent.Verb} scope=workspace result={result}", receipt);
    }
}
