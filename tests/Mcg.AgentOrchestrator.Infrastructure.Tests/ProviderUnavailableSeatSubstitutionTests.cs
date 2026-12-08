using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository, database and stdin-gated shell process.
// Both the connection adapter and worker launcher are faked, so no provider CLI runs.
public sealed class ProviderUnavailableSeatSubstitutionTests : WorkerDispatchTestSupport
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentDefinition CodexDeveloper =
        AgentCatalog.Default().Agents.Single(agent => agent.Role == AgentRole.Developer);
    private static readonly AgentDefinition ClaudeDeveloper =
        AgentCatalog.AnthropicDefault().Agents.Single(agent => agent.Role == AgentRole.Developer);

    [Fact]
    public async Task FreshCodexSignedOutObservation_SubstitutesAvailableAnthropicDeveloperSeatWithObservedState()
    {
        using var fixture = new Fixture(ClaudeDeveloper);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now.AddMinutes(-1));
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedIn, ObservedAt: Now.AddMinutes(-1)));
        Assert.Equal(CodexDeveloper.Id, fixture.Task.AssignedAgentId);

        var result = fixture.Start();

        Assert.Equal(ClaudeDeveloper.Id, fixture.Task.AssignedAgentId);
        Assert.Equal("claude-cli", Assert.Single(result.Dispatches).Task.LastDispatch!.WorkerName);
        Assert.Single(result.Processes.Tasks);
        Assert.Empty(result.BlockedDiagnostics);
        var substituted = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.ProviderHoldSubstituted);
        Assert.Equal(fixture.Task.Id, substituted.TaskId);
        Assert.Contains("reason=provider-unavailable", substituted.Message);
        Assert.Contains("provider=OpenAI", substituted.Message);
        Assert.Contains("state=SignedOut", substituted.Message);
        Assert.Equal(0, fixture.LocateCalls);
        Assert.Equal(0, fixture.CheckCalls);
    }

    [Fact]
    public async Task NoSameRoleSeatOnAvailableProvider_HoldsWithTypedReasonAndReleasesOnSignedIn()
    {
        var claudeTester = AgentCatalog.AnthropicDefault().Agents.Single(agent => agent.Role == AgentRole.Tester);
        using var fixture = new Fixture(claudeTester);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now.AddMinutes(-1));
        Assert.Equal(CodexDeveloper.Id, fixture.Task.AssignedAgentId);

        var held = fixture.Start();

        Assert.Empty(held.Dispatches);
        Assert.Empty(held.Processes.Tasks);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Task.Status);
        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
        Assert.Null(fixture.Task.LastDispatch);
        var diagnostic = Assert.Single(held.BlockedDiagnostics);
        Assert.Equal(fixture.Task.Id.Value, diagnostic.TaskId);
        Assert.Equal("provider-unavailable", diagnostic.Reason);
        var details = Assert.Single(diagnostic.Details!);
        Assert.Contains("provider=OpenAI", details);
        Assert.Contains("state=SignedOut", details);
        Assert.Contains("codex login", details);

        Assert.Equal("provider-unavailable", Assert.Single(fixture.Start().BlockedDiagnostics).Reason);
        Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("provider-unavailable:", StringComparison.Ordinal));

        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, Now);
        var released = fixture.Start();

        Assert.Empty(released.BlockedDiagnostics);
        Assert.Equal(fixture.Task.Id, Assert.Single(released.Dispatches).Task.Id);
        Assert.Equal("codex-cli", fixture.Task.LastDispatch!.WorkerName);
        Assert.Equal(CodexDeveloper.Id, fixture.Task.AssignedAgentId);
        Assert.Equal(0, fixture.CheckCalls);
    }

    [Fact]
    public async Task ObservationAtTenMinutes_RefreshesOnceAndPersistsRecovery()
    {
        using var fixture = new Fixture();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now.AddMinutes(-10));

        var result = fixture.Start();

        Assert.Equal(fixture.Task.Id, Assert.Single(result.Dispatches).Task.Id);
        Assert.Empty(result.BlockedDiagnostics);
        Assert.Equal(1, fixture.LocateCalls);
        Assert.Equal(1, fixture.CheckCalls);
        var observation = await fixture.Evidence.ReadHostProviderConnectionObservationAsync(
            "codex-cli", ProviderConnectionSource.CodexLoginStatus);
        Assert.Equal(ProviderConnectionResult.SignedIn, observation?.Result);
        Assert.Equal(Now, observation?.ObservedAt);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateSeededDispatchRepository();
        private readonly AgentOrchestratorKernel _kernel = new(new FixedClock());
        private readonly OrchestratorWorkspace _workspace;
        private readonly IReadOnlyList<AgentDefinition> _agents;
        private readonly WorkerProfileCatalog _profiles = WorkerProfileCatalog.Default();
        private readonly GoalId _goalId;
        private readonly ProviderHoldFallbackScenarioTests.PreparationWorker _worker = new();
        private readonly ProviderConnectionStatusAdapters _adapter;
        internal readonly SqliteOrchestratorStateRepository Evidence;
        internal int LocateCalls { get; private set; }
        internal int CheckCalls { get; private set; }
        internal Goal Goal => _kernel.GetGoal(_goalId);
        internal TaskSpec Task => Goal.Tasks.Single();

        internal Fixture(params AgentDefinition[] alternates)
        {
            _agents = [CodexDeveloper, .. alternates];
            _workspace = OrchestratorWorkspace.ForDirectory(_root);
            var goal = InfrastructureTestSupport.MarkGoalRefined(_kernel, _kernel.CreateGoal("Update the fixture.",
                [new TaskSpec(TaskId.New(), "Implement the fixture change.", AgentRole.Developer)]));
            _kernel.ActivateGoal(goal.Id, [CodexDeveloper]);
            _goalId = goal.Id;
            GoalWorktrees.Ensure(_root, goal.Id);
            Evidence = InfrastructureTestSupport.CreateMigratedStateRepository(_workspace.SqliteStatePath);
            _adapter = new(_root, (request, _) =>
            {
                CheckCalls++;
                Assert.Equal(new[] { "login", "status" }, request.Arguments);
                return System.Threading.Tasks.Task.FromResult(new WorkerProcessRunResult(0, "Logged in using ChatGPT", ""));
            }, executable =>
            {
                LocateCalls++;
                return executable;
            }, new FixedTimeProvider());
        }

        internal Task SaveCodexAsync(ProviderConnectionResult state, DateTimeOffset at) =>
            Evidence.SaveProviderConnectionObservationAsync("codex-cli",
                new(ProviderConnectionContext.Host, ProviderConnectionSource.CodexLoginStatus, state, ObservedAt: at));

        internal SubscriptionStartResult Start() => new GoalDispatchOperations().StartSubscriptionReadyTasks(
            _kernel, _workspace, Goal, _agents, _profiles,
            checkpointBeforeWorkerStart: (kernel, _, _, _) => Evidence.SaveAsync(kernel).GetAwaiter().GetResult(),
            runner: new BackgroundDispatchRunner(disableProcessStart: false, startProcess: _worker.Start),
            sandboxOptions: new WorkerSandboxOptions(true, WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget),
            commandExists: DispatcherProviderProbeFakes.ProviderCommandsPresent,
            claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli, utcNow: () => Now,
            providerAvailability: new ProviderAvailabilityResolver(Evidence, _adapter, _profiles, () => Now));

        public void Dispose()
        {
            try { _worker.Dispose(); }
            finally { SharedTestSupport.RemoveTempDirectory(_root); }
        }
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
