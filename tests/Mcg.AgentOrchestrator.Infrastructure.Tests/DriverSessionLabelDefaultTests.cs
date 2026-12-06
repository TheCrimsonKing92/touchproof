using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each test has a private workspace and captures console output locally.
public sealed class DriverSessionLabelDefaultTests
{
    private const string Label = "driver";
    private static readonly DriverUsageInterval ActiveInterval = new(DateTimeOffset.MinValue, DateTimeOffset.MaxValue);

    [Fact]
    public async Task AgentWithoutFlag_PersistsLabelAndLinksLanding()
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var goal = await SaveGoalAsync(workspace);
        Register(workspace, "original", Label, ActiveInterval);

        SubmitProgress(workspace, goal, "agent");

        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        var intent = Assert.Single(await store.ListForGoalAsync(goal.Id.Value));
        Assert.Equal(OperatorIntentVerbs.Progress, intent.Verb);
        Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
        Assert.Equal(OperatorActorKind.Agent, intent.ActorKind);
        Assert.Equal(Label, intent.DriverSessionId);

        var claimed = Assert.IsType<OperatorIntentRecord>(await store.ClaimNextAsync(goal.Id.Value, "test-owner"));
        Assert.Equal(intent.Id, claimed.Id);
        var landedAt = claimed.CreatedAt.AddSeconds(1);
        await store.CompleteAsync(claimed.Id, "test-owner", OperatorIntentStatus.Applied, "applied", landedAt);
        Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(claimed.Id))?.Status);

        Directory.CreateDirectory(workspace.GoalLifecycleEventsDirectory);
        File.WriteAllLines(Path.Combine(workspace.GoalLifecycleEventsDirectory, goal.Id.Value + ".jsonl"),
        [JsonSerializer.Serialize(new
        {
            eventType = "GoalLanded", goalId = goal.Id.Value, timestamp = landedAt, admissionCandidateSha = "abc123"
        })]);
        string[] report = ["driver-usage", "report", "--context", "ctx",
            "--from", FormatTime(claimed.CreatedAt), "--to", FormatTime(landedAt.AddSeconds(1))];
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, CliDriverUsageCommand.Run(report, workspace, output, error));
        Assert.Equal("", error.ToString());
        Assert.Contains("commit=abc123 linked driver", output.ToString());
        Assert.Contains("Accepted landings linked to the report's sessions: 1", output.ToString());
    }

    [Theory]
    [InlineData("agent", "explicit", "explicit")]
    [InlineData("human", null, null)]
    [InlineData("human", "explicit", "explicit")]
    public async Task ActiveRegistration_RespectsExplicitFlagAndActorKind(string actorKind, string? flag, string? expected)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var goal = await SaveGoalAsync(workspace);
        Register(workspace, "original", Label, ActiveInterval);

        SubmitProgress(workspace, goal, actorKind, flag);

        var intent = await ReadIntentAsync(workspace, goal);
        Assert.Equal(Enum.Parse<OperatorActorKind>(actorKind, ignoreCase: true), intent.ActorKind);
        Assert.Equal(expected, intent.DriverSessionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AgentWithoutFlag_LeavesMissingOrUnreadableStoreUntouched(bool corrupt)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var goal = await SaveGoalAsync(workspace);
        const string corruptContents = "Invalid SQLite database";
        Assert.False(File.Exists(workspace.DriverUsageStorePath));
        if (corrupt)
            File.WriteAllText(workspace.DriverUsageStorePath, corruptContents);

        SubmitProgress(workspace, goal, "agent");

        Assert.Null((await ReadIntentAsync(workspace, goal)).DriverSessionId);
        if (corrupt)
            Assert.Equal(corruptContents, File.ReadAllText(workspace.DriverUsageStorePath));
        else
            Assert.False(File.Exists(workspace.DriverUsageStorePath));
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(0, Label)]
    [InlineData(1, null)]
    public async Task AgentWithoutFlag_MatchesHalfOpenIntervalAtPersistedTime(int ticksFromStart, string? expected)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var goal = await SaveGoalAsync(workspace);
        var from = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        Register(workspace, "original", Label, new(from, from.AddTicks(1)));
        var at = from.AddTicks(ticksFromStart).ToOffset(TimeSpan.FromHours(-6));
        var attribution = CliOperatorIntentAttributionResolver.Resolve(CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli,
            actor: null, OperatorActorKind.Agent, driverSessionId: null, workspace, submissionTime: at);

        string[] command = [OperatorIntentVerbs.CriterionEvidenceRecord, "--goal", goal.Id.Value[..8], "criterion-v1-1",
            "operator", new string('a', 40), "receipt", "observation", "passed", "verified", "--actor-kind", "agent"];
        CliCommandHelp.ThrowIfInvalidFlags(command);
        InfrastructureTestSupport.CaptureConsole(() => CliCriterionEvidenceIntents.Submit(command, workspace, goal, attribution));

        var intent = await ReadIntentAsync(workspace, goal);
        Assert.Equal(at, intent.CreatedAt);
        Assert.Equal(expected, intent.DriverSessionId);
    }

    [Theory]
    [InlineData(Label, Label)]
    [InlineData("Driver", null)]
    [InlineData("driver ", null)]
    public async Task AgentWithoutFlag_UsesOnlyOneDistinctOrdinalLabel(string secondLabel, string? expected)
    {
        using var fixture = new ConductorVerbStartTests.Fixture();
        var workspace = fixture.Workspace;
        var goal = await SaveGoalAsync(workspace);
        Register(workspace, "original", Label, ActiveInterval);
        Register(workspace, "overlapping", secondLabel, ActiveInterval);

        SubmitProgress(workspace, goal, "agent");

        Assert.Equal(expected, (await ReadIntentAsync(workspace, goal)).DriverSessionId);
    }

    private static async Task<Goal> SaveGoalAsync(OrchestratorWorkspace workspace)
    {
        InfrastructureTestSupport.SetUpStateDatabase(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Driver attribution", [new TaskSpec(TaskId.New(), "Record evidence", AgentRole.Developer)]);
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec("Driver attribution", ["First criterion", "Second criterion"],
            VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        await new SqliteOrchestratorStateRepository(workspace.SqliteStatePath).SaveAsync(kernel);
        return goal;
    }

    private static void Register(OrchestratorWorkspace workspace, string id, string label, DriverUsageInterval interval)
    {
        SqliteDriverUsageStore.Setup(workspace.DriverUsageStorePath);
        var association = new DriverSessionAssociation("ctx", label, DriverSurface.ClaudeCode, id,
            Path.Combine(workspace.RootDirectory, id + ".jsonl"), null, interval, null);
        Assert.True(new SqliteDriverUsageStore(workspace.DriverUsageStorePath).Register(id, association));
    }

    private static void SubmitProgress(OrchestratorWorkspace workspace, Goal goal, string actorKind, string? driverSession = null)
    {
        string[] args = [OperatorIntentVerbs.Progress, "--goal", goal.Id.Value[..8], "1", "running", "Still working",
            "--actor-kind", actorKind];
        var parts = CliArgumentParser.NormalizeArgs(driverSession is null ? args : [.. args, "--driver-session", driverSession]);
        var state = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        var providers = new InMemoryModelProviderRegistry([]);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;
        InfrastructureTestSupport.CaptureConsole(() => Assert.False(CliPersistentStateRunner.ExecuteCommand(parts,
            state, workspace, ref agents, providers, ref profiles, ref currentGoal)));
    }

    private static async Task<OperatorIntentRecord> ReadIntentAsync(OrchestratorWorkspace workspace, Goal goal)
    {
        var store = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        return Assert.Single(await store.ListForGoalAsync(goal.Id.Value));
    }

    private static string FormatTime(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);
}
