using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

// Parallel-safe: each test owns both stores and uses AsyncLocal console capture.
public sealed class CliAttentionAnswerBoundedLoadTests : CliTaskQueryTestSupport
{
    private const string Answer = "Use the selected scope";
    private const string GoalPrefix = "12345678";

    [Theory]
    [InlineData(OperatorAnswerTargetKind.Clarification)]
    [InlineData(OperatorAnswerTargetKind.HumanInput)]
    public async Task StartupAnswer_LoadsOnlyItsGoal(OperatorAnswerTargetKind targetKind)
    {
        using var fixture = new AnswerFixture();
        var goal = fixture.SeedGoals();
        var unrelatedGoal = fixture.Kernel.CreateGoal(new GoalId("45678901dddddddddddddddddddddddd"), "Newer unrelated goal");
        string targetId;
        string[] args;
        if (targetKind == OperatorAnswerTargetKind.Clarification)
        {
            var item = await fixture.RaiseClarificationAsync(goal, "selected-scope");
            targetId = item.Id;
            args = ["attention", "answer", GoalPrefix, targetId, Answer];
        }
        else
        {
            var request = fixture.Kernel.RequestHumanInput(goal.Id, null, "Which scope?", HumanWaitKind.Other);
            targetId = request.Id.Value;
            args = ["attention", "answer", targetId, Answer];
        }
        await fixture.SaveAsync();

        var (currentGoal, hydrated) = await CliReadOnlyStartupHydration.PrepareStartupAsync(args, fixture.Repository);
        Assert.Equal(0, fixture.Repository.WholeLoads);
        Assert.Empty(fixture.Repository.GoalLoads);
        Assert.Null(currentGoal);
        Assert.False(hydrated);

        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        var providers = new InMemoryModelProviderRegistry([]);
        CaptureConsole(() => Assert.False(CliReadOnlyStartupHydration.ExecuteStartupCommand(
            args, fixture.Repository, fixture.Workspace, ref agents, providers, ref profiles, ref currentGoal, hydrated)));

        AssertBoundedLoad(fixture, goal.Id);
        var intent = Assert.Single(await fixture.IntentStore.ListForGoalAsync(goal.Id.Value));
        var payload = ReadAnswer(intent);
        Assert.Equal(targetKind, payload.TargetKind);
        Assert.Equal(targetId, payload.TargetId);
        Assert.Equal(goal.Id.Value, payload.GoalId);
        Assert.Empty(await fixture.IntentStore.ListForGoalAsync(unrelatedGoal.Id.Value));
    }

    [Fact]
    public async Task ScopedClarification_WritesAnswerPhasesWithExistingTimingFields()
    {
        using var fixture = new AnswerFixture();
        var goal = fixture.SeedGoals();
        var item = await fixture.RaiseClarificationAsync(goal, "selected-scope");
        await fixture.SaveAsync();

        ulong counter = 0;
        using var invocation = CliInvocationPhases.Begin(() => counter += 13);
        fixture.Run(["attention", "answer", GoalPrefix, item.Id, Answer]);
        var phases = invocation.Snapshot();
        string[] expected = ["goal-prefix-resolution", "open-human-waits", "goal-load", "intent-enqueue"];
        Assert.Equal(expected, phases.Select(phase => phase.Name));

        var completed = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var started = completed.AddMilliseconds(-250).ToString("O", CultureInfo.InvariantCulture);
        var logs = fixture.Workspace.LogDirectory;
        CliTimingRecorder.Write(logs, "attention", "fresh", started, completed, 100, 0, phases: phases);

        using var log = JsonDocument.Parse(Assert.Single(File.ReadAllLines(Path.Combine(logs, "cli-timing.jsonl"))));
        var record = log.RootElement;
        Assert.Equal(new[] { "timestamp", "verb", "launcher_path", "launcher_elapsed_ms", "app_elapsed_ms",
            "exit_code", "phases" }, record.EnumerateObject().Select(property => property.Name));
        Assert.Equal("attention", record.GetProperty("verb").GetString());
        var recordedPhases = record.GetProperty("phases").EnumerateArray().ToArray();
        Assert.Equal(expected, recordedPhases.Select(phase => phase.GetProperty("name").GetString()));
        Assert.All(recordedPhases, phase =>
        {
            Assert.Equal(new[] { "name", "wall_elapsed_ms", "bytes_read" },
                phase.EnumerateObject().Select(property => property.Name));
            Assert.InRange(phase.GetProperty("wall_elapsed_ms").GetDouble(), 0, double.MaxValue);
            Assert.Equal(13UL, phase.GetProperty("bytes_read").GetUInt64());
        });
    }

