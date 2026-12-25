using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Each fixture owns its store; this collection protects command console and environment state.
[Xunit.Collection(TestCollections.CliProcessEnvironment)]
public sealed class StoppedGoalTaskClosureScenarioTests : CliCommandTestBase
{
    [Fact]
    public async Task ConductLoop_AfterAbandonCancelAndSupersede_FindsNoOpenWork()
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = CreateRefinedWorkspace(root);
            var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            var kernel = new AgentOrchestratorKernel();
            var aAssigned = new TaskSpec(TaskId.New(), "Assigned abandon work", AgentRole.Developer);
            var aWaiting = new TaskSpec(TaskId.New(), "Await abandon input", AgentRole.Reviewer);
            var exited = new TaskSpec(TaskId.New(), "Exited dispatch", AgentRole.Tester);
            var a = kernel.CreateGoal("Abandon open work", [aAssigned, aWaiting, exited]);
            var cAssigned = new TaskSpec(TaskId.New(), "Assigned cancel work", AgentRole.Developer);
            var cWaiting = new TaskSpec(TaskId.New(), "Await cancel input", AgentRole.Reviewer);
            var c = kernel.CreateGoal("Cancel open work", [cAssigned, cWaiting]);
            var sAssigned = new TaskSpec(TaskId.New(), "Assigned supersede work", AgentRole.Developer);
            var sWaiting = new TaskSpec(TaskId.New(), "Await supersede input", AgentRole.Reviewer);
            var s = kernel.CreateGoal("Supersede open work", [sAssigned, sWaiting]);
            var lAssigned = new TaskSpec(TaskId.New(), "Assigned live-goal work", AgentRole.Developer);
            var live = new TaskSpec(TaskId.New(), "Live dispatch", AgentRole.Tester);
            var l = kernel.CreateGoal("Abandon with live work", [lAssigned, live]);
            var goals = new[] { a, c, s, l };
            foreach (var goal in goals)
                kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            var requests = new[]
            {
                kernel.RequestHumanInput(a.Id, aWaiting.Id, "Continue abandon work?", HumanWaitKind.SpecClarification),
                kernel.RequestHumanInput(c.Id, cWaiting.Id, "Continue cancel work?", HumanWaitKind.SpecClarification),
                kernel.RequestHumanInput(s.Id, sWaiting.Id, "Continue supersede work?", HumanWaitKind.SpecClarification)
            };
            RecordRunningProcess(kernel, a, exited, root, processId: 999999);
            RecordRunningProcess(kernel, l, live, root, Environment.ProcessId);
            // RequestHumanInput holds the task and goal; pin the specified Active goal fixtures.
            foreach (var goal in goals)
                kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id) with { Status = GoalStatus.Active });
            await repository.SaveAsync(kernel);

            foreach (var goal in goals)
            {
                var saved = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(goal.Id));
                Assert.Equal(GoalStatus.Active, saved.Status);
                Assert.Equal(WorkTaskStatus.Assigned, saved.Tasks[0].Status);
            }
            foreach (var goal in new[] { a, c, s })
            {
                var saved = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(goal.Id));
                Assert.Equal(WorkTaskStatus.WaitingForHuman, saved.Tasks[1].Status);
            }
            var pending = await repository.ListOpenHumanInputRequestsAsync();
            Assert.Equal(requests.Select(request => request.Id.Value).OrderBy(id => id).ToArray(),
                pending.Select(request => request.Id).OrderBy(id => id).ToArray());
            var savedA = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(a.Id));
            Assert.Equal(999999, savedA.Tasks.Single(task => task.Id == exited.Id.Value).LastProcess!.ProcessId);
            var savedL = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(l.Id));
            var savedLive = savedL.Tasks.Single(task => task.Id == live.Id.Value);
            var liveStatus = savedLive.Status;
            Assert.Equal(WorkTaskStatus.Running, liveStatus);
            Assert.Equal(Environment.ProcessId, savedLive.LastProcess!.ProcessId);

            ExecuteCommand(["abandon-goal", a.Id.Value[..8], "Stop abandon work.", "--confirm-goal-abandon"], repository, workspace);
            ExecuteCommand(["cancel-goal", c.Id.Value[..8], "Stop cancel work.", "--confirm-goal-stop"], repository, workspace);
            ExecuteCommand(["supersede-goal", s.Id.Value[..8], "Stop supersede work.", "--confirm-goal-stop"], repository, workspace);
            // This route leaves the tracked process running; no stop alias or process signal is used.
            ExecuteCommand(["abandon-goal", l.Id.Value[..8], "Leave live work running.", "--confirm-goal-abandon"], repository, workspace);

            foreach (var goal in new[] { a, c, s })
            {
                var stopped = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(goal.Id));
                Assert.Equal(goal.Id == s.Id ? GoalStatus.Superseded : GoalStatus.Cancelled, stopped.Status);
                Assert.All(stopped.Tasks, task => Assert.Equal(WorkTaskStatus.Cancelled, task.Status));
            }
            var stoppedL = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(l.Id));
            Assert.Equal(GoalStatus.Cancelled, stoppedL.Status);
            Assert.Equal(WorkTaskStatus.Cancelled, stoppedL.Tasks.Single(task => task.Id == lAssigned.Id.Value).Status);
            Assert.Equal(liveStatus, stoppedL.Tasks.Single(task => task.Id == live.Id.Value).Status);
            var openRequests = await repository.ListOpenHumanInputRequestsAsync();
            Assert.DoesNotContain(openRequests, request => new[] { a.Id.Value, c.Id.Value, s.Id.Value }.Contains(request.GoalId));
            Assert.Equal(new[] { l.Id }, await repository.ListTerminalGoalIdsWithNonTerminalTasksAsync());

            var output = ExecuteCommand(["conduct", "--loop", "--max-iterations", "1"], repository, workspace);

            var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Single(lines.Where(line => line.StartsWith(StartupSweepStepsLine.Prefix, StringComparison.Ordinal)));
            foreach (var goal in goals)
            {
                Assert.DoesNotContain(lines, line => line.StartsWith($"SWEEP_REPAIR goal={goal.Id.Value[..8]} ", StringComparison.Ordinal));
                Assert.Equal(goal.Id == l.Id ? 1L : 0L, OpenWorkFlag(workspace.SqliteStatePath, goal.Id));
            }
            var afterPassL = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(l.Id));
            Assert.Equal(liveStatus, afterPassL.Tasks.Single(task => task.Id == live.Id.Value).Status);
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    [Xunit.Theory]
    [Xunit.InlineData("supersede-goal")]
    [Xunit.InlineData("cancel-goal")]
    [Xunit.InlineData("abandon-goal")]
    [Xunit.InlineData("stop-supersede")]
    public Task Stop_ProjectsCompleteClosure(string command) => CheckProjection(command);

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public Task Conflict_ProjectsOnlyCommittedAttempt(bool outbox) =>
        CheckProjection("supersede-goal", retry: true, outbox: outbox);

    [Xunit.Fact]
    public Task NoClosableTasks_ProjectsOnlyStop() => CheckProjection("cancel-goal", empty: true);

    private async Task CheckProjection(string command, bool retry = false, bool outbox = true, bool empty = false)
    {
        var root = CreateTempDirectory();
        try
        {
            var workspace = CreateRefinedWorkspace(root);
            var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            var kernel = new AgentOrchestratorKernel();
            var task = new TaskSpec(TaskId.New(), "Open work", AgentRole.Developer);
            var waiting = new TaskSpec(TaskId.New(), "Clarification", AgentRole.Reviewer);
            var goal = kernel.CreateGoal("Closure projection", [task, waiting]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            if (!empty && outbox)
                kernel.RequestHumanInput(goal.Id, waiting.Id, "Proceed?", HumanWaitKind.SpecClarification);
            var snapshot = kernel.ExportGoalSnapshot(goal.Id);
            kernel.ReplaceGoalWithSnapshot(snapshot with
            {
                Status = GoalStatus.Active,
                Tasks = empty ? snapshot.Tasks.Select(item => item with { Status = WorkTaskStatus.Completed }).ToArray()
                    : snapshot.Tasks
            });
            await repository.SaveAsync(kernel);
            var initial = kernel.GetGoal(goal.Id).Timeline;
            var path = Path.Combine(workspace.GoalLifecycleEventsDirectory, $"{goal.Id.Value}.jsonl");
            var writer = new GoalLifecycleEventWriter(workspace.GoalLifecycleEventsDirectory);
            foreach (var entry in initial)
                writer.AppendTimelineEvent(entry);
            AssertSynchronized(initial, path);

            var selector = goal.Id.Value[..8];
            string[] parts = command switch
            {
                "stop-supersede" => ["stop", selector, "Replace", "--as", "supersede", "--confirm-goal-stop"],
                "abandon-goal" => [command, selector, "Stop", "--confirm-goal-abandon"],
                _ => [command, selector, "Stop", "--confirm-goal-stop"]
            };
            SnapshotProbe probe = outbox ? new OutboxProbe(repository, retry) : new SnapshotProbe(repository, retry);
            ExecuteCommand(parts, probe, workspace);

            var saved = (await repository.LoadGoalsAsync([goal.Id])).GetGoal(goal.Id).Timeline;
            if (retry)
                Assert.Equal("Concurrent goal update", (await repository.LoadGoalAsync(goal.Id))!.Objective);
            var logged = AssertSynchronized(saved, path);
            var closure = saved.Skip(initial.Count).ToArray();
            var stop = command is "supersede-goal" or "stop-supersede"
                ? ProgressKind.GoalSuperseded : ProgressKind.GoalCancelled;
            Assert.Equal(stop, closure[0].Kind);
            if (empty)
                Assert.Single(closure);
            else
            {
                Assert.Equal(2, closure.Count(entry => entry.Kind == ProgressKind.TaskCancelled));
                Assert.Contains(closure, entry => entry.Kind == ProgressKind.GoalPolicyDecision);
                if (outbox)
                    Assert.Contains(closure, entry => entry.Kind == ProgressKind.HumanInputReceived);
            }
            Assert.Equal(retry ? 2 : 1, probe.Attempts);
            if (probe is OutboxProbe staged)
            {
                var deliveries = File.ReadLines(path).Skip(initial.Count).Select(line =>
                {
                    using var json = System.Text.Json.JsonDocument.Parse(line);
                    return json.RootElement.GetProperty("deliveryId").GetString();
                }).ToArray();
                Assert.Equal(closure.Length, staged.Committed.Count);
                Assert.Equal(staged.Committed.Select(message => message.Id), deliveries);
                Assert.DoesNotContain(staged.Discarded, message => deliveries.Contains(message.Id));
                Assert.Empty(await repository.ListOutboxMessagesAsync(GoalLifecycleEventOutbox.Kind));
            }
            if (retry)
            {
                Assert.NotEmpty(probe.DiscardedEvents);
                Assert.DoesNotContain(logged, line => probe.DiscardedEvents.Contains(line.Entry));
            }
        }
        finally { SharedTestSupport.RemoveTempDirectory(root); }
    }

    private static StateLogLine[] AssertSynchronized(IReadOnlyList<ProgressEvent> timeline, string path)
    {
        var stored = timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = File.ReadLines(path).Select(StateLogDivergenceComparer.ParseLine).OfType<StateLogLine>().ToArray();
        var report = StateLogDivergenceComparer.Compare(stored, logged);
        Assert.Equal(0, report.StoredOnly);
        Assert.Equal(0, report.Lost);
        Assert.Equal(0, report.Repeated);
        Assert.Equal(stored, logged.Select(line => line.Entry));
        return logged;
    }

    private class SnapshotProbe(ITransactionalOrchestratorStateRepository inner, bool retry)
        : ITransactionalOrchestratorStateRepository
    {
        internal int Attempts { get; private set; }
        internal StateLogEntry[] DiscardedEvents { get; private set; } = [];

        protected async Task AfterApply(GoalSnapshot before, GoalSnapshot after, CancellationToken token)
        {
            if (++Attempts != 1 || !retry) return;
            DiscardedEvents = after.Timeline.Skip(before.Timeline.Count)
                .Select(e => new StateLogEntry(e.Kind.ToString(), e.OccurredAt.UtcTicks, e.Message, e.TaskId)).ToArray();
            // A second writer bumps the version after the closure has run, before the CAS.
            await inner.TransactGoalStateAsync<bool>(new GoalId(before.Id), (state, _) =>
            {
                var current = Assert.IsType<GoalStateSnapshot>(state);
                var updated = current with { Goal = current.Goal with { Objective = "Concurrent goal update" } };
                return Task.FromResult((true, (GoalStateSnapshot?)updated, true));
            }, token);
        }

        public Task<T> TransactGoalAsync<T>(GoalId goalId,
            Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
            CancellationToken cancellationToken = default) =>
            inner.TransactGoalAsync(goalId, async (snapshot, token) =>
            {
                var result = await transaction(snapshot, token);
                await AfterApply(snapshot!, result.NewSnapshot!, token);
                return result;
            }, cancellationToken);

        public Task<AgentOrchestratorKernel> LoadAsync(CancellationToken token = default) => inner.LoadAsync(token);
        public Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken token = default) => inner.SaveAsync(kernel, token);

        public Task<AgentOrchestratorKernel> LoadGoalsAsync(
            IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) =>
            inner.LoadGoalsAsync(goalIds, cancellationToken);

        public Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(
            CancellationToken cancellationToken = default) =>
            inner.ListGoalMetadataAsync(cancellationToken);

        public Task<IReadOnlyList<GoalSummary>> ListConductLoopGoalMetadataAsync(
            CancellationToken cancellationToken = default) =>
            inner.ListConductLoopGoalMetadataAsync(cancellationToken);

        public Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(
            IReadOnlyCollection<GoalId> goalIds,
            CancellationToken cancellationToken = default) =>
            inner.ListGoalIdsWithCompletedHumanInputAsync(goalIds, cancellationToken);

        public Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(
            CancellationToken cancellationToken = default) =>
            inner.ListModelFitHistoryAsync(cancellationToken);

        public Task<IReadOnlyList<ModelOutcomeRecord>> BuildModelOutcomeScorecardAsync(
            int windowSize = ModelOutcomeScorecard.DefaultWindowSize,
            CancellationToken cancellationToken = default) =>
            inner.BuildModelOutcomeScorecardAsync(windowSize, cancellationToken);

        public Task<ModelFitBestFit?> QueryBestFitForRoleAsync(
            AgentRole role,
            CancellationToken cancellationToken = default) =>
            inner.QueryBestFitForRoleAsync(role, cancellationToken);

        public Task<T> TransactAsync<T>(
            Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default) =>
            inner.TransactAsync(transaction, cancellationToken);

        public Task<T> TransactAsync<T>(
            Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
            CancellationToken cancellationToken = default) =>
            inner.TransactAsync(transaction, cancellationToken);

        public Task<GoalSnapshot?> LoadGoalAsync(
            GoalId goalId,
            CancellationToken cancellationToken = default) =>
            inner.LoadGoalAsync(goalId, cancellationToken);

        public Task SaveGoalSnapshotsAsync(
            IReadOnlyCollection<GoalSnapshot> goals,
            CancellationToken cancellationToken = default) =>
            inner.SaveGoalSnapshotsAsync(goals, cancellationToken);

    }

    private sealed class OutboxProbe(IOrchestratorStateOutboxRepository repository, bool retry)
        : SnapshotProbe(repository, retry), IOrchestratorStateOutboxRepository
    {
        internal IReadOnlyList<OrchestratorStateOutboxMessage> Discarded { get; private set; } = [];
        internal IReadOnlyList<OrchestratorStateOutboxMessage> Committed { get; private set; } = [];

        public Task<T> TransactGoalStateWithOutboxAsync<T>(string operationName, GoalId goalId,
            Func<GoalStateSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalStateSnapshot? NewState,
                T Result, IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
            CancellationToken cancellationToken = default) =>
            repository.TransactGoalStateWithOutboxAsync(operationName, goalId, async (state, token) =>
            {
                var result = await transaction(state, token);
                await AfterApply(state!.Goal, result.NewState!.Goal, token);
                Discarded = Committed;
                Committed = result.OutboxMessages.Where(message => message.Kind == GoalLifecycleEventOutbox.Kind).ToArray();
                return result;
            }, cancellationToken);

        public Task<T> TransactWithOutboxAsync<T>(Func<AgentOrchestratorKernel, CancellationToken,
            Task<(bool ShouldSave, T Result, IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
            CancellationToken token = default) => repository.TransactWithOutboxAsync(transaction, token);

        public Task<IReadOnlyList<OrchestratorStateOutboxMessage>> ListOutboxMessagesAsync(
            string kind, CancellationToken token = default) => repository.ListOutboxMessagesAsync(kind, token);

        public Task<OrchestratorStateOutboxState?> GetOutboxStateAsync(string id, CancellationToken token = default) =>
            repository.GetOutboxStateAsync(id, token);

        public Task<bool> TryProcessOutboxMessageAsync(string id,
            Func<OrchestratorStateOutboxMessage, CancellationToken, Task<OrchestratorStateOutboxProcessingResult>> processor,
            CancellationToken token = default) => repository.TryProcessOutboxMessageAsync(id, processor, token);
    }

    private static string ExecuteCommand(string[] parts, ITransactionalOrchestratorStateRepository repository,
        OrchestratorWorkspace workspace)
    {
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? current = null;
        return CaptureConsole(() => CaptureConsoleError(() => CliPersistentStateRunner.ExecuteCommand(
            parts, repository, workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref current)));
    }

    private static long OpenWorkFlag(string path, GoalId goalId)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT terminal_open_work FROM goal_open_work WHERE goal_id = $goal";
        command.Parameters.AddWithValue("$goal", goalId.Value);
        return Assert.IsType<long>(command.ExecuteScalar());
    }
}
