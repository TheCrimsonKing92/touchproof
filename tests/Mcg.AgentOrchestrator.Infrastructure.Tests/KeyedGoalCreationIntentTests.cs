using System.Runtime.InteropServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: each fixture owns its stores and lease. Failure hooks are scoped to its execution context.
public sealed class KeyedGoalCreationIntentTests : CliCommandTestBase
{
    [Fact]
    public async Task EmptyWorkspace_QueuesThenAppliesUnderTheConductorLease()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        const string key = "empty-workspace";

        var output = Execute(workspace, "goal", "Implement leased workspace intake", "--request-key", key, "--epic", SeedCreationEpic(workspace));
        Assert.Contains("\"state\":\"still-committing\"", output);
        Assert.Contains("conductor apply-intents --workspace", output);
        Assert.Empty(await repository.ListGoalMetadataAsync());
        var inbox = OpenInbox(workspace);
        var queued = Assert.Single(await inbox.ListForGoalAsync(OperatorIntentScopes.Workspace));
        Assert.Equal(OperatorIntentVerbs.GoalCreate, queued.Verb);
        Assert.Equal(key, queued.IdempotencyKey);
        Assert.Equal(OperatorIntentStatus.Pending, queued.Status);

        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
        {
            using var error = new StringWriter();
            var opened = false;
            var code = CliConductorCommand.Run(["conductor", "apply-intents", "--workspace"], workspace,
                lockProbe: new ConductorVerbStartTests.FixedProbe(null), error: error,
                stateRepository: _ => { opened = true; return repository; });
            Assert.Equal(1, code);
            Assert.Contains("conduct-loop.lock", error.ToString());
            Assert.False(opened);
            Assert.Empty(await repository.ListGoalMetadataAsync());
            Assert.Equal(OperatorIntentStatus.Pending, (await inbox.GetAsync(queued.Id))!.Status);
            Assert.Contains("\"state\":\"still-committing\"", Execute(workspace, "goal-intake-status", key));
        }