    [Theory]
    [InlineData("scoped clarification")]
    [InlineData("global clarification")]
    [InlineData("global clarification with matching goal prefix")]
    [InlineData("open human wait")]
    [InlineData("completed human request")]
    [InlineData("completed request with matching goal prefix")]
    public async Task Answer_EnqueuesWholeKernelPayload(string target)
    {
        using var fixture = new AnswerFixture();
        var goal = fixture.SeedGoals();
        var expectedKind = OperatorAnswerTargetKind.Clarification;
        string targetId;
        string[] selector;
        switch (target)
        {
            case "scoped clarification":
            case "global clarification":
            case "global clarification with matching goal prefix":
                var topic = target == "global clarification with matching goal prefix" ? "23456789" : "selected-scope";
                var item = await fixture.RaiseClarificationAsync(goal, topic);
                targetId = item.Id;
                selector = target == "scoped clarification" ? [GoalPrefix, targetId] : [topic];
                break;
            case "open human wait":
                var open = fixture.Kernel.RequestHumanInput(goal.Id, null, "Which scope?", HumanWaitKind.Other);
                expectedKind = OperatorAnswerTargetKind.HumanInput;
                targetId = open.Id.Value;
                selector = [targetId];
                break;
            case "completed human request":
            case "completed request with matching goal prefix":
                expectedKind = OperatorAnswerTargetKind.HumanInput;
                targetId = "abcdef01aaaaaaaaaaaaaaaaaaaaaaaa";
                fixture.AddCompletedRequest(goal.Id, targetId);
                if (target == "completed request with matching goal prefix")
                    fixture.Kernel.CreateGoal(new GoalId("abcdef01bbbbbbbbbbbbbbbbbbbbbbbb"), "Colliding goal");
                selector = [targetId[..8]];
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(target));
        }

        await fixture.SaveAsync();
        string[] args = ["attention", "answer", .. selector, Answer];
        fixture.Run([.. args, "--idempotency-key", "bounded-route"]);
        fixture.RunWholeKernel([.. args, "--idempotency-key", "whole-kernel"]);

