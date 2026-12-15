using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.CostControl;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Providers;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each fixture owns its repository, database and stdin-gated shell process.
// The CLI cases use fresh persisted observations and the assembly's real-worker process guard.
public sealed class ProviderUnavailableSeatSubstitutionTests : WorkerDispatchTestSupport
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly AgentDefinition CodexDeveloper =
        AgentCatalog.Default().Agents.Single(agent => agent.Role == AgentRole.Developer);
    private static readonly AgentDefinition ClaudeDeveloper =
        AgentCatalog.AnthropicDefault().Agents.Single(agent => agent.Role == AgentRole.Developer);
    private static readonly AgentDefinition RoutedReviewer = AgentCatalog.Default().Agents
        .Single(agent => agent.Role == AgentRole.Reviewer) with { IsProviderRoutingConstrained = false };
    private static readonly AgentDefinition CodexReviewer = RoutedReviewer with
    {
        Id = new AgentId("codex-reviewer-alternate"),
        IsProviderRoutingConstrained = true
    };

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
    public async Task PersistedDefaultAssignment_UsesClaudeOnlyFirstRunRosterForSubstitution()
    {
        using var fixture = new Fixture();
        await fixture.SaveKernelAsync();
        var roster = await fixture.ComposeClaudeOnlyRosterAsync();
        Assert.DoesNotContain(roster, agent => agent.Id == CodexDeveloper.Id);
        var restored = await fixture.Evidence.LoadAsync();
        Assert.Equal(CodexDeveloper.Id, restored.GetTask(fixture.Goal.Id, fixture.Task.Id).AssignedAgentId);

        var result = fixture.Start(restored, roster, admitProviderBudgetProbe: true);

        var dispatch = Assert.Single(result.Dispatches).Task;
        Assert.Equal(fixture.Task.Id, dispatch.Id);
        Assert.Equal(ClaudeDeveloper.Id, dispatch.AssignedAgentId);
        Assert.Equal("claude-cli", dispatch.LastDispatch!.WorkerName);
        Assert.Single(result.Processes.Tasks);
        Assert.Empty(result.BlockedDiagnostics);
        var substitution = Assert.Single(restored.GetGoal(fixture.Goal.Id).Timeline,
            item => item.Kind == ProgressKind.ProviderHoldSubstituted && item.TaskId == dispatch.Id);
        Assert.Contains("reason=provider-unavailable", substitution.Message);
        Assert.Contains("provider=OpenAI", substitution.Message);
        Assert.Contains("state=SignedOut", substitution.Message);
        Assert.Equal(0, fixture.CheckCalls);
    }

    [Fact]
    public async Task PersistedDefaultAssignment_OmittedSeatHoldsAndDispatchesAfterSignIn()
    {
        using var fixture = new Fixture();
        await fixture.SaveKernelAsync();
        var roster = await fixture.ComposeClaudeOnlyRosterAsync();
        Assert.DoesNotContain(roster, agent => agent.Id == CodexDeveloper.Id);
        var goalId = fixture.Goal.Id;
        var taskId = fixture.Task.Id;
        var restored = await fixture.Evidence.LoadAsync();
        fixture.DispatchNow = Now.AddSeconds(1);
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedOut, ObservedAt: fixture.DispatchNow));

        var held = fixture.Start(restored, roster, admitProviderBudgetProbe: true);

        Assert.Empty(held.Dispatches);
        Assert.Empty(held.Processes.Tasks);
        Assert.Equal(GoalStatus.Active, restored.GetGoal(goalId).Status);
        var assigned = restored.GetTask(goalId, taskId);
        Assert.Equal(WorkTaskStatus.Assigned, assigned.Status);
        Assert.Equal(CodexDeveloper.Id, assigned.AssignedAgentId);
        Assert.Null(assigned.LastDispatch);
        var diagnostic = Assert.Single(held.BlockedDiagnostics, item => item.Reason == "provider-unavailable");
        Assert.Equal(taskId.Value, diagnostic.TaskId);
        var details = Assert.Single(diagnostic.Details!);
        Assert.Contains("provider=OpenAI", details);
        Assert.Contains("state=SignedOut", details);
        Assert.Contains("codex login", details);

        await fixture.Evidence.SaveAsync(restored);
        restored = await fixture.Evidence.LoadAsync();
        var holdEvent = Assert.Single(restored.GetGoal(goalId).Timeline,
            item => item.TaskId == taskId && item.ProviderUnavailableHold is not null);
        var receipt = Assert.IsType<ProviderUnavailableHoldReceipt>(holdEvent.ProviderUnavailableHold);
        Assert.Equal(CodexDeveloper.Id, receipt.AssignedAgentId);
        Assert.Equal("OpenAI", receipt.Provider);
        Assert.Equal("codex-cli", receipt.ProfileName);
        Assert.Equal(ProviderConnectionResult.SignedOut, receipt.State);
        Assert.Contains("codex login", receipt.Fix);
        fixture.DispatchNow = Now.AddSeconds(2);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, fixture.DispatchNow);

        var released = fixture.Start(restored, roster, admitProviderBudgetProbe: true);

        Assert.Empty(released.BlockedDiagnostics);
        var dispatch = Assert.Single(released.Dispatches).Task;
        Assert.Equal(taskId, dispatch.Id);
        Assert.Equal(CodexDeveloper.Id, dispatch.AssignedAgentId);
        Assert.Equal("codex-cli", dispatch.LastDispatch!.WorkerName);
        Assert.Equal(taskId, Assert.Single(released.Processes.Tasks).Id);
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
    public async Task StaleSignedOutObservation_TimeoutPreservesHoldAcrossDispatchPassesUntilSignedIn()
    {
        using var fixture = new Fixture { CodexTimesOut = true, DispatchNow = Now.AddMinutes(-1) };
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now.AddMinutes(-10));
        Assert.Equal("provider-unavailable", Assert.Single(fixture.Start().BlockedDiagnostics).Reason);

        fixture.DispatchNow = Now;
        var timedOut = fixture.Start();
        Assert.Empty(timedOut.Dispatches);
        Assert.Empty(timedOut.Processes.Tasks);
        var diagnostic = Assert.Single(timedOut.BlockedDiagnostics);
        Assert.Equal("provider-unavailable", diagnostic.Reason);
        Assert.Contains("provider=OpenAI", Assert.Single(diagnostic.Details!));
        Assert.Contains("state=SignedOut", Assert.Single(diagnostic.Details!));
        Assert.Contains("codex login", Assert.Single(diagnostic.Details!));
        var latest = await fixture.Evidence.ReadHostProviderConnectionObservationAsync(
            "codex-cli", ProviderConnectionSource.CodexLoginStatus);
        Assert.Equal(ProviderConnectionResult.TimedOut, latest?.Result);

        fixture.DispatchNow = Now.AddSeconds(1);
        await fixture.SaveCodexAsync(ProviderConnectionResult.Unknown, fixture.DispatchNow);
        var heldAgain = fixture.Start();
        Assert.Empty(heldAgain.Dispatches);
        Assert.Equal(diagnostic.Details, Assert.Single(heldAgain.BlockedDiagnostics).Details);
        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
        Assert.Equal(WorkTaskStatus.Assigned, fixture.Task.Status);
        Assert.Equal(1, fixture.CheckCalls);

        fixture.DispatchNow = Now.AddSeconds(2);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, fixture.DispatchNow);
        var released = fixture.Start();
        Assert.Empty(released.BlockedDiagnostics);
        Assert.Equal(fixture.Task.Id, Assert.Single(released.Processes.Tasks).Id);
        Assert.Equal(1, fixture.CheckCalls);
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

    [Fact]
    public async Task StaleObservation_RefreshesInsideOutboxTransactionAndCommitsWithHold()
    {
        using var fixture = new Fixture { CodexSignedIn = false };
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, Now.AddMinutes(-10));
        await fixture.SaveKernelAsync();

        var result = await fixture.Evidence.TransactWithOutboxAsync((kernel, _) =>
        {
            IReadOnlyList<OrchestratorStateOutboxMessage> messages = [];
            return System.Threading.Tasks.Task.FromResult((true, fixture.Start(kernel), messages));
        });

        Assert.Empty(result.Dispatches);
        Assert.Empty(result.Processes.Tasks);
        Assert.Equal("provider-unavailable", Assert.Single(result.BlockedDiagnostics).Reason);
        Assert.Equal(1, fixture.CheckCalls);
        var observation = await fixture.Evidence.ReadHostProviderConnectionObservationAsync(
            "codex-cli", ProviderConnectionSource.CodexLoginStatus);
        Assert.Equal(ProviderConnectionResult.SignedOut, observation?.Result);
        Assert.Equal(Now, observation?.ObservedAt);
        var persisted = (await fixture.Evidence.LoadAsync()).GetGoal(fixture.Goal.Id);
        Assert.Contains(persisted.Timeline, item => item.TaskId == fixture.Task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message.Contains("state=SignedOut", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OmittedDefaultSeat_ConfirmedSubscriptionDispatchPersistsTypedHold()
    {
        using var fixture = new Fixture();
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync();

        Assert.True(fixture.ExecuteCliWithRoster(roster, "subscription-dispatch", "1", "--confirm-dispatch-start"));

        await fixture.AssertPersistedOmittedSeatHoldAsync();
    }

    [Fact]
    public async Task Advance_OmittedCodexSeatPersistsTypedHold()
    {
        using var fixture = new Fixture();
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync();

        Assert.True(fixture.ExecuteCliWithRoster(roster, "advance", fixture.Goal.Id.Value[..8]));

        await fixture.AssertPersistedOmittedSeatHoldAsync();
    }

    [Fact]
    public async Task ConfirmedOverride_OmittedCodexSeatDispatchesOnSignedInClaude()
    {
        using var fixture = new Fixture();
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync(claudeSignedIn: true);

        var launched = fixture.CaptureConfirmedSubscriptionDispatchWithRoster(roster,
            "subscription-dispatch", "1", "--confirm-dispatch-start", "--subscription", "claude-cli");

        Assert.NotNull(launched);
        Assert.Equal(CodexDeveloper.Id, launched.AssignedAgentId);
        Assert.Equal("claude-cli", launched.LastDispatch?.WorkerName);
        Assert.DoesNotContain(fixture.Goal.Timeline, entry => entry.ProviderUnavailableHold is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainPolicy_OmittedCodexSeatRequiresEffectiveProviderAllowed(bool allowClaude)
    {
        using var fixture = new Fixture { DispatchNow = DateTimeOffset.UtcNow };
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync(claudeSignedIn: true);
        var policy = GoalDrainPolicy.Default with { AllowedProviders = allowClaude ? ["OpenAI", "Anthropic"] : ["OpenAI"] };

        var result = fixture.Start(roster: roster, drainPolicy: policy);

        if (allowClaude)
        {
            var launched = Assert.Single(result.Processes.Tasks);
            Assert.Equal(ClaudeDeveloper.Id, launched.AssignedAgentId);
            Assert.Equal("claude-cli", launched.LastDispatch?.WorkerName);
            return;
        }

        Assert.Empty(result.Dispatches);
        Assert.Empty(result.Processes.Tasks);
        Assert.Equal(CodexDeveloper.Id, fixture.Task.AssignedAgentId);
        Assert.Contains(fixture.Goal.Timeline, entry =>
            entry.Message.Contains("provider Anthropic is not allowed by drain policy", StringComparison.Ordinal));
        Assert.Contains(result.BlockedDiagnostics, item => item.Reason == ProviderUnavailableHold.ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyBatch_AnomalousPaidReplacementRequiresConfirmation(bool confirmed)
    {
        using var fixture = new Fixture { DispatchNow = DateTimeOffset.UtcNow };
        fixture.SetBehavioralContract(new string('x', 45_000));
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync(claudeSignedIn: true);

        if (!confirmed)
        {
            var error = Assert.Throws<PreparedSubscriptionConfirmationRequiredException>(() =>
                fixture.Start(roster: roster, paidPromptCostConfirmed: false));
            Assert.Contains(SubscriptionPromptCostGuard.CliConfirmationFlag, error.Message);
            Assert.Equal(ClaudeDeveloper.Id, fixture.Task.AssignedAgentId);
            Assert.Null(fixture.Task.LastProcess);
            return;
        }

        var result = fixture.Start(roster: roster, paidPromptCostConfirmed: true);

        var launched = Assert.Single(result.Processes.Tasks);
        Assert.Equal(ClaudeDeveloper.Id, launched.AssignedAgentId);
        Assert.Equal("claude-cli", launched.LastDispatch?.WorkerName);
        Assert.True(SubscriptionPromptCostGuard.EvaluatePreparedDispatchStart(fixture.Goal, launched)?.IsAnomalous);
    }

    [Theory]
    [InlineData("start-subscription-ready-goals")]
    [InlineData("drain-goals", "--apply", "--confirm-goal-drain")]
    public async Task CrossGoalPaidReplacementRefusalPreservesEarlierStart(string command, params string[] flags)
    {
        using var fixture = new Fixture(includeEarlierCheapGoal: true);
        using var processes = fixture.TrackProcesses();
        var earlierGoal = Assert.IsType<Goal>(fixture.EarlierGoal);
        var laterGoalId = fixture.Goal.Id;
        fixture.SetBehavioralContract(new string('x', 45_000));
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync(claudeSignedIn: true);

        var planned = CrossGoalSubscriptionStartPlanner.Build(await fixture.Evidence.LoadAsync(), roster,
            WorkerProfileCatalog.Default()).FirstBatchCandidates;
        Assert.Collection(planned,
            firstCandidate => Assert.Equal(earlierGoal.Id.Value, firstCandidate.GoalId),
            secondCandidate =>
            {
                Assert.Equal(laterGoalId.Value, secondCandidate.GoalId);
                Assert.False(secondCandidate.RequiresCostConfirmation);
            });

        var error = Assert.Throws<InvalidOperationException>(() => fixture.ExecuteCliWithRoster(roster,
            [command, "--confirm-batch-start", "--confirm-readiness-risk", "--autonomy", "safe-auto", .. flags]));
        Assert.Contains(SubscriptionPromptCostGuard.CliConfirmationFlag, error.Message);

        var persisted = await fixture.Evidence.LoadAsync();
        var earlier = Assert.Single(persisted.GetGoal(earlierGoal.Id).Tasks);
        Assert.Equal("claude-cli", earlier.LastDispatch?.WorkerName);
        var process = Assert.IsType<TaskProcessRecord>(earlier.LastProcess);
        await TestOwnedDispatchProcesses.AwaitCompletionAsync(process);
        Assert.True(DispatchExitArtifacts.TryRead(process.ExitCodePath, out var exitArtifact));
        Assert.Equal(0, exitArtifact.ExitCode);
        Assert.Equal(DispatchExitArtifactOrigin.Native, exitArtifact.Origin);

        var later = Assert.Single(persisted.GetGoal(laterGoalId).Tasks);
        Assert.Equal(WorkTaskStatus.Assigned, later.Status);
        Assert.Equal(CodexDeveloper.Id, later.AssignedAgentId);
        Assert.Null(later.LastDispatch);
        Assert.Null(later.LastProcess);
    }

    [Theory]
    [InlineData("start-subscription-ready-goals")]
    [InlineData("drain-goals", "--apply", "--confirm-goal-drain")]
    public async Task CrossGoalConfirmedReplacementDefersWhenPreparedProviderQuotaIsUsed(string command, params string[] flags)
    {
        using var fixture = new Fixture(includeEarlierCheapGoal: true);
        using var processes = fixture.TrackProcesses();
        var earlierGoalId = Assert.IsType<Goal>(fixture.EarlierGoal).Id;
        var laterGoalId = fixture.Goal.Id;
        fixture.SetBehavioralContract(new string('x', 45_000));
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync(claudeSignedIn: true);
        var planned = CrossGoalSubscriptionStartPlanner.Build(await fixture.Evidence.LoadAsync(), roster,
            WorkerProfileCatalog.Default(), costRiskConfirmed: true).FirstBatchCandidates;
        Assert.Collection(planned,
            earlier => Assert.Equal((earlierGoalId.Value, "Anthropic"), (earlier.GoalId, earlier.ProviderKey)),
            later => Assert.Equal((laterGoalId.Value, "OpenAI"), (later.GoalId, later.ProviderKey)));

        Assert.True(fixture.ExecuteCliWithRoster(roster,
            [command, "--confirm-batch-start", "--confirm-readiness-risk", "--autonomy", "safe-auto",
                SubscriptionPromptCostGuard.CliConfirmationFlag, .. flags]));

        var persisted = await fixture.Evidence.LoadAsync();
        var launched = Assert.Single(persisted.GetGoal(earlierGoalId).Tasks);
        Assert.Equal("claude-cli", launched.LastDispatch?.WorkerName);
        var process = Assert.IsType<TaskProcessRecord>(launched.LastProcess);
        await TestOwnedDispatchProcesses.AwaitCompletionAsync(process);
        Assert.True(DispatchExitArtifacts.TryRead(process.ExitCodePath, out var exitArtifact));
        Assert.Equal(0, exitArtifact.ExitCode);
        Assert.Equal(DispatchExitArtifactOrigin.Native, exitArtifact.Origin);

        var laterTask = Assert.Single(persisted.GetGoal(laterGoalId).Tasks);
        Assert.Equal(WorkTaskStatus.Assigned, laterTask.Status);
        Assert.Equal(CodexDeveloper.Id, laterTask.AssignedAgentId);
        Assert.Null(laterTask.LastDispatch);
        Assert.Null(laterTask.LastProcess);
    }

    [Fact]
    public async Task CrossGoalQuotaDeferral_PreservesSiblingProviderHoldReceiptAndDiagnostic()
    {
        var claudeIdeation = AgentCatalog.AnthropicDefault().Agents.Single(agent => agent.Role == AgentRole.Ideation)
            with { IsProviderRoutingConstrained = true };
        using var fixture = new Fixture();
        var goalId = fixture.Goal.Id;
        var heldTaskId = fixture.Task.Id;
        var quotaTaskId = fixture.AddAssignedTask(claudeIdeation, "Explore alternatives for the fixture.").Id;
        await fixture.SaveKernelAsync();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now);
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedIn, ObservedAt: Now));
        var state = await fixture.Evidence.LoadAsync();

        var result = fixture.Start(state, roster: [CodexDeveloper, claudeIdeation],
            providersStartedInCrossGoalBatch: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Anthropic" });

        var selected = Assert.Single(result.ParallelPlan.Batches).IntentIds;
        Assert.Equal(2, selected.Count);
        Assert.Contains(heldTaskId.Value, selected);
        Assert.Contains(quotaTaskId.Value, selected);
        var quota = Assert.Single(result.BlockedDiagnostics, item =>
            item.Reason == GoalDispatchOperations.CrossGoalProviderQuotaReason);
        Assert.Equal(quotaTaskId.Value, quota.TaskId);
        var unavailable = Assert.Single(result.BlockedDiagnostics, item => item.Reason == ProviderUnavailableHold.ReasonCode);
        Assert.Equal(heldTaskId.Value, unavailable.TaskId);
        var details = Assert.Single(unavailable.Details!);
        Assert.Contains("provider=OpenAI", details);
        Assert.Contains("state=SignedOut", details);
        Assert.Contains("codex login", details);
        Assert.Empty(result.Dispatches);
        Assert.Empty(result.Processes.Tasks);

        await fixture.Evidence.SaveAsync(state);
        var persisted = (await fixture.Evidence.LoadAsync()).GetGoal(goalId);
        Assert.Equal(GoalStatus.Active, persisted.Status);
        Assert.All(persisted.Tasks, task =>
        {
            Assert.Equal(WorkTaskStatus.Assigned, task.Status);
            Assert.Null(task.LastDispatch);
            Assert.Null(task.LastProcess);
        });
        var entry = Assert.Single(persisted.Timeline, item => item.ProviderUnavailableHold is not null);
        Assert.Equal(heldTaskId, entry.TaskId);
        var receipt = Assert.IsType<ProviderUnavailableHoldReceipt>(entry.ProviderUnavailableHold);
        Assert.Equal(CodexDeveloper.Id, receipt.AssignedAgentId);
        Assert.Equal("OpenAI", receipt.Provider);
        Assert.Equal(ProviderConnectionResult.SignedOut, receipt.State);
        Assert.Contains("codex login", receipt.Fix);
    }

    [Theory]
    [InlineData("start-subscription-ready", "--confirm-readiness-risk")]
    [InlineData("start-subscription-ready-goals", "--confirm-readiness-risk")]
    [InlineData("drain-goals", "--apply", "--confirm-goal-drain", "--confirm-readiness-risk")]
    public async Task OmittedDefaultSeat_ReadyCommandsPersistTypedHold(string command, params string[] flags)
    {
        using var fixture = new Fixture();
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync();

        Assert.True(fixture.ExecuteCliWithRoster(roster,
            [command, "--confirm-batch-start", "--autonomy", "safe-auto", .. flags]));

        await fixture.AssertPersistedOmittedSeatHoldAsync();
    }

    [Fact]
    public async Task OmittedDefaultSeat_PreparedStartPersistsTypedHoldAndPreservesDispatch()
    {
        using var fixture = new Fixture();
        var prepared = fixture.PrepareSingleDispatch();
        Assert.Equal("codex-cli", prepared.WorkerName);
        Assert.Equal(WorkTaskStatus.Running, fixture.Task.Status);
        Assert.Null(fixture.Task.LastProcess);
        var roster = await fixture.SaveWithUnavailableOmittedCodexAsync();

        Assert.True(fixture.ExecuteCliWithRoster(roster, "start-dispatch", "1", "--confirm-dispatch-start"));

        await fixture.AssertPersistedOmittedSeatHoldAsync(prepared);
    }

    [Fact]
    public async Task PreparedApiOnlySeat_SignedOutCodexHarnessHoldsBeforeRefresh()
    {
        using var fixture = new Fixture();
        var prepared = fixture.PrepareSingleDispatch();
        Assert.Equal("codex-cli", prepared.WorkerName);
        Assert.Equal(CodexDeveloper.Id.Value, prepared.AssignedAgentId);
        var apiOnlySeat = CodexDeveloper with { ExecutionPolicy = AgentExecutionPolicy.ApiOnly, Subscription = null };
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now);

        var error = Assert.Throws<ProviderUnavailableDispatchException>(() => fixture.RefreshPreparedDispatch([apiOnlySeat]));

        Assert.Equal(ProviderUnavailableHold.ReasonCode, error.Diagnostic.Reason);
        Assert.Contains("state=SignedOut", error.Diagnostic.ToLine());
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        Assert.Null(fixture.Task.LastProcess);
    }

    [Fact]
    public Task ConfirmedSubscriptionDispatch_HoldsInPersistentCliWithoutPreparingOrLaunching() =>
        AssertConfirmedDispatchHolds("subscription-dispatch", "1", "--confirm-dispatch-start");

    [Fact]
    public async Task ConfirmedSubscriptionDispatch_ReasoningOnlyOverrideSubstitutesAndPreservesEffort()
    {
        using var fixture = new Fixture(ClaudeDeveloper);
        var observedAt = DateTimeOffset.UtcNow;
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, observedAt);
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedIn, ObservedAt: observedAt));
        await fixture.SaveKernelAsync();
        Assert.Equal(CodexDeveloper.Id, fixture.Task.AssignedAgentId);

        var launched = fixture.CaptureConfirmedSubscriptionDispatch(
            "subscription-dispatch", "1", "--confirm-dispatch-start", "--subscription-reasoning", "medium");

        Assert.NotNull(launched);
        Assert.Equal(ClaudeDeveloper.Id, launched.AssignedAgentId);
        Assert.NotNull(launched.LastDispatch);
        Assert.Equal("claude-cli", launched.LastDispatch.WorkerName);
        Assert.Equal("medium", launched.LastDispatch.ReasoningEffort);
        var substitution = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.ProviderHoldSubstituted);
        Assert.Equal(launched.Id, substitution.TaskId);
        Assert.Contains("state=SignedOut", substitution.Message);
    }

    [Fact]
    public Task ConfirmedProfileDispatch_HoldsInPersistentCliWithoutPreparingOrLaunching() =>
        AssertConfirmedDispatchHolds("profile-dispatch", "1", "codex-cli", "--confirm-dispatch-start");

    private static async Task AssertConfirmedDispatchHolds(params string[] command)
    {
        using var fixture = new Fixture();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, DateTimeOffset.UtcNow);
        await fixture.SaveKernelAsync();

        Assert.True(fixture.ExecuteCli(command));

        var goal = (await fixture.Evidence.LoadAsync()).GetGoal(fixture.Goal.Id);
        var task = Assert.Single(goal.Tasks);
        Assert.Equal(GoalStatus.Active, goal.Status);
        Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        Assert.Null(task.LastDispatch);
        Assert.Null(task.LastProcess);
        var hold = Assert.Single(goal.Timeline, item => item.TaskId == task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("provider-unavailable:", StringComparison.Ordinal));
        Assert.Contains("provider=OpenAI", hold.Message);
        Assert.Contains("state=SignedOut", hold.Message);
        Assert.Contains("codex login", hold.Message);
    }

    [Theory]
    [InlineData("advance-subscription", "--confirm-subscription-advance", ProviderConnectionResult.SignedOut, "codex login")]
    [InlineData("advance-subscription", "--confirm-subscription-advance", ProviderConnectionResult.ToolMissing, "install the codex CLI")]
    [InlineData("run-goal", "--confirm-batch-start", ProviderConnectionResult.SignedOut, "codex login")]
    public async Task Advance_UnavailableProvider_PersistsHoldBeforePreparing(
        string command, string confirmation, ProviderConnectionResult state, string fix)
    {
        using var fixture = new Fixture();
        await fixture.SaveCodexAsync(state, DateTimeOffset.UtcNow);
        await fixture.SaveKernelAsync();

        var arguments = command == "run-goal"
            ? new[] { command, confirmation, "--confirm-readiness-risk" }
            : new[] { command, confirmation };
        Assert.True(fixture.ExecuteCli(arguments));

        var goal = (await fixture.Evidence.LoadAsync()).GetGoal(fixture.Goal.Id);
        var task = Assert.Single(goal.Tasks);
        Assert.Equal(GoalStatus.Active, goal.Status);
        Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        Assert.Null(task.LastDispatch);
        Assert.Null(task.LastProcess);
        var hold = Assert.Single(goal.Timeline, item => item.TaskId == task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("provider-unavailable:", StringComparison.Ordinal));
        Assert.Contains("provider=OpenAI", hold.Message);
        Assert.Contains($"state={state}", hold.Message);
        Assert.Contains(fix, hold.Message);
    }

    [Theory]
    [InlineData("start-dispatch", "1", "--confirm-dispatch-start")]
    [InlineData("execute-dispatch", "1", "--confirm-dispatch-start")]
    [InlineData("start-dispatches", "--confirm-batch-start", "--confirm-readiness-risk")]
    [InlineData("advance-subscription", "--confirm-subscription-advance", "--confirm-large-paid-subscription-start")]
    public async Task StartDispatch_SignedOutAfterPreparation_PersistsHoldWithoutLaunching(
        string command, string firstArgument, string secondArgument)
    {
        using var fixture = new Fixture();
        var prepared = fixture.PrepareSingleDispatch();
        Assert.Equal("codex-cli", prepared.WorkerName);
        Assert.Equal(WorkTaskStatus.Running, fixture.Task.Status);
        Assert.Null(fixture.Task.LastProcess);
        await fixture.SaveKernelAsync();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, DateTimeOffset.UtcNow);

        Assert.True(fixture.ExecuteCli(command, firstArgument, secondArgument));

        var goal = (await fixture.Evidence.LoadAsync()).GetGoal(fixture.Goal.Id);
        var task = Assert.Single(goal.Tasks);
        Assert.Equal(GoalStatus.Active, goal.Status);
        Assert.Equal(CodexDeveloper.Id, task.AssignedAgentId);
        Assert.Equal(prepared.DispatchedAt, task.LastDispatch?.DispatchedAt);
        Assert.Null(task.LastProcess);
        Assert.Null(task.LastVerification);
        var hold = Assert.Single(goal.Timeline, item => item.TaskId == task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("provider-unavailable:", StringComparison.Ordinal));
        Assert.Contains("provider=OpenAI", hold.Message);
        Assert.Contains("state=SignedOut", hold.Message);
        Assert.Contains("codex login", hold.Message);
    }

    [Fact]
    public void Conductor_ReadyBatchWithOnlyProviderRefusalDefersWithTypedReason()
    {
        var task = new TaskSpec(TaskId.New(), "Update the fixture.", AgentRole.Developer);
        var goal = new AgentOrchestratorKernel().CreateGoal("Update the fixture.", [task]);
        var plan = new ProcessBatchPlan(goal.Id, goal.Objective, goal.Status, ProcessBatchActionKind.StartDispatches,
            ReadyCount: 1, SkippedCount: 0, Items: []);
        var hold = new ReadyBlockedDiagnostic(goal.Id.Value[..8], 1, task.Id.Value, "codex-cli", "provider-unavailable",
            ["provider=OpenAI; state=SignedOut; fix=codex login"]);
        var refusal = new DispatchProcessStartRefusal(task.Id, hold.ToLine()) { ProviderHold = hold };
        var result = new SubscriptionStartResult([new(task, "prompt.md")],
            new ProcessBatchExecutionResult(plan, [], StartRefusals: [refusal]), new ParallelExecutionPlan([], []), []);

        var outcome = ConductorDriver.ClassifySubscriptionStartForConductor(result);

        Assert.Equal(DispatchStartOutcomeCategory.Deferred, outcome.Category);
        Assert.Contains("provider-unavailable", outcome.Reason);
        Assert.Contains("provider=OpenAI", outcome.Reason);
        Assert.Contains("state=SignedOut", outcome.Reason);
        Assert.Contains("codex login", outcome.Reason);
    }

    [Fact]
    public async Task Conductor_RecordedDispatchWithSignedOutProvider_HoldsWithoutLaunching()
    {
        using var fixture = new Fixture();
        using var processes = fixture.TrackProcesses();
        var prepared = fixture.PrepareSingleDispatch();
        Assert.Equal("codex-cli", prepared.WorkerName);
        await fixture.SaveKernelAsync();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now);

        var result = fixture.AdvanceConductor();

        var held = Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);
        Assert.Equal(GoalLifecycleState.Dispatched, held.State);
        Assert.Contains("provider-unavailable", held.Reason);
        Assert.Contains("provider=OpenAI", held.Reason);
        Assert.Contains("state=SignedOut", held.Reason);
        Assert.Contains("codex login", held.Reason);
        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
        Assert.Equal(prepared.DispatchedAt, fixture.Task.LastDispatch?.DispatchedAt);
        Assert.Null(fixture.Task.LastProcess);
        Assert.Contains(fixture.Goal.Timeline, item => item.TaskId == fixture.Task.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message.StartsWith("provider-unavailable:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreparedDispatch_SignedOut_PreflightsReplacementAndRecordsSubstitution()
    {
        using var fixture = new Fixture(ClaudeDeveloper);
        var prepared = fixture.PrepareSingleDispatch();
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedOut, Now.AddMinutes(-1));
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedIn, ObservedAt: Now.AddMinutes(-1)));

        fixture.SubstitutePrepared((_, candidate, _) =>
        {
            Assert.Equal(ClaudeDeveloper.Id, candidate.AssignedAgentId);
            Assert.Equal(WorkTaskStatus.Assigned, candidate.Status);
            Assert.Null(candidate.LastDispatch);
            return new(true, "claude-cli", "ready", []);
        });

        Assert.Equal(ClaudeDeveloper.Id, fixture.Task.AssignedAgentId);
        Assert.Equal(prepared, fixture.Task.LastDispatch);
        Assert.Null(fixture.Task.LastProcess);
        var substitution = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.ProviderHoldSubstituted);
        Assert.Contains("provider=OpenAI", substitution.Message);
        Assert.Contains("state=SignedOut", substitution.Message);
        Assert.Equal(0, fixture.CheckCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadyBatch_RoutedReviewerUsesEffectiveProviderForHoldOrReplacement(bool hasReplacement)
    {
        using var fixture = new Fixture(RoutedReviewer, sandboxEnabled: false,
            alternates: hasReplacement ? [CodexReviewer] : []);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, Now);
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedOut, ObservedAt: Now));
        Assert.Equal(RoutedReviewer.Id, fixture.Task.AssignedAgentId);
        Assert.Equal("claude-cli", fixture.ResolveInitialProfile());

        var result = fixture.Start();

        Assert.Equal(GoalStatus.Active, fixture.Goal.Status);
        Assert.Equal(0, fixture.CheckCalls);
        if (hasReplacement)
        {
            Assert.Empty(result.BlockedDiagnostics);
            Assert.Equal(CodexReviewer.Id, fixture.Task.AssignedAgentId);
            Assert.Equal("codex-cli", Assert.Single(result.Dispatches).Task.LastDispatch!.WorkerName);
            Assert.Single(result.Processes.Tasks);
            var substitution = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.ProviderHoldSubstituted);
            Assert.Contains("provider=Anthropic", substitution.Message);
            Assert.Contains("state=SignedOut", substitution.Message);
        }
        else
        {
            Assert.Empty(result.Dispatches);
            Assert.Empty(result.Processes.Tasks);
            Assert.Equal(WorkTaskStatus.Assigned, fixture.Task.Status);
            Assert.Null(fixture.Task.LastDispatch);
            var hold = Assert.Single(result.BlockedDiagnostics, diagnostic => diagnostic.Reason == "provider-unavailable");
            Assert.Equal(fixture.Task.Id.Value, hold.TaskId);
            var details = Assert.Single(hold.Details!);
            Assert.Contains("provider=Anthropic", details);
            Assert.Contains("state=SignedOut", details);
            Assert.Contains("claude auth login", details);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetOrCooldown_SkipsCandidateRoutedToSignedOutProvider(bool cooldown)
    {
        var primary = ProviderHoldAgentSubstitutionTests.Scenario.Agent("grok-reviewer", "xAI", "grok-cli", "grok-4.6")
            with { Role = AgentRole.Reviewer };
        using var fixture = new Fixture(primary, sandboxEnabled: false, RoutedReviewer, CodexReviewer);
        await fixture.SaveCodexAsync(ProviderConnectionResult.SignedIn, Now);
        await fixture.Evidence.SaveProviderConnectionObservationAsync("claude-cli",
            new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                ProviderConnectionResult.SignedOut, ObservedAt: Now));
        Assert.Equal(primary.Id, fixture.Task.AssignedAgentId);
        Assert.Equal("codex-cli", RoutedReviewer.Subscription!.WorkerProfileName);

        const string binding = "xai::<provider-default>";
        const string receipt = "fixture-limit";
        var sourceTask = TaskId.New();
        var blocked = cooldown
            ? new WorkerSubscriptionPreflightResult(false, "grok-cli", "blocked", [])
            {
                BlockedSubscriptionCooldown = new("xAI", sourceTask, Now.AddHours(1))
                {
                    BindingKey = binding, EvidenceReceipt = receipt, DispatchStartedAt = Now.AddMinutes(-2)
                }
            }
            : new WorkerSubscriptionPreflightResult(false, "grok-cli", "blocked", [],
                WorkerProfileDispatcher.ProviderBudgetExhaustionErrorCode)
            {
                BlockedProviderHold = new("xAI", binding, "credential", GoalId.New(), sourceTask,
                    Now.AddMinutes(-1), receipt)
            };
        List<(AgentId Agent, string Profile)> candidates = [];

        fixture.SubstituteAssigned((agent, profile) =>
        {
            if (agent.Id == primary.Id) return blocked;
            candidates.Add((agent.Id, profile));
            return new(true, profile, "ready", []);
        });

        Assert.Equal(CodexReviewer.Id, fixture.Task.AssignedAgentId);
        Assert.Equal(new[] { (RoutedReviewer.Id, "claude-cli"), (CodexReviewer.Id, "codex-cli") }, candidates);
        var substitution = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.ProviderHoldSubstituted);
        Assert.Contains($"held binding={binding}", substitution.Message);
        Assert.Contains($"receipt={receipt}", substitution.Message);
        var rejection = Assert.Single(fixture.Goal.Timeline, item => item.Kind == ProgressKind.TaskNote &&
            item.Message.Contains($"seat '{RoutedReviewer.Id.Value}'", StringComparison.Ordinal));
        Assert.Contains("provider=Anthropic", rejection.Message);
        Assert.Contains("state=SignedOut", rejection.Message);
        Assert.Equal(0, fixture.CheckCalls);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = CreateSeededDispatchRepository();
        private readonly AgentOrchestratorKernel _kernel = new(new FixedClock());
        private readonly OrchestratorWorkspace _workspace;
        private readonly IReadOnlyList<AgentDefinition> _agents;
        private readonly WorkerProfileCatalog _profiles = WorkerProfileCatalog.Default();
        private readonly WorkerSandboxOptions _sandbox;
        private readonly GoalId _goalId;
        private readonly ProviderHoldFallbackScenarioTests.PreparationWorker _worker = new();
        private readonly ProviderConnectionStatusAdapters _adapter;
        internal readonly SqliteOrchestratorStateRepository Evidence;
        internal bool CodexSignedIn { get; init; } = true;
        internal bool CodexTimesOut { get; init; }
        internal DateTimeOffset DispatchNow { get; set; } = Now;
        internal int LocateCalls { get; private set; }
        internal int CheckCalls { get; private set; }
        internal Goal Goal => _kernel.GetGoal(_goalId);
        internal TaskSpec Task => Goal.Tasks.Single();
        internal Goal? EarlierGoal { get; }

        internal Fixture(params AgentDefinition[] alternates) : this(CodexDeveloper, true, alternates) { }

        internal Fixture(bool includeEarlierCheapGoal) : this(CodexDeveloper, true, [], includeEarlierCheapGoal) { }

        internal Fixture(AgentDefinition assigned, bool sandboxEnabled, params AgentDefinition[] alternates)
            : this(assigned, sandboxEnabled, alternates, includeEarlierCheapGoal: false) { }

        private Fixture(AgentDefinition assigned, bool sandboxEnabled, AgentDefinition[] alternates, bool includeEarlierCheapGoal)
        {
            _agents = [assigned, .. alternates];
            _sandbox = new(sandboxEnabled, WorkerSandboxOptions.DefaultAccount, WorkerSandboxOptions.DefaultCredentialTarget);
            _workspace = OrchestratorWorkspace.ForDirectory(_root);
            if (includeEarlierCheapGoal)
            {
                EarlierGoal = CreateAssignedGoal(new GoalId("11111111111111111111111111111111"), ClaudeDeveloper,
                    "Update src/Cheap.cs.", "Fix a typo in src/Cheap.cs.");
                Directory.CreateDirectory(_workspace.OrchestratorDirectory);
                File.WriteAllText(GoalDrainPolicyStore.PolicyPath(_workspace), """{"maxSubscriptionStartsPerDrain":2}""");
            }
            _goalId = (includeEarlierCheapGoal
                ? CreateAssignedGoal(new GoalId("22222222222222222222222222222222"), assigned,
                    "Update src/Expensive.cs.", "Implement the change in src/Expensive.cs.")
                : CreateAssignedGoal(GoalId.New(), assigned, "Update the fixture.", "Implement the fixture change.")).Id;
            Evidence = InfrastructureTestSupport.CreateMigratedStateRepository(_workspace.SqliteStatePath);
            _adapter = ProviderConnectionAdapterTests.CreateAdapterWithDiscovery(_root, request =>
            {
                CheckCalls++;
                Assert.Equal("codex.exe", Path.GetFileName(request.FileName));
                Assert.Equal(new[] { "login", "status" }, request.Arguments);
                if (CodexTimesOut)
                    return new WorkerProcessRunResult(124, "", "", TimedOut: true);

                return CodexSignedIn
                    ? new WorkerProcessRunResult(0, "Logged in using ChatGPT", "")
                    : new WorkerProcessRunResult(1, "Not logged in", "");
            }, _ =>
            {
                LocateCalls++;
                return true;
            }, new FixedTimeProvider());
        }

        private Goal CreateAssignedGoal(GoalId id, AgentDefinition assigned, string objective, string description)
        {
            var goal = InfrastructureTestSupport.MarkGoalRefined(_kernel, _kernel.CreateGoal(id, objective,
                [new TaskSpec(TaskId.New(), description, assigned.Role)]));
            _kernel.ActivateGoal(goal.Id, [assigned]);
            GoalWorktrees.Ensure(_root, goal.Id);
            return goal;
        }

        internal Task SaveCodexAsync(ProviderConnectionResult state, DateTimeOffset at) =>
            Evidence.SaveProviderConnectionObservationAsync("codex-cli",
                new(ProviderConnectionContext.Host, ProviderConnectionSource.CodexLoginStatus, state, ObservedAt: at));

        internal Task SaveKernelAsync() => Evidence.SaveAsync(_kernel);

        internal TaskSpec AddAssignedTask(AgentDefinition assigned, string description) =>
            _kernel.AddTask(_goalId, assigned.Role, description, [assigned]);

        internal void SetBehavioralContract(string contract) =>
            _kernel.SetGoalRefinedSpec(_goalId, Goal.RefinedSpec! with { BehavioralContract = contract });

        internal async Task<IReadOnlyList<AgentDefinition>> ComposeClaudeOnlyRosterAsync()
        {
            Assert.False(File.Exists(_workspace.AgentCatalogPath));
            var adapters = ProviderConnectionAdapterTests.CreateAdapterWithDiscovery(_root, request =>
            {
                var executable = Path.GetFileName(request.FileName);
                if (executable == "codex.exe")
                {
                    Assert.Equal(new[] { "login", "status" }, request.Arguments);
                    return new WorkerProcessRunResult(1, "Not logged in", "");
                }

                Assert.Equal("claude.exe", executable);
                Assert.Equal(new[] { "auth", "status", "--json" }, request.Arguments);
                return new WorkerProcessRunResult(0, """{"loggedIn":true,"authMethod":"claude.ai"}""", "");
            }, _ => true, new FixedTimeProvider());
            var discovery = await FirstRunAgentRoster.EnsureAsync(_workspace.AgentCatalogPath, true, _profiles, adapters, null);
            await Assert.IsType<FirstRunAgentRoster.Discovery>(discovery).SaveObservationsAsync(Evidence);
            Assert.True(File.Exists(_workspace.AgentCatalogPath));
            return AgentCatalogStore.Load(_workspace.AgentCatalogPath).Agents;
        }

        internal async Task<IReadOnlyList<AgentDefinition>> SaveWithUnavailableOmittedCodexAsync(bool claudeSignedIn = false)
        {
            Assert.Equal(CodexDeveloper.Id, Task.AssignedAgentId);
            await SaveKernelAsync();
            var roster = await ComposeClaudeOnlyRosterAsync();
            Assert.DoesNotContain(roster, agent => agent.Id == CodexDeveloper.Id);
            Assert.Contains(roster, agent => agent.Id == ClaudeDeveloper.Id);
            var observedAt = DateTimeOffset.UtcNow;
            await SaveCodexAsync(ProviderConnectionResult.SignedOut, observedAt);
            await Evidence.SaveProviderConnectionObservationAsync("claude-cli",
                new(ProviderConnectionContext.Host, ProviderConnectionSource.ClaudeAuthStatus,
                    claudeSignedIn ? ProviderConnectionResult.SignedIn : ProviderConnectionResult.SignedOut, ObservedAt: observedAt));
            return roster;
        }

        internal async Task AssertPersistedOmittedSeatHoldAsync(TaskDispatchRecord? prepared = null)
        {
            var goal = (await Evidence.LoadAsync()).GetGoal(_goalId);
            var task = Assert.Single(goal.Tasks);
            Assert.Equal(GoalStatus.Active, goal.Status);
            Assert.Equal(CodexDeveloper.Id, task.AssignedAgentId);
            Assert.Equal(prepared is null ? WorkTaskStatus.Assigned : WorkTaskStatus.Running, task.Status);
            Assert.Equal(prepared?.DispatchedAt, task.LastDispatch?.DispatchedAt);
            Assert.Null(task.LastProcess);
            Assert.Null(task.LastVerification);
            var entry = Assert.Single(goal.Timeline,
                item => item.TaskId == task.Id && item.ProviderUnavailableHold is not null);
            var hold = Assert.IsType<ProviderUnavailableHoldReceipt>(entry.ProviderUnavailableHold);
            Assert.Equal(CodexDeveloper.Id, hold.AssignedAgentId);
            Assert.Equal("OpenAI", hold.Provider);
            Assert.Equal("codex-cli", hold.ProfileName);
            Assert.Equal(ProviderConnectionResult.SignedOut, hold.State);
            Assert.Contains("codex login", hold.Fix);
        }

        internal string ResolveInitialProfile() => WorkerProfileDispatcher.ResolveSubscriptionProfileName(_agents[0], Goal,
            Task, _profiles, _sandbox, DispatcherProviderProbeFakes.ProviderCommandsPresent);

        internal void SubstituteAssigned(Func<AgentDefinition, string, WorkerSubscriptionPreflightResult> preflight)
        {
            string ResolveProfile(Goal goal, TaskSpec task, AgentDefinition agent) =>
                WorkerProfileDispatcher.ResolveSubscriptionProfileName(agent, goal, task, _profiles, _sandbox,
                    DispatcherProviderProbeFakes.ProviderCommandsPresent);

            var availability = new ProviderAvailabilityResolver(Evidence, _adapter, _profiles, () => Now);
            new ProviderHoldAgentSubstitution(_kernel, _agents, (goal, task, _) =>
            {
                var agent = _agents.Single(agent => agent.Id == task.AssignedAgentId);
                return preflight(agent, ResolveProfile(goal, task, agent));
            }, () => Now, availability, ResolveProfile).ApplyBatch(Goal, [Task.Id]);
        }

        internal TestOwnedDispatchProcesses TrackProcesses() => new(_kernel, Goal);

        internal ConductorAdvanceResult AdvanceConductor() =>
            new ConductorDriver(_kernel, _workspace, new ConductorDriverTests.FakeAcceptanceVerifier(),
                _agents, _profiles, utcNow: () => Now).AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive);

        internal TaskDispatchRecord PrepareSingleDispatch() => new GoalDispatchOperations().ProfileDispatchTask(
            _kernel, _workspace, Goal, Task, _profiles.GetRequired("codex-cli"), _agents,
            subscriptionProfiles: _profiles).Task.LastDispatch!;

        internal WorkerProfileDispatchResult RefreshPreparedDispatch(IReadOnlyList<AgentDefinition>? agents = null) =>
            new GoalDispatchOperations().RefreshPreparedDispatchBeforeStart(
                _kernel, _workspace, Goal, Task, agents ?? _agents, _profiles,
                providerAvailability: new ProviderAvailabilityResolver(Evidence, _adapter, _profiles, () => DispatchNow));

        internal void SubstitutePrepared(Func<Goal, TaskSpec, IEnumerable<Goal>, WorkerSubscriptionPreflightResult> preflight)
        {
            var availability = new ProviderAvailabilityResolver(Evidence, _adapter, _profiles, () => Now);
            var unavailable = Assert.IsType<ProviderUnavailableHold>(availability.GetUnavailable(CodexDeveloper, "codex-cli"));
            new ProviderHoldAgentSubstitution(_kernel, _agents, preflight, () => Now, availability)
                .ApplyPreparedUnavailable(Goal, Task.Id, unavailable);
        }

        internal bool ExecuteCli(params string[] parts) => ExecuteCliWithRoster(_agents, parts);

        internal bool ExecuteCliWithRoster(IReadOnlyList<AgentDefinition> roster, params string[] parts)
        {
            var agents = roster;
            var profiles = _profiles;
            Goal? goal = Goal;
            return CliPersistentStateRunner.ExecuteCommand(parts,
                Evidence, _workspace, ref agents, new InMemoryModelProviderRegistry([]), ref profiles, ref goal);
        }

        internal TaskSpec? CaptureConfirmedSubscriptionDispatch(params string[] parts) =>
            CaptureConfirmedSubscriptionDispatchWithRoster(_agents, parts);

        internal TaskSpec? CaptureConfirmedSubscriptionDispatchWithRoster(IReadOnlyList<AgentDefinition> roster, params string[] parts)
        {
            var context = new CliExecutionContext(_kernel, _workspace, new InMemoryModelProviderRegistry([]),
                roster, _profiles, Goal);
            TaskSpec? launched = null;
            Assert.True(CliSubscriptionDispatchCommand.Execute(parts, context, Task, (_, task) => launched = task));
            return launched;
        }

        internal SubscriptionStartResult Start(AgentOrchestratorKernel? state = null,
            IReadOnlyList<AgentDefinition>? roster = null, bool admitProviderBudgetProbe = false,
            GoalDrainPolicy? drainPolicy = null, bool? paidPromptCostConfirmed = null,
            IReadOnlySet<string>? providersStartedInCrossGoalBatch = null)
        {
            state ??= _kernel;
            var availability = new ProviderAvailabilityResolver(Evidence, _adapter, _profiles, () => DispatchNow);
            return new GoalDispatchOperations().StartSubscriptionReadyTasks(
                state, _workspace, state.GetGoal(_goalId), roster ?? _agents, _profiles,
                checkpointBeforeWorkerStart: (kernel, _, _, _) => Evidence.SaveAsync(kernel).GetAwaiter().GetResult(),
                runner: new BackgroundDispatchRunner(disableProcessStart: false, startProcess: _worker.Start,
                    launchGate: new ProviderHoldDispatchLaunchGate(() => availability)),
                sandboxOptions: _sandbox,
                commandExists: DispatcherProviderProbeFakes.ProviderCommandsPresent,
                claudeAuthProbe: DispatcherProviderProbeFakes.SignedInClaudeCli, utcNow: () => DispatchNow,
                admitProviderBudgetProbe: admitProviderBudgetProbe,
                providerAvailability: availability,
                drainPolicy: drainPolicy, paidPromptCostConfirmed: paidPromptCostConfirmed,
                providersStartedInCrossGoalBatch: providersStartedInCrossGoalBatch);
        }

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
