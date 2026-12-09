using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class WorkerDispatchSpecClarificationTests : WorkerDispatchTestSupport
{
    [Xunit.Fact]
    public async Task IndependentForksInOneResponseRaiseOneClarificationRound()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider("""
            ```json
            {
              "behavioralContract": "All independently identifiable choices are clarified together.",
              "acceptanceCriteria": ["All independent forks are surfaced."],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [
                {"kind":"security","topicKey":"no-op-revision","refinerConfidence":"low","blastRadius":"high","question":"What happens for an identical revision?","choice":"","rationale":"Operator decision required."},
                {"kind":"security","topicKey":"per-round-run-cap","refinerConfidence":"low","blastRadius":"high","question":"How many runs may one round request?","choice":"","rationale":"Operator decision required."},
                {"kind":"security","topicKey":"duplicate-request-dedup","refinerConfidence":"low","blastRadius":"high","question":"How are duplicate requests deduplicated?","choice":"","rationale":"Operator decision required."}
              ]
            }
            ```
            """);
        var service = CreateRefinementService(workspace, store, provider);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Clarify every independently identifiable fork.");

        var result = await service.RefineAsync(kernel, goal.Id);

        Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Assert.Equal(3, result.Spec.OpenQuestions.Count);
        Assert.Equal(3, (await store.ListAsync(goal.Id.Value)).Count);
        Assert.Equal(1, kernel.GetGoal(goal.Id).ClarificationRoundCount);
        Assert.Contains("enumerate every material fork", provider.Requests.Single().Messages.Single().Content);
    }

    [Xunit.Fact]
    public async Task AnswerDependentForkCanRaiseASecondClarificationRound()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider(
            AskJson("revision-semantics", "security", "Do briefs supersede or replace?"),
            AskJson("artifact-disposition", "security", "Where do superseded artifacts go?"));
        var service = CreateRefinementService(workspace, store, provider);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Define brief revision behavior.");

        var first = await service.RefineAsync(kernel, goal.Id);
        var firstItem = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.True(await service.TryResolveOpenClarificationAsync(
            kernel,
            firstItem.CorrelationKey!,
            "Briefs supersede earlier briefs."));

        var second = await service.RefineAsync(kernel, goal.Id);

        Assert.Equal(RefinementOutcome.AwaitingClarification, first.Outcome);
        Assert.Equal(RefinementOutcome.AwaitingClarification, second.Outcome);
        Assert.Contains(second.Spec.OpenQuestions, question => question.TopicKey == "artifact-disposition");
        Assert.Equal(2, (await store.ListAsync(goal.Id.Value)).Count);
        Assert.Equal(2, kernel.GetGoal(goal.Id).ClarificationRoundCount);
        Assert.Contains("Briefs supersede earlier briefs.", provider.Requests[1].Messages.Single().Content);
        Assert.Contains("could the question have been asked before that answer existed", provider.Requests[1].Messages.Single().Content);
        Assert.Contains("must still be returned now rather than suppressed", provider.Requests[1].Messages.Single().Content);
    }

    [Xunit.Fact(DisplayName = "SpecRefiner_answered_clarification_is_resolved_input_and_not_reasked")]
    public async Task SpecRefinerAnsweredClarificationIsResolvedInputAndNotReasked()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider(
            AskJson("api-version", "security", "Which API version should dispatch use?"),
            AskJson("api-version", "security", "Which API version should dispatch use?"));
        var service = CreateRefinementService(workspace, store, provider);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Clarify API version.");

        var first = await service.RefineAsync(kernel, goal.Id);
        var item = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.Equal(RefinementOutcome.AwaitingClarification, first.Outcome);

        Assert.True(await service.TryResolveOpenClarificationAsync(kernel, item.CorrelationKey!, "REST v2"));
        var second = await service.RefineAsync(kernel, goal.Id);

        Assert.Equal(RefinementOutcome.AutoRefined, second.Outcome);
        Assert.False(second.Spec.HasOpenQuestions);
        Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.Contains(second.Spec.Decisions, decision => decision.Choice == "REST v2");
        Assert.Contains("Already resolved clarification topics", provider.Requests[1].Messages.Single().Content);
    }

    [Xunit.Fact(DisplayName = "SpecRefiner_dismissed_clarification_is_resolved_input_and_not_reasked")]
    public async Task SpecRefinerDismissedClarificationIsResolvedInputAndNotReasked()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider(
            AskJson("recovery-action-form", "security", "What recovery command should be shown?"),
            AskJson("recovery-action-form", "security", "What recovery command should be shown?"));
        var service = CreateRefinementService(workspace, store, provider);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Clarify recovery command.");

        await service.RefineAsync(kernel, goal.Id);
        var item = Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.True(await store.TryResolveAsync(item.CorrelationKey!, "dismissed by operator"));

        var second = await service.RefineAsync(kernel, goal.Id);

        Assert.Equal(RefinementOutcome.AutoRefined, second.Outcome);
        Assert.False(second.Spec.HasOpenQuestions);
        Assert.Single(await store.ListAsync(goal.Id.Value));
        Assert.Contains(second.Spec.Decisions, decision => decision.Choice == "dismissed by operator");
    }

    [Xunit.Fact(DisplayName = "SpecRefiner_dedupes_semantically_equivalent_open_questions_by_normalized_hash")]
    public async Task SpecRefinerDedupesSemanticallyEquivalentOpenQuestionsByNormalizedHash()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider(
            AskJson("retroactive-scope", "security", "Should this apply retroactively?"),
            AskJson("backfill-scope", "security", "Should this apply retroactively"));
        var service = CreateRefinementService(workspace, store, provider);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Clarify retroactive behavior.");

        var first = await service.RefineAsync(kernel, goal.Id);
        var firstQuestion = Assert.Single(first.Spec.OpenQuestions);
        var second = await service.RefineAsync(kernel, goal.Id);

        Assert.Equal(RefinementOutcome.AwaitingClarification, second.Outcome);
        var carriedQuestion = Assert.Single(second.Spec.OpenQuestions);
        Assert.Equal(firstQuestion.Id, carriedQuestion.Id);
        Assert.Single(await store.ListAsync(goal.Id.Value));
    }

    [Xunit.Fact(DisplayName = "Dispatch_gate_passes_when_all_clarifications_resolved_without_starting_paid_worker")]
    public async Task DispatchGatePassesWhenAllClarificationsResolvedWithoutStartingPaidWorker()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, RefinerCatalog());
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var provider = new QueueRefinerProvider();
        var providers = new InMemoryModelProviderRegistry([provider]);
        var kernel = new AgentOrchestratorKernel();
        var taskSpec = new TaskSpec(TaskId.New(), "Implement after clarified spec.", AgentRole.Developer);
        var goal = kernel.CreateGoal("Dispatch after clarification.", [taskSpec]);
        var agent = SubscriptionDeveloperAgent();
        kernel.ActivateGoal(goal.Id, [agent]);
        var task = goal.Tasks.Single();
        var questionId = $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:api-version";
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Resolved contract.",
            ["Dispatch proceeds after clarification resolution."],
            VerificationClass.TestVerifiable,
            [],
            [new RefinedSpecOpenQuestion(
                questionId,
                "Which API version should dispatch use?",
                "external-contract",
                "Open",
                TopicKey: "api-version",
                NormalizedQuestionKey: GoalRefinementService.BuildNormalizedQuestionKey("external-contract", "Which API version should dispatch use?"))]));
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Spec clarification needed: Which API version should dispatch use?",
            "Question: Which API version should dispatch use?\nFork kind: external-contract",
            questionId);
        Assert.True(await store.TryResolveAsync(questionId, "REST v2"));
        await repository.SaveAsync(kernel);

        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
            new GoalRefinementWorkLaunchResult(false, null, "test-launch-suppressed");
        try
        {
            var pending = Assert.Throws<InvalidOperationException>(() =>
                new GoalDispatchOperations().ProfileDispatchTask(
                    kernel,
                    workspace,
                    kernel.GetGoal(goal.Id),
                    task,
                    new WorkerProfile("test-profile", "echo {promptPath}"),
                    [agent],
                    providers));
            Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            Assert.Empty(provider.Requests);
            Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));

            var synchronized = await GoalRefinementWorkCoordinator.ProcessAsync(
                repository,
                workspace,
                providers,
                WorkerProfileCatalog.Default(),
                goal.Id);
            Assert.True(synchronized.Attached);
            Assert.Empty(provider.Requests);
            Assert.Empty(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));

            kernel = await repository.LoadAsync();
            goal = kernel.GetGoal(goal.Id);
            task = goal.Tasks.Single();
            var result = new GoalDispatchOperations().ProfileDispatchTask(
                kernel,
                workspace,
                goal,
                task,
                new WorkerProfile("test-profile", "echo {promptPath}"),
                [agent],
                providers);

            Assert.NotNull(result.PromptPath);
            Assert.Null(task.LastProcess);
            Assert.NotNull(task.LastDispatch);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Fact(DisplayName = "Dispatch_gate_surfaces_stale_clarification_recovery_action")]
    public async Task DispatchGateSurfacesStaleClarificationRecoveryAction()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Recover stale clarification.");
        var key = $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:api-version";
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Spec clarification needed: Which API version?",
            "Question: Which API version?\nFork kind: external-contract",
            key);
        Assert.True(await store.TryResolveAsync(key, "REST v2"));
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Spec clarification needed: Which API version?",
            "Question: Which API version?\nFork kind: external-contract",
            key);
        var events = new RecordingLifecycleEvents();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            GoalRefinementGate.ThrowIfAwaitingClarification(workspace, goal, events));

        Assert.Contains("Stale spec clarification detected", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"attention dismiss {goal.Id.Value[..8]}", ex.Message, StringComparison.Ordinal);
        var stale = Assert.Single(events.StaleClarifications);
        Assert.Equal("api-version", Assert.Single(stale.Keys));
    }

    [Xunit.Fact(DisplayName = "acceptance-retry_does_not_emit_worker_dispatch_or_start_paid_work")]
    public void AcceptanceRetryDoesNotEmitWorkerDispatchOrStartPaidWork()
    {
        var root = CreateSeededDispatchRepository();
        try
        {
            var events = new RecordingLifecycleEvents();
            var kernel = new AgentOrchestratorKernel();
            kernel.SetEventWriter(events);
            var task = new TaskSpec(TaskId.New(), "Implement verified work", AgentRole.Developer);
            var goal = kernel.CreateGoal("Re-gate without worker dispatch", [task]);
            kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
            kernel.RecordTaskVerification(
                goal.Id,
                task.Id,
                ManualVerificationRecorder.Create(true, "Verified before acceptance.", root, DateTimeOffset.UtcNow));
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "Run acceptance."));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(
                goal.Id,
                ["environment-only gate failure"],
                "Acceptance environment failed.",
                mainHeadSha: ReadGit(root, ["rev-parse", "HEAD"])));

            var workspace = OrchestratorWorkspace.ForDirectory(root);
            OperatorInbox.RecordLandingEscalation(
                workspace,
                goal,
                "Acceptance environment failed.",
                "conductor:acceptance");
            var context = new CliExecutionContext(
                kernel,
                workspace,
                new InMemoryModelProviderRegistry([]),
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                goal)
            {
                EventWriter = events
            };

            CliCommandHandlers.Execute(
                ["acceptance-retry", goal.Id.Value[..8], "environment repaired", "--confirm-acceptance-retry"],
                context);

            Assert.Equal(0, events.DispatchCount);
            Assert.Null(task.LastDispatch);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            Assert.Equal(GoalStatus.Verified, goal.Status);
        }
        finally
        {
            _ = GoalWorktrees.DeleteDirectoryWithRetry(root);
        }
    }

    private static GoalRefinementService CreateRefinementService(
        OrchestratorWorkspace workspace,
        ICollaborationItemStore store,
        IModelProvider provider) =>
        new(
            new InMemoryModelProviderRegistry([provider]),
            RefinerCatalog(),
            store,
            new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath));

    private static ModelFunctionCatalog RefinerCatalog() =>
        new([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]);

    private static string AskJson(string topicKey, string kind, string question) => $$"""
        ```json
        {
          "behavioralContract": "Clarified behavior.",
          "acceptanceCriteria": ["Clarification state is deterministic."],
          "verificationClass": "TestVerifiable",
          "decisions": [],
          "forks": [{"kind": "{{kind}}", "topicKey": "{{topicKey}}", "refinerConfidence": "low", "blastRadius": "high", "question": "{{question}}", "choice": "", "rationale": "Operator decision required."}]
        }
        ```
        """;

    private sealed class QueueRefinerProvider(params string[] responses) : IModelProvider
    {
        private readonly Queue<string> _responses = new(responses);

        public string ProviderName => "fake-refiner";
        public List<ModelRequest> Requests { get; } = [];

        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new ModelResponse(_responses.Dequeue(), new ModelUsage(1, 1), "stop"));
        }
    }

    private sealed class RecordingLifecycleEvents : IGoalLifecycleEventWriter
    {
        public List<(GoalId GoalId, IReadOnlyList<string> Keys, string Command)> StaleClarifications { get; } = [];
        public int DispatchCount { get; private set; }

        public void AppendTimelineEvent(ProgressEvent progressEvent) { }
        public void AppendGoalCreated(GoalId goalId, string objective) { }
        public void AppendClarificationNeeded(GoalId goalId, string clarificationId) { }
        public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> staleTopicKeys, string recoveryCommand) =>
            StaleClarifications.Add((goalId, staleTopicKeys, recoveryCommand));
        public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) => DispatchCount++;
        public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) { }
        public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures) { }
        public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt, string reason, string capturedAcceptanceCriteriaHash) { }
        public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) { }
        public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) { }
        public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha) { }
        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) { }
        public void AppendCleanedUp(GoalId goalId) { }
        public void AppendProgressiveReviewGlanceReceipt(
            GoalId goalId,
            TaskId taskId,
            string trigger,
            string inputsHash,
            string verdict,
            string note,
            int inputTokens,
            int outputTokens,
            int totalTokens,
            TimeSpan wallTime,
            string? model,
            string? profile) { }
        public void AppendProgressiveReviewGlanceSummary(
            GoalId goalId,
            int totalGlances,
            int onTrack,
            int concern,
            int fundamentalMisdirection,
            int invalid,
            int totalTokens) { }
    }
}