        var intents = await fixture.IntentStore.ListForGoalAsync(goal.Id.Value);
        Assert.Equal(2, intents.Count);
        var actual = Assert.Single(intents, intent => intent.IdempotencyKey == "bounded-route");
        var baseline = Assert.Single(intents, intent => intent.IdempotencyKey == "whole-kernel");
        Assert.Equal(baseline.PayloadJson, actual.PayloadJson);
        Assert.Equal(baseline.Verb, actual.Verb);
        Assert.Equal(baseline.GoalId, actual.GoalId);
        Assert.Equal(OperatorIntentVerbs.Answer, actual.Verb);
        Assert.Equal(goal.Id.Value, actual.GoalId);
        var payload = ReadAnswer(actual);
        Assert.Equal(expectedKind, payload.TargetKind);
        Assert.Equal(targetId, payload.TargetId);
        Assert.Equal(goal.Id.Value, payload.GoalId);
        Assert.Equal(Answer, payload.Text);
        if (target is "scoped clarification" or "global clarification with matching goal prefix" or "open human wait")
            AssertBoundedLoad(fixture, goal.Id);
        else
        {
            Assert.Equal(1, fixture.Repository.WholeLoads);
            Assert.Empty(fixture.Repository.GoalLoads);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Answer_InvalidClarification_KeepsWholeKernelError(bool ambiguous)
    {
        using var fixture = new AnswerFixture();
        Goal goal;
        string[] args;
        string expected;
        if (ambiguous)
        {
            // Seventeen hex IDs guarantee a shared first character.
            var items = new List<CollaborationItem>();
            var owner = new GoalId("owner-goal");
            for (var i = 0; i < 17; i++)
                items.Add(await fixture.RaiseClarificationAsync(owner, $"topic-{i}"));
            var matches = items.GroupBy(item => item.Id[..1]).First(group => group.Count() > 1);
            var prefix = matches.Key;
            goal = fixture.Kernel.CreateGoal(new GoalId(prefix + new string('0', 31)), "Matching goal");
            fixture.Kernel.CreateGoal(owner, "Clarification owner");
            args = ["attention", "answer", prefix, Answer];
            expected = $"Id '{prefix}' is ambiguous ({matches.Count()} matches); use a goal-scoped id from `attention show <goal-id>` or a full correlation key.";
        }
        else
        {
            goal = fixture.SeedGoals();
            args = ["attention", "answer", GoalPrefix, "zz-unknown", Answer];
            expected = $"Clarification id 'zz-unknown' was not found for goal '{goal.Id.Value}'. Run `attention show {GoalPrefix}` to list valid identifiers, including human-wait request ids.";
        }

        await fixture.SaveAsync();
        var actual = Assert.Throws<ArgumentException>(() => fixture.Run(args));
        var baseline = Assert.Throws<ArgumentException>(() => fixture.RunWholeKernel(args));

        Assert.Equal(expected, actual.Message);
        Assert.Equal(baseline.Message, actual.Message);
        if (ambiguous)
        {
            Assert.Equal(0, fixture.Repository.WholeLoads);
            Assert.Empty(fixture.Repository.GoalLoads);
        }
        else
        {
            AssertBoundedLoad(fixture, goal.Id);
        }
        Assert.Empty(await fixture.IntentStore.ListForGoalAsync(goal.Id.Value));
    }

    private static AnswerOperatorIntentPayload ReadAnswer(OperatorIntentRecord intent) =>
        Assert.IsType<AnswerOperatorIntentPayload>(
            JsonSerializer.Deserialize<AnswerOperatorIntentPayload>(intent.PayloadJson, OperatorIntentJson.Options));

    private static void AssertBoundedLoad(AnswerFixture fixture, GoalId expectedGoal)
    {
        Assert.Equal(0, fixture.Repository.WholeLoads);
        Assert.Equal(expectedGoal, Assert.Single(Assert.Single(fixture.Repository.GoalLoads)));
    }

    private sealed class AnswerFixture : IDisposable
    {
        private readonly string root = CreateTempDirectory();
        private readonly SqliteOrchestratorStateRepository repository;
        private readonly CollaborationItemStore collaboration;

        public AnswerFixture()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(Workspace.SqliteStatePath);
            repository = new SqliteOrchestratorStateRepository(Workspace.SqliteStatePath);
            Repository = new CountingRepository(repository);
            collaboration = CollaborationItemStore.ForDirectory(Workspace.OrchestratorDirectory);
        }

        public OrchestratorWorkspace Workspace { get; }
        public AgentOrchestratorKernel Kernel { get; private set; } = new();
        public CountingRepository Repository { get; }
        public SqliteOperatorIntentStore IntentStore =>
            SqliteOperatorIntentStore.ForDirectories(Workspace.OrchestratorDirectory, Workspace.LogDirectory);

        public Goal SeedGoals()
        {
            Kernel.CreateGoal(new GoalId("23456789bbbbbbbbbbbbbbbbbbbbbbbb"), "Unrelated goal");
            Kernel.CreateGoal(new GoalId("34567890cccccccccccccccccccccccc"), "Another unrelated goal");
            return Kernel.CreateGoal(new GoalId(GoalPrefix + new string('a', 24)), "Target goal");
        }

        public Task<CollaborationItem> RaiseClarificationAsync(Goal goal, string topic) =>
            RaiseClarificationAsync(goal.Id, topic);

        public Task<CollaborationItem> RaiseClarificationAsync(GoalId goalId, string topic) =>
            collaboration.RaiseAsync(CollaborationItemType.Clarification, goalId.Value, "Scope", "Which scope?",
                $"spec-clarification:{goalId.Value}:{topic}");

        public void AddCompletedRequest(GoalId goalId, string requestId)
        {
            var snapshot = Kernel.ExportSnapshot();
            var request = new HumanInputRequestSnapshot(requestId, goalId.Value, null, "Previously answered?",
                DateTimeOffset.UnixEpoch, HumanWaitKind.Other, IsCompleted: true, Answer: "Prior answer",
                AnsweredAt: DateTimeOffset.UnixEpoch);
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                HumanInputRequests = [.. snapshot.HumanInputRequests, request]
            });
        }

        public Task SaveAsync() => repository.SaveAsync(Kernel, TestContext.Current.CancellationToken);

        public void Run(string[] args)
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            var providers = new InMemoryModelProviderRegistry([]);
            CaptureConsole(() => Assert.False(CliPersistentStateRunner.ExecuteCommand(
                args, Repository, Workspace, ref agents, providers, ref profiles, ref currentGoal)));
        }

        public void RunWholeKernel(string[] args)
        {
            var wholeKernel = repository.LoadAsync().GetAwaiter().GetResult();
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            var providers = new InMemoryModelProviderRegistry([]);
            CaptureConsole(() => Assert.False(CliCommandDispatcher.ExecuteCommand(
                args, wholeKernel, Workspace, ref agents, providers, ref profiles, ref currentGoal)));
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }

    internal sealed class CountingRepository(SqliteOrchestratorStateRepository inner)
        : ITransactionalOrchestratorStateRepository
    {
        public int WholeLoads { get; private set; }
        public List<GoalId[]> GoalLoads { get; } = [];

        public Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken = default)
        {
            WholeLoads++;
            return inner.LoadAsync(cancellationToken);
        }

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default)
        {
            GoalLoads.Add(goalIds.ToArray());
            return inner.LoadGoalsAsync(goalIds, cancellationToken);
        }

        public Task<IReadOnlyList<GoalSummary>> ListGoalIdStatusesAsync(CancellationToken cancellationToken = default) =>
            inner.ListGoalIdStatusesAsync(cancellationToken);

        public Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(
            CancellationToken cancellationToken = default) => inner.ListOpenHumanInputRequestsAsync(cancellationToken);

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default) =>
            inner.ListGoalMetadataAsync(cancellationToken);

        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(
            IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default) =>
            inner.ListGoalIdsWithCompletedHumanInputAsync(goalIds, cancellationToken);

        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken cancellationToken = default) =>
            inner.ListModelFitHistoryAsync(cancellationToken);

        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken cancellationToken = default) =>
            inner.QueryBestFitForRoleAsync(role, cancellationToken);

        public Task<GoalSnapshot?> LoadGoalAsync(GoalId goalId, CancellationToken cancellationToken = default) =>
            inner.LoadGoalAsync(goalId, cancellationToken);

        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Answer must not save state.");

        public Task SaveGoalSnapshotsAsync(IReadOnlyCollection<GoalSnapshot> goals, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Answer must not save goal snapshots.");

        public Task<T> TransactAsync<T>(Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Answer must not transact.");

        public Task<T> TransactAsync<T>(
            Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Answer must not transact.");

        public Task<T> TransactGoalAsync<T>(GoalId goalId,
            Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("Answer must not transact.");
    }
}
