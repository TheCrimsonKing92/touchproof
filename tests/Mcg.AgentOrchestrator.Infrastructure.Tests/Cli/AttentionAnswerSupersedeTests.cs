using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each case owns its workspace, console capture and polling clock.
public sealed class AttentionAnswerSupersedeTests : CliTaskQueryTestSupport
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacement_survives_claimed_replay_after_restart(bool human)
    {
        using var fixture = await CreateAsync(human);
        StateDbMigrations.EnsureUpToDate(fixture.Workspace.SqliteStatePath);
        var repository = new SqliteOrchestratorStateRepository(fixture.Workspace.SqliteStatePath);
        await repository.SaveAsync(fixture.Kernel);
        var path = Path.Combine(fixture.Workspace.OrchestratorDirectory, "reason.txt");
        await File.WriteAllTextAsync(path, "New evidence");
        fixture.Answer("Replacement", "--supersede", "--reason-file", path);
        File.Delete(path);
        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
        var payload = JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options)!;
        Assert.Equal("Replacement", payload.Text);
        Assert.Equal("New evidence", payload.SupersedeReason);

        var expected = $"Replacement\n\nSupersede reason (operator intent {intent.Id}):\nNew evidence";
        OperatorIntentCoordinator.CreateDefault(fixture.Workspace).ExecutePending(fixture.Kernel, fixture.Goal);
        Assert.Equal(OperatorIntentStatus.Claimed, (await fixture.Intents.GetAsync(intent.Id))!.Status);
        var first = await fixture.HistoryAsync();
        Assert.Equal(2, first.Count);
        Assert.Equal(expected, first.Text);

        // Lose the kernel checkpoint while keeping the durable decision and collaboration store.
        var restarted = await repository.LoadAsync();
        var goal = restarted.GetGoal(fixture.Goal.Id);
        var coordinator = OperatorIntentCoordinator.CreateDefault(fixture.Workspace);
        coordinator.ExecutePending(restarted, goal);
        var recovered = fixture with { Kernel = restarted, Goal = goal };
        Assert.Equal((2, expected), await recovered.HistoryAsync());
        await repository.SaveAsync(restarted);

        // Crash after checkpoint but before marking the claim applied.
        var loaded = await repository.LoadAsync();
        var savedGoal = loaded.GetGoal(goal.Id);
        var final = OperatorIntentCoordinator.CreateDefault(fixture.Workspace);
        final.ExecutePending(loaded, savedGoal);
        final.CompletePersisted([savedGoal.Id]);
        Assert.Equal((2, expected), await (fixture with { Kernel = loaded, Goal = savedGoal }).HistoryAsync());
        Assert.Single(savedGoal.Timeline, entry => entry.OperatorIntentApplied?.IntentId == intent.Id);
        Assert.Equal(OperatorIntentStatus.Applied, (await fixture.Intents.GetAsync(intent.Id))!.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plain_answer_rejects_with_supersede_guidance(bool human)
    {
        using var fixture = await CreateAsync(human);
        fixture.Answer("Replacement");
        fixture.Drain();
        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Rejected, intent.Status);
        Assert.Contains("attention answer --supersede", intent.Outcome, StringComparison.Ordinal);
        Assert.Equal((1, "Original"), await fixture.HistoryAsync());
    }

    [Theory]
    [InlineData("--reason", "--supersede")]
    [InlineData("--supersede", "--reason", "  ")]
    [InlineData("--supersede", "--reason=x", "--reason-file=x")]
    [InlineData("--supersede", "--reason", "x")]
    [InlineData("--supersede", "--reason-file", "x")]
    public async Task Invalid_options_fail_before_submission(string missing, params string[] flags)
    {
        using var fixture = await CreateAsync(false);
        var error = Assert.Throws<ArgumentException>(() => fixture.Answer(["Replacement", .. flags]));
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        if (flags.Length == 1) Assert.Contains("--reason-file", error.Message, StringComparison.Ordinal);
        Assert.Empty(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Coordinator_rejects_blank_persisted_reason(string reason)
    {
        using var fixture = await CreateAsync(true);
        var payload = new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, fixture.Target,
            fixture.Goal.Id.Value, "Replacement", OperatorActorKind.Human, SupersedeReason: reason);
        var id = Guid.NewGuid().ToString("N");
        await fixture.Intents.EnqueueAsync(new OperatorIntentRecord(id, id, OperatorIntentVerbs.Answer,
            fixture.Goal.Id.Value, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "operator", "cli", "local-process", DateTimeOffset.UtcNow, ActorKind: OperatorActorKind.Human));
        fixture.Drain();
        var rejected = await fixture.Intents.GetAsync(id);
        Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
        Assert.Contains("reason", rejected.Outcome, StringComparison.Ordinal);
        Assert.Equal((1, "Original"), await fixture.HistoryAsync());
    }

    [Fact]
    public async Task Wait_returns_terminal_supersede_and_usage_lists_options()
    {
        using var fixture = await CreateAsync(false);
        var usage = Assert.Throws<ArgumentException>(() => fixture.Answer()).Message;
        Assert.Contains("--supersede", usage, StringComparison.Ordinal);
        Assert.Contains("--reason ", usage, StringComparison.Ordinal);
        Assert.Contains("--reason-file", usage, StringComparison.Ordinal);
        Assert.Contains("--wait", usage, StringComparison.Ordinal);
        var polls = 0;
        using var polling = OperatorIntentSubmissionWait.Push(TimeProvider.System, TimeSpan.FromSeconds(1), _ =>
        {
            Assert.Equal(1, ++polls);
            fixture.Drain();
        });
        var output = fixture.Answer("Replacement", "--supersede", "--reason", "New evidence", "--wait");
        Assert.Equal(1, polls);
        var intent = Assert.Single(await fixture.Intents.ListForGoalAsync(fixture.Goal.Id.Value));
        Assert.Equal(OperatorIntentStatus.Applied, intent.Status);
        Assert.Contains($"Operator intent {intent.Id}: verb=answer ", output, StringComparison.Ordinal);
        Assert.Contains(" status=Applied ", output, StringComparison.Ordinal);
        Assert.Contains("New evidence", (await fixture.HistoryAsync()).Text, StringComparison.Ordinal);
    }

    private static async Task<Fixture> CreateAsync(bool human)
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var task = new TaskSpec(TaskId.New(), "Choose scope", AgentRole.Planner);
        var goal = kernel.CreateGoal("Replace a ruling", [task]);
        string target;
        if (human)
        {
            var request = kernel.RequestHumanInput(goal.Id, task.Id, "Which scope?");
            kernel.SubmitHumanInput(request.Id, "Original");
            target = request.Id.Value;
        }
        else
        {
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var key = $"spec-clarification:{goal.Id.Value}:scope:replacement";
            var item = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value, "Scope", "Which scope?", key);
            Assert.True(await store.TryResolveAsync(key, "Original"));
            target = item.Id;
        }
        return new Fixture(workspace, kernel, goal, target, human);
    }

    private sealed record Fixture(OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel,
        Goal Goal, string Target, bool Human) : IDisposable
    {
        internal SqliteOperatorIntentStore Intents =>
            SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);

        internal string Answer(params string[] args)
        {
            string[] parts = ["attention", "answer", Goal.Id.Value[..8], Target[..8], .. args];
            CliCommandHelp.ThrowIfInvalidFlags(parts);
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? current = null;
            return CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(CliArgumentParser.NormalizeArgs(parts),
                Kernel, Workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current));
        }

        internal void Drain()
        {
            var coordinator = OperatorIntentCoordinator.CreateDefault(Workspace);
            coordinator.ExecutePending(Kernel, Goal);
            coordinator.CompletePersisted([Goal.Id]);
        }

        internal async Task<(int Count, string Text)> HistoryAsync()
        {
            if (Human)
            {
                var request = Assert.Single(Kernel.HumanInputRequests, candidate => candidate.Id.Value == Target);
                return (request.AnswerHistory.Count, request.AuthoritativeAnswer!.Text);
            }
            var store = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
            var item = Assert.Single(await store.ListAsync(Goal.Id.Value), candidate => candidate.Id == Target);
            return (item.AnswerHistory!.Count, item.AuthoritativeAnswer!.Text);
        }

        public void Dispose() => Directory.Delete(Workspace.RootDirectory, recursive: true);
    }
}