        Assert.Contains("result=applied", ApplyWorkspace(workspace));
        var created = Assert.Single(await repository.ListGoalMetadataAsync());
        var status = Execute(workspace, "goal-intake-status", key);
        Assert.Contains("\"state\":\"created\"", status);
        Assert.Contains($"\"goalId\":\"{created.Id}\"", status);
        Assert.Equal(OperatorIntentStatus.Applied, (await inbox.GetAsync(queued.Id))!.Status);
        Assert.Contains("No pending workspace intents.", ApplyWorkspace(workspace));
    }

    [Fact]
    public async Task OfflineWorkspaceApply_AppliesOtherWorkspaceIntents()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        const string key = "offline-scope";
        Assert.Contains("\"state\":\"still-committing\"", Execute(workspace,
            "goal", "Add scoped offline goal intake", "--request-key", key, "--epic", SeedCreationEpic(workspace)));

        var inbox = OpenInbox(workspace);
        var queued = Assert.Single(await inbox.ListForGoalAsync(OperatorIntentScopes.Workspace));
        var executorsPath = RemoteLaneExecutorConfiguration.ResolveStorePath(workspace.ExecutionDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(executorsPath)!);
        File.WriteAllText(executorsPath, """{"executors":[],"lanes":[],"focusedEvidence":{"mode":"shadow"}}""");
        var payload = new FocusedEvidenceSetOperatorIntentPayload("off", null);
        var unrelated = await inbox.EnqueueAsync(new OperatorIntentRecord(Guid.NewGuid().ToString("N"),
            "offline-scope-focused-evidence", OperatorIntentVerbs.FocusedEvidenceSet,
            OperatorIntentScopes.Workspace, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "test", "cli", "local-process", queued.CreatedAt.AddSeconds(-1)));
        Assert.Equal(OperatorIntentStatus.Pending, unrelated.Status);

        var output = ApplyWorkspace(workspace);

        Assert.Equal(OperatorIntentStatus.Applied, (await inbox.GetAsync(unrelated.Id))!.Status);
        Assert.Contains($"id={unrelated.Id} verb={unrelated.Verb} scope=workspace result=applied", output);
        Assert.Equal("off", RemoteLaneExecutorConfiguration.LoadForFocusedEvidence(executorsPath).FocusedEvidence.Mode);
        Assert.Contains($"id={queued.Id} verb={OperatorIntentVerbs.GoalCreate} scope=workspace result=applied", output);
        Assert.Equal(OperatorIntentStatus.Applied, (await inbox.GetAsync(queued.Id))!.Status);
    }

    [Fact]
    public async Task ReconstructedCoordinator_AppliesClaimAndRecoversAfterCommitWithoutDuplicatingGraph()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        const string key = "restart";
        Assert.Contains("\"state\":\"still-committing\"", Execute(workspace,
            "goal", "Add a durable restart receipt", "--pipeline", "scout", "--request-key", key, "--epic", SeedCreationEpic(workspace)));

        // Simulate interruption after claiming but before application starts.
        var claimed = await OpenInbox(workspace).ClaimNextAsync(OperatorIntentScopes.Workspace, OperatorIntentCoordinator.ClaimOwner);
        Assert.NotNull(claimed);
        var reopened = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        Assert.Empty(await reopened.ListGoalMetadataAsync());
        var working = new AgentOrchestratorKernel();
        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
        using (GoalCreationSideEffectDelivery.UseBeforeEffectDelivery(_ => throw new IOException("interrupted acknowledgement")))
        {
            var coordinator = OperatorIntentCoordinator.CreateDefault(workspace,
                new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction(), reopened));
            Assert.Contains("result=deferred", Assert.Single(coordinator.ExecuteWorkspacePending(working)));
        }

        var stored = new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(key)!;
        Assert.Equal(GoalIntakeRequestStates.Created, stored.State);
        Assert.Equal(OperatorIntentStatus.Claimed, (await OpenInbox(workspace).GetAsync(claimed.Id))!.Status);
        var goalId = new GoalId(stored.GoalId!);
        Assert.Equal(goalId, Assert.Single(working.Goals).Id);
        var first = (await reopened.LoadGoalAsync(goalId))!;
        Assert.Equal(4, first.Tasks.Count);
        var graph = JsonSerializer.Serialize(first.Tasks);

        var recoveredKernel = new AgentOrchestratorKernel();
        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
        {
            var recovered = OperatorIntentCoordinator.CreateDefault(workspace,
                new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction()));
            Assert.Contains("result=applied-recovered", Assert.Single(recovered.ExecuteWorkspacePending(recoveredKernel)));
            Assert.Empty(recovered.ExecuteWorkspacePending(recoveredKernel));
        }
        Assert.Equal(goalId, Assert.Single(recoveredKernel.Goals).Id);
        Assert.Equal(stored, new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(key));
        Assert.Equal(goalId.Value, Assert.Single(await reopened.ListGoalMetadataAsync()).Id);
        Assert.Equal(graph, JsonSerializer.Serialize((await reopened.LoadGoalAsync(goalId))!.Tasks));
        Assert.Equal(OperatorIntentStatus.Applied, (await OpenInbox(workspace).GetAsync(claimed.Id))!.Status);
    }

    [Fact]
    public async Task ConstructionFailure_RollsBackGoalAndReportsStableFailureThroughStatus()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        const string key = "failed-construction";
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Add durable status rendering");
        SeedCreationEpic(workspace, item.Id);
        string[] args = ["simple-goal", "Add durable status rendering", "--backlog-item", item.Id,
            "--backlog-coverage", "full", "--request-key", key];
        Assert.Contains("\"state\":\"still-committing\"", Execute(workspace, args));
        GoalId? attempted = null;
        using (GoalCreationSideEffectDelivery.UseBeforeStateCommit(goalId =>
        {
            attempted = goalId;
            throw new InvalidOperationException("FIXTURE_CONSTRUCTION_FAILED after the goal graph and source claim were prepared");
        }))
        {
            Assert.Contains("result=rejected", ApplyWorkspace(workspace));
        }

        var requests = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        var receipt = requests.Get(key)!;
        Assert.Equal(GoalIntakeRequestStates.Failed, receipt.State);
        Assert.Equal("FIXTURE_CONSTRUCTION_FAILED", receipt.FailureCode);
        Assert.Contains("after the goal graph and source claim were prepared", receipt.FailureDetail);
        Assert.Null(receipt.GoalId);
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        Assert.NotNull(attempted);
        Assert.Null(await repository.LoadGoalAsync(attempted!));
        var kernel = await repository.LoadAsync();
        Assert.Empty(kernel.Goals.SelectMany(goal => goal.Tasks));
        Assert.Empty(kernel.Goals);
        Assert.Null(new SourceBacklogClaimStore(workspace.SqliteStatePath).ResolveClaim(kernel, item.Id));
        Assert.Empty(await repository.ListOutboxMessagesAsync(GoalCreationSideEffectDelivery.OutboxKind));
        var status = Execute(workspace, "goal-intake-status", key);
        Assert.Contains("\"state\":\"failed\"", status);
        Assert.Contains("\"failureCode\":\"FIXTURE_CONSTRUCTION_FAILED\"", status);
        Assert.Contains(receipt.FailureDetail!, status);
        var failure = Assert.Throws<InvalidOperationException>(() => Execute(workspace, args));
        Assert.StartsWith("GOAL_INTAKE_REPLAY_FAILED ", failure.Message);
        Assert.Contains(receipt.FailureDetail!, failure.Message);
        Assert.Equal(receipt, requests.Get(key));
        Assert.Equal(OperatorIntentStatus.Rejected, Assert.Single(await OpenInbox(workspace).ListForGoalAsync(OperatorIntentScopes.Workspace)).Status);
        Assert.Empty(await repository.ListGoalMetadataAsync());
    }

    [Fact]
    public async Task PreviouslyQueuedFollowUpFailsWithoutCreatingAGoal()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        const string key = "queued-dispatch";
        string[] args = ["simple-goal", "Add a durable goal", "--dispatch", "--confirm-dispatch-start",
            "--request-key", key];
        var agents = AgentCatalog.Default().Agents;
        var request = GoalIntakeRequestMapper.Map(args, workspace, agents)!;
        var requests = new GoalIntakeRequestStore(workspace.SqliteStatePath);
        var reservation = request.Reserve(requests);
        var payload = new GoalCreationOperatorIntentPayload(request.RequestKey, request.Fingerprint, request.Mode,
            request.Objective, request.RequestedEpicId, args, null, agents, false);
        var inbox = OpenInbox(workspace);
        var intent = new OperatorIntentRecord(Guid.NewGuid().ToString("N"), key, OperatorIntentVerbs.GoalCreate,
            OperatorIntentScopes.Workspace, null, JsonSerializer.Serialize(payload, OperatorIntentJson.Options), [],
            "test", "cli", "local", DateTimeOffset.UtcNow);
        await inbox.EnqueueAsync(intent);
        Assert.Equal(GoalIntakeRequestStates.StillCommitting, reservation.Record.State);

        Assert.Contains("result=rejected", ApplyWorkspace(workspace));

        var status = Execute(workspace, "goal-intake-status", key);
        Assert.Contains("\"state\":\"failed\"", status);
        Assert.Contains("\"failureCode\":\"GOAL_INTAKE_FOLLOW_UP_UNSUPPORTED\"", status);
        Assert.Equal(OperatorIntentStatus.Rejected, (await inbox.GetAsync(intent.Id))!.Status);
        Assert.Empty(await repository.ListGoalMetadataAsync());
    }

    [Fact]
    public async Task GoalIntake_concurrent_same_key_creates_one_goal()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var epicId = SeedCreationEpic(workspace);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<string> SubmitAsync()
        {
            IReadOnlyList<AgentDefinition> localAgents = AgentCatalog.Default().Agents;
            var localProfiles = WorkerProfileCatalog.Default();
            Goal? localGoal = null;
            await release.Task.ConfigureAwait(false);
            return CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(
                ["simple-goal", "Concurrent keyed task", "--request-key", "concurrent-goal-key", "--epic", epicId],
                new SqliteOrchestratorStateRepository(workspace.SqliteStatePath),
                workspace,
                ref localAgents,
                new InMemoryModelProviderRegistry([]),
                ref localProfiles,
                ref localGoal));
        }

        var first = SubmitAsync();
        var second = SubmitAsync();
        release.SetResult();
        var receipts = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.All(receipts, receipt => Assert.Contains("\"state\":\"still-committing\"", receipt));
        Assert.Empty(await repository.ListGoalMetadataAsync());
        var inbox = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
        Assert.Single(await inbox.ListForGoalAsync(OperatorIntentScopes.Workspace));
        ApplyWorkspace(workspace);
        var goal = Assert.Single((await repository.LoadAsync()).Goals);
        var task = Assert.Single(goal.Tasks);
        ApplyWorkspace(workspace);
        var replayed = Assert.Single((await repository.LoadAsync()).Goals);
        Assert.Equal(goal.Id, replayed.Id);
        Assert.Equal(task.Id, Assert.Single(replayed.Tasks).Id);
        Assert.Equal(
            GoalIntakeRequestStates.Created,
            new GoalIntakeRequestStore(workspace.SqliteStatePath).Get("concurrent-goal-key")!.State);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(600)]
    public async Task ManyStoredGoals_IntentLoadsOnlyDependencyAndSourceClaimOwner(int goalCount)
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var item = await new BacklogStore(workspace.BacklogStorePath).AddAsync("Track scoped intent creation");
        SeedCreationEpic(workspace, item.Id);
        var stored = new AgentOrchestratorKernel();
        var dependency = stored.CreateGoal("Explicit dependency");
        var owner = stored.CreateGoal("Existing source claim owner");
        for (var index = 2; index < goalCount; index++)
            stored.CreateGoal($"Unrelated goal {index}");
        await repository.SaveAsync(stored);
        var claimStore = new SourceBacklogClaimStore(workspace.SqliteStatePath);
        var claim = await repository.TransactAsync((current, _) => Task.FromResult((ShouldSave: false,
            Result: claimStore.EnsureClaimForNewGoal(current, item.Id, owner.Id.Value, SourceBacklogCoverage.Slice))));
        Assert.Equal(owner.Id.Value, claim.OwnerGoalId);
        var working = await repository.LoadGoalsAsync([dependency.Id, owner.Id]);

        const string key = "scoped-creation";
        Assert.Contains("\"state\":\"still-committing\"", Execute(workspace, "goal", "Create one scoped goal",
            "--depends-on", dependency.Id.Value, "--backlog-item", item.Id, "--backlog-coverage", "slice",
            "--request-key", key));
        var reads = new List<GoalSnapshotReadObservation>();
        var observed = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath,
            statementObserver: null, telemetryOptions: null, readObserver: reads.Add);
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace,
            new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction(), observed));
        var snapshotIds = new List<string>();
        var traceErrors = new List<Exception>();
        SnapshotTrace observer = (_, _, statement, _) =>
        {
            try
            {
                // This also sees the transaction's snapshot rows, which bypass the repository read observer.
                var sql = Marshal.PtrToStringUTF8(StatementSql(statement));
                var column = sql switch
                {
                    string select when select.StartsWith("SELECT id, snapshot_json FROM goals", StringComparison.Ordinal) => 1,
                    string select when select.StartsWith("SELECT snapshot_json FROM goals", StringComparison.Ordinal) => 0,
                    _ => -1
                };
                if (column >= 0)
                {
                    using var row = JsonDocument.Parse(Marshal.PtrToStringUTF8(ColumnText(statement, column))!);
                    snapshotIds.Add(row.RootElement.GetProperty("Id").GetString()!);
                }
            }
            catch (Exception ex)
            {
                traceErrors.Add(ex);
            }
            return 0;
        };
        void ObserveConnection(SqliteConnection connection, string path)
        {
            if (path.Equals(workspace.SqliteStatePath, StringComparison.OrdinalIgnoreCase) &&
                TraceSnapshotRows(connection.Handle!, 4, observer, 0) != 0)
            {
                traceErrors.Add(new InvalidOperationException("Could not attach SQLite snapshot row observer."));
            }
        }

        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
        {
            StateDbConnectionFactory.ConnectionOpenedForDiagnostics += ObserveConnection;
            try
            {
                Assert.Contains("result=applied", Assert.Single(coordinator.ExecuteWorkspacePending(working)));
            }
            finally
            {
                StateDbConnectionFactory.ConnectionOpenedForDiagnostics -= ObserveConnection;
                GC.KeepAlive(observer);
            }
        }

        Assert.Empty(traceErrors);
        Assert.DoesNotContain(reads, read => read.Operation == "metadata");
        Assert.Equal(new[] { dependency.Id.Value, owner.Id.Value }.Order(StringComparer.Ordinal),
            snapshotIds.Order(StringComparer.Ordinal));
        var request = new GoalIntakeRequestStore(workspace.SqliteStatePath).Get(key)!;
        Assert.Equal(GoalIntakeRequestStates.Created, request.State);
        var created = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(new GoalId(request.GoalId!)));
        Assert.Equal(dependency.Id.Value, Assert.Single(created.DependsOn!));
        Assert.Equal(item.Id, created.SourceBacklogItemId);
    }

    [Fact]
    public async Task DependencyOmittedFromWorkingKernel_IntentResolvesStoredPrefix()
    {
        using var root = new TemporaryDirectory();
        var workspace = CreateRefinedWorkspace(root.Path);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var stored = new AgentOrchestratorKernel();
        var dependency = stored.CreateGoal("Dependency outside the conductor working set");
        await repository.SaveAsync(stored);
        var working = new AgentOrchestratorKernel();

        var epicId = SeedCreationEpic(workspace);
        const string key = "stored-dependency-prefix";
        Assert.Contains("\"state\":\"still-committing\"", Execute(workspace, "goal", "Create a goal with a stored dependency",
            "--depends-on", dependency.Id.Value[..12].ToUpperInvariant(), "--request-key", key, "--epic", epicId));
        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace,
            new GoalCreationOperatorIntentHandler(workspace, new CliGoalIntentConstruction(), repository));
        using (ConductorLoopLease.Acquire(workspace.OrchestratorDirectory))
            Assert.Contains("result=applied", Assert.Single(coordinator.ExecuteWorkspacePending(working)));

        var created = Assert.Single(working.Goals);
        Assert.Equal(dependency.Id, Assert.Single(created.DependsOn));
        var snapshot = Assert.IsType<GoalSnapshot>(await repository.LoadGoalAsync(created.Id));
        Assert.Equal(dependency.Id.Value, Assert.Single(snapshot.DependsOn!));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SnapshotTrace(uint kind, nint context, nint statement, nint argument);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_trace_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int TraceSnapshotRows(SQLitePCL.sqlite3 database, uint mask, SnapshotTrace callback, nint context);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_sql", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint StatementSql(nint statement);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ColumnText(nint statement, int column);

    internal static string ApplyWorkspace(OrchestratorWorkspace workspace, int expectedExitCode = 0)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = CliConductorCommand.Run(["conductor", "apply-intents", "--workspace"], workspace,
            output: output, error: error);
        var receipt = output.ToString() + error;
        Assert.True(exit == expectedExitCode, $"Expected exit {expectedExitCode}, got {exit}. {receipt}");
        return receipt;
    }

    private static SqliteOperatorIntentStore OpenInbox(OrchestratorWorkspace workspace) =>
        SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);

    private static string Execute(OrchestratorWorkspace workspace, params string[] args)
    {
        var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
        IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
        var profiles = WorkerProfileCatalog.Default();
        Goal? goal = null;
        return CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(args, repository, workspace, ref agents,
            new InMemoryModelProviderRegistry([]), ref profiles, ref goal));
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("keyed-goal-intent-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
