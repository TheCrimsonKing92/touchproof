using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Core.ProviderConnectionResult;

public sealed class HeldProviderLaunchGateTests
{
    [Fact]
    public async Task HeldProviderRefusesBeforeSpawnAndRecordsHold()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedIn, fixture.Now.AddSeconds(-1));
        var availability = fixture.CreateAvailability();
        Assert.True(availability.GetAvailabilityForProfile(PreparedDispatch.Profile).SignedIn);
        await fixture.SaveStatus(SignedOut, fixture.Now);

        var prepared = fixture.Task.LastDispatch;
        var starts = 0;
        var runner = new BackgroundDispatchRunner(clock: fixture.Clock, disableProcessStart: false,
            startProcess: _ => { starts++; throw new ProcessStartObserved(); },
            launchGate: new ProviderHoldDispatchLaunchGate(() => availability));

        var result = runner.TryStartLatestDispatch(fixture.Kernel, fixture.Goal.Id, fixture.Task.Id, fixture.Workspace.LogDirectory);

        var refusal = Assert.IsType<ProviderHoldLaunchRefusal>(result.LaunchRefusal);
        Assert.Equal(ProviderUnavailableHold.ReasonCode, refusal.ReasonCode);
        Assert.Null(result.ProcessRecord);
        Assert.Equal(0, starts);
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    [Fact]
    public async Task AvailableProviderReachesProcessStart()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedIn, fixture.Now);
        var runner = new BackgroundDispatchRunner(clock: fixture.Clock, disableProcessStart: false,
            startProcess: _ => throw new ProcessStartObserved(),
            launchGate: new ProviderHoldDispatchLaunchGate(fixture.CreateAvailability));

        Assert.Throws<ProcessStartObserved>(() =>
            runner.TryStartLatestDispatch(fixture.Kernel, fixture.Goal.Id, fixture.Task.Id, fixture.Workspace.LogDirectory,
                sandboxOptions: new WorkerSandboxOptions(false, WorkerSandboxOptions.DefaultAccount,
                    WorkerSandboxOptions.DefaultCredentialTarget)));
    }

    [Fact]
    public void SubscriptionRetryDeferralTakesPrecedenceOverLaunchGate()
    {
        using var fixture = new PreparedDispatch();
        fixture.Task.SetSubscriptionRetryAfter(fixture.Now.AddMinutes(30));
        var gate = new ObservedLaunchGate();
        var runner = new BackgroundDispatchRunner(clock: fixture.Clock, disableProcessStart: false,
            startProcess: _ => throw new ProcessStartObserved(), launchGate: gate);

        var error = Assert.Throws<InvalidOperationException>(() =>
            runner.TryStartLatestDispatch(fixture.Kernel, fixture.Goal.Id, fixture.Task.Id, fixture.Workspace.LogDirectory));

        Assert.Contains("retry after", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, gate.Evaluations);
        fixture.AssertNoSpawn();
    }

    [Fact]
    public void RunnerWithoutGateRefusesLaunchAndCanSweep()
    {
        using var fixture = new PreparedDispatch();
        var prepared = fixture.Task.LastDispatch;
        var starts = 0;
        var runner = new BackgroundDispatchRunner(disableProcessStart: false,
            startProcess: _ => { starts++; throw new ProcessStartObserved(); });

        var result = runner.TryStartLatestDispatch(fixture.Kernel, fixture.Goal.Id, fixture.Task.Id, fixture.Workspace.LogDirectory);
        var error = Assert.Throws<DispatchLaunchRefusedException>(() =>
            runner.StartLatestDispatch(fixture.Kernel, fixture.Goal.Id, fixture.Task.Id, fixture.Workspace.LogDirectory));

        Assert.Equal(DispatchLaunchRefusal.GateMissingReasonCode, result.LaunchRefusal?.ReasonCode);
        Assert.Equal(result.LaunchRefusal, error.Refusal);
        Assert.Null(result.ProcessRecord);
        Assert.Equal(0, starts);
        Assert.Equal(0, runner.SweepExitedProcesses(fixture.Kernel, fixture.Goal.Id));
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertNoSpawn();
    }

    [Fact]
    public async Task StartDispatchesReportsHoldWithNullUpstreamResolver()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedOut, fixture.Now);
        var prepared = fixture.Task.LastDispatch;

        var result = new GoalDispatchOperations().StartDispatches(
            fixture.Kernel, fixture.Workspace, fixture.Goal, profiles: fixture.Profiles,
            refreshBeforeStart: false, providerAvailability: null);

        Assert.Empty(result.Tasks);
        Assert.Empty(result.StartFailures!);
        var refusal = Assert.Single(result.StartRefusals!);
        Assert.Equal(fixture.Task.Id, refusal.TaskId);
        Assert.Equal(ProviderUnavailableHold.ReasonCode, refusal.ProviderHold?.Reason);
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    [Fact]
    public async Task CliBatchRequestsPersistenceForLaunchHold()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedOut, fixture.Now);
        var prepared = fixture.Task.LastDispatch;
        var context = new CliExecutionContext(fixture.Kernel, fixture.Workspace, fixture.Providers,
            fixture.Agents, fixture.Profiles, fixture.Goal);

        Assert.True(CliBatchDispatchStart.StartPrepared(context, new HashSet<TaskId> { fixture.Task.Id }));

        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    [Fact]
    public async Task AdvanceStartReportsHoldWithoutRefreshing()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedOut, fixture.Now);
        var prepared = fixture.Task.LastDispatch;

        var error = Assert.Throws<ProviderUnavailableDispatchException>(() =>
            new GoalAdvancementOperations().AdvanceStartRecordedDispatch(
                fixture.Kernel, fixture.Workspace, fixture.Goal, fixture.Task.Id, refreshBeforeStart: false));

        Assert.Equal(ProviderUnavailableHold.ReasonCode, error.Diagnostic.Reason);
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    [Fact]
    public async Task CliLaunchReportsHoldWithoutRefreshing()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedOut, fixture.Now);
        var prepared = fixture.Task.LastDispatch;
        var context = new CliExecutionContext(fixture.Kernel, fixture.Workspace, fixture.Providers,
            fixture.Agents, fixture.Profiles, fixture.Goal);

        var error = Assert.Throws<ProviderUnavailableDispatchException>(() =>
            CliCommandHandlers.LaunchLatestDispatch(context, fixture.Goal, fixture.Task,
                ["start-dispatch"], "start-dispatch", refreshBeforeStart: false));

        Assert.Equal(ProviderUnavailableHold.ReasonCode, error.Diagnostic.Reason);
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    [Fact]
    public async Task SteeringReportsHoldAndDiscardsRestartWithNullUpstreamResolver()
    {
        using var fixture = new PreparedDispatch();
        await fixture.SaveStatus(SignedOut, fixture.Now);
        var original = fixture.Task.LastDispatch!;
        var logRoot = fixture.Workspace.LogDirectory;
        var process = new TaskProcessRecord(6001, original.Command, original.WorkingDirectory,
            Path.Combine(logRoot, "out.log"), Path.Combine(logRoot, "err.log"), Path.Combine(logRoot, "exit.txt"),
            fixture.Now, null, null);
        fixture.Kernel.RecordTaskProcessStarted(fixture.Goal.Id, fixture.Task.Id, process);
        var store = new InMemoryProgressiveReviewSteeringStore();
        await store.EnqueueIntentAsync(new ProgressiveReviewSteerIntent(
            "steering-intent", fixture.Goal.Id.Value, fixture.Task.Id.Value, AgentRole.Developer.ToString(),
            $"{fixture.Goal.Id.Value}|{fixture.Task.Id.Value}|{original.DispatchedAt.UtcTicks}",
            "glance", "input-hash", fixture.Now, "wrong subsystem", "Stay scoped", "Stay scoped", fixture.Now));
        var restartAt = fixture.Now.AddSeconds(1);
        var coordinator = new ProgressiveReviewSteeringCoordinator(fixture.Workspace, fixture.Agents,
            fixture.Profiles, fixture.Providers, store, utcNow: () => restartAt,
            isProcessRunning: _ => false,
            getLineageDescendants: _ => [],
            readProcessIdentity: _ => null,
            cancelProcess: (kernel, goalId, taskId) =>
            {
                var cancelled = process with { CompletedAt = restartAt, WasCancelled = true };
                kernel.RecordTaskProcessCancelled(goalId, taskId, cancelled);
                return cancelled;
            },
            prepareFreshDispatch: (kernel, goal, task, _) =>
                kernel.RecordTaskDispatch(goal.Id, task.Id, original with { DispatchedAt = restartAt }),
            createProviderAvailability: null);

        var result = coordinator.ExecutePending(fixture.Kernel, fixture.Goal);

        var receipt = Assert.Single(store.Receipts);
        Assert.Contains(ProviderUnavailableHold.ReasonCode, receipt.Outcome, StringComparison.Ordinal);
        Assert.Contains(receipt.Outcome, result.ProgressLines);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Task.Status);
        Assert.Null(fixture.Task.LastDispatch);
        fixture.AssertHeldWithoutSpawn();
    }

    private sealed class ProcessStartObserved : Exception;

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class ObservedLaunchGate : IDispatchLaunchGate
    {
        public int Evaluations { get; private set; }

        public DispatchLaunchDecision Evaluate(
            AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch)
        {
            Evaluations++;
            return DispatchLaunchDecision.Allow;
        }
    }

    private sealed class PreparedDispatch : IDisposable
    {
        internal const string Profile = "codex-cli";
        private readonly string _root = SharedTestSupport.CreateTempDirectory();
        private readonly SqliteOrchestratorStateRepository _evidence;
        private readonly GoalId _goalId = new("goal-held-provider");
        private readonly TaskId _taskId = new("task-held-provider");

        internal OrchestratorWorkspace Workspace { get; }
        internal DateTimeOffset Now { get; } = DateTimeOffset.UtcNow;
        internal IClock Clock { get; }
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal => Kernel.GetGoal(_goalId);
        internal TaskSpec Task => Kernel.GetTask(_goalId, _taskId);
        internal IReadOnlyList<AgentDefinition> Agents { get; } = AgentCatalog.Default().Agents;
        internal WorkerProfileCatalog Profiles { get; } = WorkerProfileCatalog.Default();
        internal InMemoryModelProviderRegistry Providers { get; } = new([]);

        internal PreparedDispatch()
        {
            Workspace = OrchestratorWorkspace.ForDirectory(_root);
            _evidence = InfrastructureTestSupport.CreateMigratedStateRepository(Workspace.SqliteStatePath);
            Clock = new FixedClock(Now);
            Kernel = new AgentOrchestratorKernel(Clock);
            var goal = Kernel.CreateGoal(_goalId, "Provider launch gate", [new TaskSpec(_taskId, "Implement fixture", AgentRole.Developer)]);
            InfrastructureTestSupport.MarkGoalRefined(Kernel, goal);
            Kernel.ActivateGoal(_goalId, Agents);
            var dispatch = new TaskDispatchRecord(Profile, "Write-Output 'provider launch fixture'", _root, Now);
            var fingerprint = RetryContextFingerprintFactory.Build(goal, Task, dispatch.ProviderName, dispatch.ModelName,
                dispatch.PaidRoute, reviewedCandidateSha: null, baseIdentity: null, mainIdentity: null);
            Kernel.RecordTaskDispatch(_goalId, _taskId, dispatch with { RetryContextFingerprint = fingerprint });
        }

        internal ProviderAvailabilityResolver CreateAvailability() =>
            new(_evidence, new ProviderConnectionStatusAdapters(_root, (_, _) =>
                throw new InvalidOperationException("Fresh provider evidence should avoid a status probe.")),
                Profiles, () => Now);

        internal Task SaveStatus(ProviderConnectionResult result, DateTimeOffset observedAt) =>
            _evidence.SaveProviderConnectionObservationAsync(Profile, new(
                ProviderConnectionContext.Host, ProviderConnectionSource.CodexLoginStatus, result, ObservedAt: observedAt));

        internal void AssertNoSpawn()
        {
            Assert.Null(Task.LastProcess);
            if (Directory.Exists(Workspace.LogDirectory))
            {
                Assert.Empty(Directory.EnumerateFiles(Workspace.LogDirectory, "*.dispatch.json"));
            }
        }

        internal void AssertHeldWithoutSpawn()
        {
            AssertNoSpawn();
            var entry = Assert.Single(Goal.Timeline, entry => entry.TaskId == _taskId && entry.ProviderUnavailableHold is not null);
            Assert.Equal(Profile, entry.ProviderUnavailableHold!.ProfileName);
        }

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(_root);
    }
}

internal sealed class TestDispatchLaunchGates : IDispatchLaunchGate
{
    internal static IDispatchLaunchGate AllowAll { get; } = new TestDispatchLaunchGates();

    private TestDispatchLaunchGates() { }

    public DispatchLaunchDecision Evaluate(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch) =>
        DispatchLaunchDecision.Allow;
}
