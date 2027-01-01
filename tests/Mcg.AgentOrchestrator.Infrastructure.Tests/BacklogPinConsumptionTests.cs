using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

[Collection(TestCollections.CliProcessEnvironment)]
public sealed class BacklogPinConsumptionTests : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    private static readonly DateTimeOffset FirstPin = DateTimeOffset.UnixEpoch.AddDays(1);

    [Fact]
    public async Task Goal_releases_only_the_source_pin()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "Update CLI help");
        var other = await AddPinned(store, "Improve dashboard layout");
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        FileGoal(workspace, repository, GoalCommand(source, SeedCreationEpic(workspace)));

        Assert.Equal(source.Id, Assert.Single((await repository.LoadAsync()).Goals).SourceBacklogItemId);
        await AssertReleased(workspace, store, source);
        await AssertKept(workspace, store, other);
    }

    [Fact]
    public async Task Owner_claimed_after_preparation_keeps_the_pin()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "Update CLI help");
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        using var hook = GoalCreationSideEffectDelivery.UseBeforeStateCommit(_ =>
        {
            var competing = new AgentOrchestratorKernel();
            var owner = competing.CreateGoal("Competing filing");
            competing.SetGoalSourceBacklogItemLink(owner.Id, source.Id, SourceBacklogCoverage.Full);
            repository.SaveAsync(competing).GetAwaiter().GetResult();
        });

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            FileGoal(workspace, repository, GoalCommand(source, SeedCreationEpic(workspace))));
        Assert.Contains("GOAL_CREATE_PRECONDITION_CHANGED reason=source-backlog-", refusal.Message);
        await AssertKept(workspace, store, source);
    }

    [Fact]
    public async Task Queued_board_fill_releases_only_after_commit()
    {
        using var sandbox = ClearWorkerSandboxEnv();
        var root = CreateTempDirectory();
        var workspace = CreateRefinedWorkspace(root);
        AgentCatalogStore.Save(workspace.AgentCatalogPath, AgentCatalog.Default());
        WorkerProfileStore.Save(workspace.WorkerProfilePath, WorkerProfileCatalog.Default());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "File this tested backlog slice");
        SeedCreationEpic(workspace, source.Id);
        var path = Path.Combine(root, "draft.md");
        File.WriteAllText(path, BoardFillAssessmentTestFixture.Brief);
        var request = new BoardFillIntakeRequest("pinned-draft", path, source.Id);
        var adapter = new BoardFillCliGoalIntake(workspace);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        Assert.True(adapter.File(request, CancellationToken.None).IsPending);
        await AssertKept(workspace, store, source);

        KeyedGoalCreationIntentTests.ApplyWorkspace(workspace);
        Assert.Equal(Assert.Single((await repository.LoadAsync()).Goals).Id.Value, adapter.FindCreatedGoal(request.RequestKey));
        await AssertReleased(workspace, store, source);
    }

    [Fact]
    public async Task Repeated_delivery_records_one_release()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "Update CLI help");
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Update CLI help");
        kernel.SetGoalSourceBacklogItemLink(goal.Id, source.Id, SourceBacklogCoverage.Full);
        var message = GoalCreationSideEffectDelivery.CreateMessage(goal.Id, [], [], sourceBacklogItemId: source.Id);
        var receipt = GoalCreationSideEffectDelivery.Deserialize(message);

        await GoalCreationSideEffectDelivery.DeliverAsync(receipt, workspace, kernel, CancellationToken.None);
        await AssertReleased(workspace, store, source);
        await GoalCreationSideEffectDelivery.DeliverAsync(receipt, workspace, kernel, CancellationToken.None);
        await AssertReleased(workspace, store, source);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Intake_releases_only_linked_pins(bool simple, bool batch)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var sources = new List<BacklogItem> { await AddPinned(store, "Update CLI help label") };
        if (batch)
            sources.Add(await AddPinned(store, "Update program banner"));
        var other = await AddPinned(store, "Improve dashboard layout");
        var kernel = new AgentOrchestratorKernel();
        var parts = new List<string> { "backlog-intake" };
        parts.AddRange(sources.Select(item => item.Title));
        if (simple)
            parts.Add("--create-simple-goal");
        else
            parts.AddRange(["--create-goal", "--pipeline", "scout"]);
        parts.AddRange(["--backlog-coverage", "full", "--epic", SeedCreationEpic(workspace)]);

        ExecuteCliAndCapture(parts, kernel, workspace);

        Assert.Equal(sources.Count, kernel.Goals.Count);
        foreach (var source in sources)
        {
            Assert.Contains(kernel.Goals, goal => goal.SourceBacklogItemId == source.Id);
            await AssertReleased(workspace, store, source);
        }
        await AssertKept(workspace, store, other);
    }

    [Fact]
    public async Task Explicit_repin_gets_a_fresh_time_and_survives_refusal()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "Update CLI help");
        var kernel = new AgentOrchestratorKernel();
        var parts = GoalCommand(source, SeedCreationEpic(workspace));
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        FileGoal(workspace, repository, parts);
        kernel = await repository.LoadAsync();
        await AssertReleased(workspace, store, source);

        var next = FirstPin.AddDays(1);
        var repinned = await store.UpdateAsync(source.Id, new(PinnedAt: next, PinnedAtSpecified: true));
        Assert.Equal(next, repinned.PinnedAt);
        var refusal = Assert.Throws<InvalidOperationException>(() => ExecuteCliAndCapture(
            [.. parts.Take(1), "File a competing goal", .. parts.Skip(2)], kernel, workspace));

        Assert.Contains("source-backlog-consumed", refusal.Message);
        Assert.Equal(next, (await store.GetByExactIdAsync(source.Id))!.PinnedAt);
        Assert.Equal(1L, ReleaseCount(workspace, source.Id));
    }

    [Fact]
    public async Task Unpinned_source_links_without_a_release()
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await store.AddAsync("Update CLI help");
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        FileGoal(workspace, repository, GoalCommand(source, SeedCreationEpic(workspace)));
        var kernel = await repository.LoadAsync();

        Assert.Equal(source.Id, Assert.Single(kernel.Goals).SourceBacklogItemId);
        await AssertKept(workspace, store, source);
        Assert.False(await store.ReleasePinAsync(source.Id, Assert.Single(kernel.Goals).Id.Value));
        await AssertKept(workspace, store, source);
    }

    private static string[] GoalCommand(BacklogItem item, string epic) =>
        ["goal", "Update the CLI help label", "--backlog-item", item.Id, "--backlog-coverage", "full", "--epic", epic];

    private static async Task<BacklogItem> AddPinned(BacklogStore store, string title)
    {
        var item = await store.AddAsync(title,
            "Update one label in src/Mcg.AgentOrchestrator.App/Cli/CliCommandHelp.cs. Done when a focused assertion passes.");
        var pinned = await store.UpdateAsync(item.Id, new(PinnedAt: FirstPin, PinnedAtSpecified: true));
        Assert.Equal(FirstPin, pinned.PinnedAt);
        return pinned;
    }

    private static async Task AssertReleased(OrchestratorWorkspace workspace, BacklogStore store, BacklogItem source)
    {
        var item = await store.GetByExactIdAsync(source.Id);
        Assert.NotNull(item);
        Assert.Null(item.PinnedAt);
        Assert.Equal(source.UpdatedAt, item.UpdatedAt);
        Assert.Equal(1L, ReleaseCount(workspace, source.Id));
    }

    private static async Task AssertKept(OrchestratorWorkspace workspace, BacklogStore store, BacklogItem before)
    {
        var item = await store.GetByExactIdAsync(before.Id);
        Assert.NotNull(item);
        Assert.Equal(before.PinnedAt, item.PinnedAt);
        Assert.Equal(before.UpdatedAt, item.UpdatedAt);
        Assert.Equal(0L, ReleaseCount(workspace, before.Id));
    }

    private static long ReleaseCount(OrchestratorWorkspace workspace, string id)
    {
        using var connection = new SqliteConnection($"Data Source={workspace.BacklogStorePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM backlog_history WHERE backlog_item_id = $id AND action = 'pin-release'";
        command.Parameters.AddWithValue("$id", id);
        return (long)command.ExecuteScalar()!;
    }

    private void FileGoal(OrchestratorWorkspace workspace, ITransactionalOrchestratorStateRepository repository,
        IReadOnlyList<string> parts)
    {
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                new ModelProfile("clarifying-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: ModelFunctionPurposes.SpecRefiner)
        ]));
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        var providers = new InMemoryModelProviderRegistry([new ClarifyingGoalRefinerProvider()]);
        Goal? current = null;
        CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(parts, repository, workspace,
            ref agents, providers, ref profiles, ref current));
    }
}
