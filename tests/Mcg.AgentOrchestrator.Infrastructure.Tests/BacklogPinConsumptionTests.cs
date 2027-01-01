using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

// Parallel-safe: each test owns its workspace and databases and uses the fixture's console capture.
public sealed class BacklogPinConsumptionTests : CliCommandTestBase
{
    private protected override bool UsesGit => false;

    private static readonly DateTimeOffset FirstPin = DateTimeOffset.UnixEpoch.AddDays(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Goal_releases_only_the_source_pin(bool useFinalizer)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var store = new BacklogStore(workspace.BacklogStorePath);
        var source = await AddPinned(store, "Update CLI help");
        var other = await AddPinned(store, "Improve dashboard layout");
        var kernel = new AgentOrchestratorKernel();
        var parts = GoalCommand(source, SeedCreationEpic(workspace));

        if (useFinalizer)
            FileWithFinalizer(parts, kernel, workspace);
        else
            ExecuteCliAndCapture(parts, kernel, workspace);

        Assert.Equal(source.Id, Assert.Single(kernel.Goals).SourceBacklogItemId);
        await AssertReleased(workspace, store, source);
        await AssertKept(workspace, store, other);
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
        ExecuteCliAndCapture(parts, kernel, workspace);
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
        var kernel = new AgentOrchestratorKernel();
        ExecuteCliAndCapture(GoalCommand(source, SeedCreationEpic(workspace)), kernel, workspace);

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

    private void FileWithFinalizer(IReadOnlyList<string> parts, AgentOrchestratorKernel kernel, OrchestratorWorkspace workspace)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        var providers = new InMemoryModelProviderRegistry([]);
        Goal? current = null;
        var finalized = false;
        CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(parts, kernel, workspace,
            ref agents, providers, ref profiles, ref current,
            finalizeGoalCreation: (goal, epicId, _) =>
            {
                new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel).GetAwaiter().GetResult();
                EpicAtCreation.AssignAfterCommit(workspace, PortfolioMemberKind.Goal, goal.Id.Value, epicId);
                finalized = true;
            }));
        Assert.True(finalized);
    }
}
