using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

public sealed class GoalRefinementTests
{
    [Xunit.Fact]
    public async Task FailedRefinementReviseResetsAndNextRunReadsRevisedBrief()
    {
        const string originalCriterion = "Original criterion. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        const string revisedCriterion = "Revised criterion. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                new ModelProfile("revision-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Original brief\n\n## Acceptance criteria\n\n1. " + originalCriterion);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.SaveAsync(kernel);
        GoalRefinementWorkCoordinator.TryEnsurePendingOutbox(workspace, goal.Id);
        var badProvider = new CountingResponseModelProvider("revision-refiner", """
            {"behavioralContract":"Contract","acceptanceCriteria":[{"text":"Unmatched model criterion","phase":"PreLanding"}],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
            """);

        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() =>
            GoalRefinementWorkCoordinator.ProcessAsync(repository, workspace,
                new InMemoryModelProviderRegistry([badProvider]), WorkerProfileCatalog.Default(), goal.Id));
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_FAILED", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("phase=provider-refinement", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains(CriterionEvidenceLifecycle.AtomicDeclarationRequired, failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("Offending criterion: 'Unmatched model criterion'", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("failed rule: criterion count.", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.EndsWith(Environment.NewLine + "Next step: recover <goal> <note>", failure.Message, StringComparison.Ordinal);
        var failedState = await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id));
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, failedState!.Status);
        Xunit.Assert.Equal(failure.Message.Replace(Environment.NewLine, new string(' ', Environment.NewLine.Length),
            StringComparison.Ordinal), failedState.Detail);
        kernel = await repository.LoadAsync();
        goal = kernel.GetGoal(goal.Id);
        Xunit.Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(workspace, goal));

        // A failed rerun can also leave a previously attached spec available for reuse.
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Old contract", [originalCriterion],
            VerificationClass.TestVerifiable, [], [])
        {
            AcceptanceGateOwnedAcceptanceCriteria = [originalCriterion],
            CriterionEvidenceDeclarations = [new(originalCriterion)]
        });
        await repository.SaveAsync(kernel);
        kernel = await repository.LoadAsync();
        goal = kernel.GetGoal(goal.Id);
        Xunit.Assert.Equal(originalCriterion, Xunit.Assert.Single(goal.RefinedSpec!.CriterionEvidenceDeclarations).Criterion);
        Xunit.Assert.Single(goal.CriterionEvidenceObligations);
        var store = SpecRefinementLaunchAttemptStore.ForWorkspace(workspace);
        store.Save(goal.Id, new SpecRefinementLaunchAttempt(DateTimeOffset.UtcNow, 3, DateTimeOffset.UtcNow,
            GoalRefinementWorkCoordinator.MessageId(goal.Id), workspace.SqliteStatePath));
        const string revisedBrief = "Revised brief\n\n## Acceptance criteria\n\n1. " + revisedCriterion;
        kernel.ReviseGoalBrief(goal.Id, revisedBrief,
            discardFailedRefinement: SpecRefinementFailureResetEvaluation.Evaluate(workspace, goal));
        GoalRefinementWorkCoordinator.ResetAfterBriefRevision(kernel, workspace, goal.Id);
        await repository.SaveAsync(kernel);

        var resetGoal = (await repository.LoadAsync()).GetGoal(goal.Id);
        Xunit.Assert.Null(resetGoal.RefinedSpec);
        Xunit.Assert.Empty(resetGoal.RefinedSpecVersions);
        Xunit.Assert.Empty(resetGoal.CriterionEvidenceObligations);
        Xunit.Assert.Null(store.Get(goal.Id));
        Xunit.Assert.True(GoalRefinementWorkCoordinator.HasPendingWork(resetGoal));
        var goodProvider = new CountingResponseModelProvider("revision-refiner", $$"""
            {"behavioralContract":"New contract","acceptanceCriteria":[{"text":"{{revisedCriterion}}","phase":"PreLanding","declared_index":1}],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
            """);
        var processed = await GoalRefinementWorkCoordinator.ProcessAsync(repository, workspace,
            new InMemoryModelProviderRegistry([goodProvider]), WorkerProfileCatalog.Default(), goal.Id);

        Xunit.Assert.True(processed.Claimed);
        Xunit.Assert.True(processed.Attached);
        Xunit.Assert.Equal(1, goodProvider.InvocationCount);
        Xunit.Assert.Contains(goodProvider.LastRequest!.Messages,
            message => message.Content.Contains(revisedBrief, StringComparison.Ordinal));
        var refined = (await repository.LoadAsync()).GetGoal(goal.Id);
        Xunit.Assert.Equal([revisedCriterion], refined.RefinedSpec!.AcceptanceCriteria);
        Xunit.Assert.Equal(revisedCriterion, Xunit.Assert.Single(refined.RefinedSpec.CriterionEvidenceDeclarations).Criterion);
        Xunit.Assert.False(SpecRefinementFailureResetEvaluation.Evaluate(workspace, refined));
        Xunit.Assert.Contains(refined.Timeline, entry => entry.Message == GoalRefinementWorkCoordinator.PendingPolicyReceipt);
    }

    [Xunit.Fact]
    public async Task ReviseWithoutRefinementFailureKeepsStoredSpecAndDeclarations()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Original brief\n\n## Acceptance criteria\n\n1. Stable criterion.");
        var spec = new RefinedSpec("Stable contract", ["Stable criterion."], VerificationClass.TestVerifiable, [], [])
        {
            CriterionEvidenceDeclarations = [new("Stable criterion.")],
            AcceptanceGateOwnedAcceptanceCriteria = ["Stable criterion."]
        };
        kernel.SetGoalRefinedSpec(goal.Id, spec);
        await repository.SaveAsync(kernel);
        var reset = SpecRefinementFailureResetEvaluation.Evaluate(workspace, goal);
        Xunit.Assert.False(reset);

        kernel.ReviseGoalBrief(goal.Id, "Revised prose\n\n## Acceptance criteria\n\n1. Stable criterion.",
            discardFailedRefinement: reset);

        Xunit.Assert.Same(spec, goal.RefinedSpec);
        Xunit.Assert.Same(spec.CriterionEvidenceDeclarations, goal.RefinedSpec!.CriterionEvidenceDeclarations);
        Xunit.Assert.Single(goal.RefinedSpecVersions);
        await repository.SaveAsync(kernel);
        var restored = (await repository.LoadAsync()).GetGoal(goal.Id);
        Xunit.Assert.Equal(spec.CriterionEvidenceDeclarations, restored.RefinedSpec!.CriterionEvidenceDeclarations);
        Xunit.Assert.Single(restored.CriterionEvidenceObligations);
    }

    // --- Binding selection and configuration failures ---

    [Xunit.Fact]
    public async Task DeclaredOperatorOwnershipMarkerSeedsRefinedSpecOwnership()
    {
        const string criterion =
            "The operator records the deployed measurement. REAL-WORLD-DEPENDENT, operator-owned.";
        var objective = $"""
            Record the deployed measurement.

            ## Acceptance criteria

            1. {criterion}
            """;
        var response = $$"""
            {
              "behavioralContract": "Record the deployed measurement.",
              "acceptanceCriteria": [{{System.Text.Json.JsonSerializer.Serialize(criterion)}}],
              "verificationClass": "RealWorldDependent",
              "decisions": [],
              "forks": []
            }
            """;
        var (service, kernel, goalId, _) = BuildScenario(responseJson: response, objective: objective);

        await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(
            [criterion],
            kernel.GetGoal(goalId).RefinedSpec!.OperatorOwnedAcceptanceCriteria);
    }

    [Xunit.Fact]
    public async Task IncidentalOperatorMentionDoesNotSeedOperatorOwnership()
    {
        const string criterion =
            "The operator-visible hold reason reports the pending entry age. Developer owns; Acceptance executes. TEST-VERIFIABLE.";
        var objective = $"""
            Report the pending entry age.

            ## Acceptance criteria

            1. {criterion}
            """;
        var response = $$"""
            {
              "behavioralContract": "Report the pending entry age.",
              "acceptanceCriteria": [{{System.Text.Json.JsonSerializer.Serialize(criterion)}}],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            """;
        var (service, kernel, goalId, _) = BuildScenario(responseJson: response, objective: objective);

        await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Empty(kernel.GetGoal(goalId).RefinedSpec!.OperatorOwnedAcceptanceCriteria);
    }

    [Xunit.Fact]
    public void SpecRefinerPromptRequiresOneToOneDeclaredCriterionMapping()
    {
        var prompt = SpecRefinerPlanner.BuildPrompt("Refine these criteria.");

        Xunit.Assert.Contains(
            "Never split one numbered objective criterion into multiple refined entries, and never merge multiple numbered objective criteria into one refined entry.",
            prompt,
            StringComparison.Ordinal);
        Xunit.Assert.Contains("\"declared_index\": integer", prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains("1-based declared_index", prompt, StringComparison.Ordinal);
    }

    // Parallel-safe: builds prompt text without shared resources.
    [Xunit.Fact]
    public void BuildPrompt_ArbitraryObjective_KeepsEvidenceRoutingSelfContained()
    {
        const string objective = "Add a retry budget to the import job.";

        var prompt = SpecRefinerPlanner.BuildPrompt(objective);

        Xunit.Assert.Contains(objective, prompt, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("docs/", prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains(
            "Use evidence_owner \"acceptance-gate\" when evidence is a test execution or gate receipt that no worker may run.",
            prompt, StringComparison.Ordinal);
        Xunit.Assert.Contains(
            "Use \"operator\" when evidence needs a real host, a human, or post-landing observation.",
            prompt, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task GoalRefinementServiceKeepsBf434fdbCriterionFiveAsOneRefinedEntry()
    {
        const string criterion = "Reviewer evidence that no other shipped caller depends on the automatic DeveloperReviewer result: cite each read of PipelineDecision.Pipeline in src (the planner file has reads around lines 502, 536 and 553) and state whether it is display-only or behavioural.";
        var objective = $"""
            Preserve the historical acceptance criterion.

            ## Acceptance criteria

            1. {criterion}
            """;
        var response = """
            ```json
            {
              "behavioralContract": "Preserve evidence classification.",
              "acceptanceCriteria": [
                "Reviewer evidence that no other shipped caller depends on the automatic DeveloperReviewer result: cite each read of PipelineDecision.Pipeline in src (the planner file has reads around lines 502, 536 and 553)",
                "and state whether it is display-only or behavioural."
              ],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            ```
            """;
        var (service, kernel, goalId, _) = BuildScenario(responseJson: response, objective: objective);

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal([criterion], result.Spec.AcceptanceCriteria);
        Xunit.Assert.Equal([criterion], kernel.GetGoal(goalId).RefinedSpec!.AcceptanceCriteria);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_throws_when_no_refiner_binding")]
    public async Task ThrowsWhenNoRefinerBinding()
    {
        var (service, kernel, goalId, _) = BuildScenario(
            ModelFunctionCatalog.Empty,
            responseJson: "{}");

        var ex = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RefineAsync(kernel, goalId));

        Xunit.Assert.Contains(ModelFunctionPurposes.SpecRefiner, ex.Message);
        Xunit.Assert.Contains("<none>", ex.Message);
    }

    [Xunit.Fact]
    public async Task SpecConsumerMissingWorkRepairsDurablyWithoutProviderInvocation()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new ThrowIfInvokedModelProvider("throwing-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("throwing-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Repair missing durable refinement work without calling a provider");
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
            new GoalRefinementWorkLaunchResult(false, null, "test-launch-suppressed");

        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal));

            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            var repeated = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal));
            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", repeated.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(0, provider.InvocationCount);
            var message = Xunit.Assert.Single(
                await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
            Xunit.Assert.Equal(GoalRefinementWorkCoordinator.MessageId(goal.Id), message.Id);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task SpecConsumerRepairsSurviveAmbientWriteSession(bool answeredClarificationRepair)
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new ThrowIfInvokedModelProvider("throwing-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(answeredClarificationRepair
            ? "Apply a resolved clarification through durable refinement work"
            : "Create missing durable refinement work");

        if (answeredClarificationRepair)
        {
            var correlationKey = $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:api-version";
            kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
                "Integrate the selected API version.",
                ["The API version is explicit."],
                VerificationClass.TestVerifiable,
                [],
                [new RefinedSpecOpenQuestion(
                    correlationKey,
                    "Which API version should be used?",
                    "external-contract",
                    "Open")]));
            var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
            var item = await store.RaiseAsync(
                CollaborationItemType.Clarification,
                goal.Id.Value,
                "api version",
                "Question: Which API version should be used?",
                correlationKey);
            Xunit.Assert.True(await store.TryResolveAsync(item.CorrelationKey!, "Use v2."));
        }

        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        var launchCount = 0;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, launchedGoalId) =>
        {
            Xunit.Assert.Equal(goal.Id, launchedGoalId);
            Xunit.Assert.Equal(
                1,
                ReadCommittedOutboxCount(
                    workspace.SqliteStatePath,
                    GoalRefinementWorkCoordinator.MessageId(goal.Id)));
            launchCount++;
            return new GoalRefinementWorkLaunchResult(false, null, "test-launch-suppressed");
        };

        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Task<bool> ConsumeInsideAmbientWriteSession() => answeredClarificationRepair
                    ? repository.TransactWithOutboxAsync(
                        (stored, _) =>
                        {
                            var storedGoal = stored.GetGoal(goal.Id);
                            GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                                stored,
                                workspace,
                                providers,
                                storedGoal);
                            return Task.FromResult((
                                true,
                                true,
                                (IReadOnlyList<OrchestratorStateOutboxMessage>)[]));
                        })
                    : repository.TransactAsync(
                        (stored, _) =>
                        {
                            var storedGoal = stored.GetGoal(goal.Id);
                            GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                                stored,
                                workspace,
                                providers,
                                storedGoal);
                            return Task.FromResult((true, true));
                        });

                var pending = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(
                    ConsumeInsideAmbientWriteSession);
                Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);

                var reopened = CreateMigratedStateRepository(workspace.SqliteStatePath);
                var message = Xunit.Assert.Single(
                    await reopened.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
                Xunit.Assert.Equal(GoalRefinementWorkCoordinator.MessageId(goal.Id), message.Id);
            }

            Xunit.Assert.Equal(2, launchCount);
            Xunit.Assert.Equal(0, provider.InvocationCount);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }

        static int ReadCommittedOutboxCount(string databasePath, string messageId)
        {
            using var connection = new SqliteConnection(
                $"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM state_outbox WHERE id = $id";
            command.Parameters.AddWithValue("$id", messageId);
            return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [Xunit.Fact]
    public void DetachedRefinementLaunchCarriesExecutorLogStamp()
    {
        const string stamp = "20260920044315000";
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var goalId = new GoalId("1234567890abcdef");

        var request = GoalRefinementWorkCoordinator.CreateLaunchRequest(workspace, goalId, stamp);

        Xunit.Assert.Equal(stamp, request.Args[^1]);
        Xunit.Assert.EndsWith($"spec-refinement-12345678-{stamp}.out.log", request.StdoutPath, StringComparison.Ordinal);
        Xunit.Assert.EndsWith($"spec-refinement-12345678-{stamp}.err.log", request.StderrPath, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task OutboxExactStateAndEnsureKeepPendingProcessingFailedAndQuarantinedDistinct()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var goalId = GoalId.New();
        var message = GoalRefinementWorkCoordinator.CreateMessage(goalId);

        var raced = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => repository.EnsureOutboxMessageAsync(message)));
        Xunit.Assert.Equal(1, raced.Count(result =>
            result.Disposition == OrchestratorStateOutboxEnsureDisposition.Acquired));
        Xunit.Assert.All(
            raced.Where(result => result.Disposition != OrchestratorStateOutboxEnsureDisposition.Acquired),
            result => Xunit.Assert.Equal(OrchestratorStateOutboxEnsureDisposition.Existing, result.Disposition));
        Xunit.Assert.Equal(
            OrchestratorStateOutboxStatus.Pending,
            (await repository.GetOutboxStateAsync(message.Id))!.Status);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<OrchestratorStateOutboxProcessingResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var processing = repository.TryProcessOutboxMessageAsync(
            message.Id,
            async (_, _) =>
            {
                entered.SetResult();
                return await release.Task;
            });
        await entered.Task;
        Xunit.Assert.Equal(
            OrchestratorStateOutboxStatus.Processing,
            (await repository.GetOutboxStateAsync(message.Id))!.Status);
        Xunit.Assert.Equal(
            OrchestratorStateOutboxEnsureDisposition.Processing,
            (await repository.EnsureOutboxMessageAsync(message)).Disposition);
        release.SetResult(OrchestratorStateOutboxProcessingResult.Completed);
        Xunit.Assert.True(await processing);
        Xunit.Assert.Null(await repository.GetOutboxStateAsync(message.Id));

        _ = await repository.EnsureOutboxMessageAsync(message);
        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() =>
            repository.TryProcessOutboxMessageAsync(
                message.Id,
                (_, _) => Task.FromException<OrchestratorStateOutboxProcessingResult>(
                    new InvalidOperationException("owner=durable-outbox phase=test-failure"))));
        Xunit.Assert.Contains("test-failure", failure.Message, StringComparison.Ordinal);
        var failed = await repository.GetOutboxStateAsync(message.Id);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, failed!.Status);
        Xunit.Assert.Contains("owner=durable-outbox phase=test-failure", failed.Detail, StringComparison.Ordinal);
        var replacement = message with { PayloadJson = "{\"replacement\":true}" };
        Xunit.Assert.Equal(
            OrchestratorStateOutboxEnsureDisposition.Failed,
            (await repository.EnsureOutboxMessageAsync(replacement)).Disposition);
        Xunit.Assert.Equal(message.PayloadJson, (await repository.GetOutboxStateAsync(message.Id))!.Message.PayloadJson);

        Xunit.Assert.True(await repository.TryProcessOutboxMessageAsync(
            message.Id,
            (_, _) => Task.FromResult(OrchestratorStateOutboxProcessingResult.Quarantined("poison-receipt"))));
        var quarantined = await repository.GetOutboxStateAsync(message.Id);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Quarantined, quarantined!.Status);
        Xunit.Assert.Equal(
            OrchestratorStateOutboxEnsureDisposition.Quarantined,
            (await repository.EnsureOutboxMessageAsync(replacement)).Disposition);
        Xunit.Assert.Equal(message.PayloadJson, (await repository.GetOutboxStateAsync(message.Id))!.Message.PayloadJson);
    }

    [Xunit.Fact]
    public async Task RecoverRequeuesFailedRefinementAfterBindingAdded()
    {
        var scenario = await CreateFailedRefinementAsync();
        var before = (await scenario.Repository.LoadAsync()).GetGoal(scenario.GoalId);
        var provider = new CountingResponseModelProvider(RecoveryRefiner, RecoveryResponse);
        SaveRecoveryBinding(scenario.Workspace);

        var output = scenario.Recover();

        Xunit.Assert.Contains("recover: spec-refinement reset outcome=Requeued.", output, StringComparison.Ordinal);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Pending, (await scenario.ReadStateAsync())!.Status);
        var result = await scenario.ProcessAsync(new InMemoryModelProviderRegistry([provider]));
        Xunit.Assert.True(result.Claimed);
        Xunit.Assert.True(result.Attached);
        Xunit.Assert.Equal(1, provider.InvocationCount);
        var after = (await scenario.Repository.LoadAsync()).GetGoal(scenario.GoalId);
        Xunit.Assert.Equal("Recovered contract", after.RefinedSpec!.BehavioralContract);
        Xunit.Assert.Equal(before.Objective, after.Objective);
        Xunit.Assert.Equal(before.BriefVersions.ToArray(), after.BriefVersions.ToArray());
        Xunit.Assert.Null(await scenario.ReadStateAsync());
    }

    [Xunit.Fact]
    public async Task RecoverWithUnchangedConfigFailsAgainAndKeepsHistory()
    {
        var scenario = await CreateFailedRefinementAsync();
        var kernel = await scenario.Repository.LoadAsync();
        kernel.RecordGoalPolicyDecision(scenario.GoalId, "Existing policy decision before recover");
        var before = kernel.GetGoal(scenario.GoalId);
        await scenario.Repository.SaveAsync(kernel);
        var eventWriter = new GoalLifecycleEventWriter(scenario.Workspace.GoalLifecycleEventsDirectory);
        eventWriter.AppendTimelineEvent(before.Timeline.Last());
        var eventPath = eventWriter.EventFilePath(scenario.GoalId);
        var events = File.ReadAllLines(eventPath);
        Xunit.Assert.NotEmpty(events);

        var output = scenario.Recover();

        Xunit.Assert.Single(output.Split(Environment.NewLine), line =>
            line.Equals("recover: spec-refinement reset outcome=Requeued.", StringComparison.Ordinal));
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Pending, (await scenario.ReadStateAsync())!.Status);
        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ProcessAsync());
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_FAILED", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("No model-function binding found", failure.Message, StringComparison.Ordinal);
        var failed = await scenario.ReadStateAsync();
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, failed!.Status);
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_FAILED", failed.Detail!, StringComparison.Ordinal);
        var after = (await scenario.Repository.LoadAsync()).GetGoal(scenario.GoalId);
        Xunit.Assert.Null(after.RefinedSpec);
        Xunit.Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(scenario.Workspace, after));
        Xunit.Assert.Equal(before.Timeline.ToArray(), after.Timeline.Take(before.Timeline.Count).ToArray());
        Xunit.Assert.Equal(events, File.ReadLines(eventPath).Take(events.Length).ToArray());
    }

    [Xunit.Fact]
    public async Task ConsecutiveRecoversLeaveOnePendingRow()
    {
        var scenario = await CreateFailedRefinementAsync();
        using var clock = GoalRefinementWorkCoordinator.UseClock(() => new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero));
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        var launches = 0;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
        {
            launches++;
            return new GoalRefinementWorkLaunchResult(true, 1, "test-launch");
        };
        try
        {
            var first = scenario.Recover();
            Xunit.Assert.Contains("recover: spec-refinement reset outcome=Requeued.", first, StringComparison.Ordinal);
            var pending = await scenario.ReadStateAsync();
            Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Pending, pending!.Status);
            Xunit.Assert.Equal(0, launches);

            var kernel = await scenario.Repository.LoadAsync();
            var goal = kernel.GetGoal(scenario.GoalId);
            var firstGate = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(kernel, scenario.Workspace, null, goal));
            Xunit.Assert.Contains("executor_started=true", firstGate.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(1, launches);

            var second = scenario.Recover();
            Xunit.Assert.DoesNotContain("spec-refinement reset outcome=", second, StringComparison.Ordinal);
            Xunit.Assert.Equal(pending, await scenario.ReadStateAsync());
            Xunit.Assert.Equal(pending.Message, Xunit.Assert.Single(await scenario.Repository.ListOutboxMessagesAsync(
                GoalRefinementWorkCoordinator.OutboxKind)));

            kernel = await scenario.Repository.LoadAsync();
            goal = kernel.GetGoal(scenario.GoalId);
            var secondGate = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(kernel, scenario.Workspace, null, goal));
            Xunit.Assert.Contains("detail=executor-launch-deferred-cadence", secondGate.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(1, launches);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Fact]
    public async Task RecoverUnderLiveLeaseReportsProtected()
    {
        var scenario = await CreateFailedRefinementAsync();
        SaveRecoveryBinding(scenario.Workspace);
        Xunit.Assert.Contains("outcome=Requeued", scenario.Recover(), StringComparison.Ordinal);
        var provider = new BlockingModelProvider(RecoveryRefiner);
        var executor = scenario.ProcessAsync(new InMemoryModelProviderRegistry([provider]));
        try
        {
            var started = await Task.WhenAny(provider.Started.Task, executor).WaitAsync(TimeSpan.FromSeconds(30));
            Xunit.Assert.Same(provider.Started.Task, started);
            var processing = await scenario.ReadStateAsync();
            Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Processing, processing!.Status);
            var attempts = SpecRefinementLaunchAttemptStore.ForWorkspace(scenario.Workspace);
            var now = DateTimeOffset.UtcNow;
            var escalation = new SpecRefinementLaunchAttempt(now, 3, now, processing.Message.Id,
                scenario.Workspace.SqliteStatePath);
            attempts.Save(scenario.GoalId, escalation);

            var output = scenario.Recover();

            Xunit.Assert.Contains("recover: spec-refinement reset outcome=ProtectedByLiveLease.", output, StringComparison.Ordinal);
            Xunit.Assert.Equal(processing, await scenario.ReadStateAsync());
            Xunit.Assert.Equal(escalation, attempts.Get(scenario.GoalId));
        }
        finally
        {
            provider.CompleteWith(RecoveryResponse);
            await executor;
        }
        Xunit.Assert.True((await executor).Attached);
    }

    [Xunit.Fact]
    public async Task RefinementFailureTextNamesRecover()
    {
        const string nextStep = "Next step: recover <goal> <note>";
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, ModelFunctionCatalog.Empty);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Fail refinement without a model-function binding");
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.SaveAsync(kernel);
        GoalRefinementWorkCoordinator.TryEnsurePendingOutbox(workspace, goal.Id);
        var providers = new InMemoryModelProviderRegistry([]);

        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() =>
            GoalRefinementWorkCoordinator.ProcessAsync(repository, workspace, providers,
                WorkerProfileCatalog.Default(), goal.Id));

        var bindingFailure = Xunit.Assert.IsType<InvalidOperationException>(failure.InnerException);
        var bindingLines = bindingFailure.Message.Split(Environment.NewLine);
        Xunit.Assert.Contains("No model-function binding found", bindingLines[0], StringComparison.Ordinal);
        Xunit.Assert.Equal([bindingLines[0], nextStep], bindingLines);
        var diagnostic = $"SPEC_REFINEMENT_FAILED owner=durable-outbox phase=provider-refinement detail={bindingLines[0]}";
        Xunit.Assert.Equal([diagnostic, nextStep], failure.Message.Split(Environment.NewLine));
        var failedState = await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id));
        Xunit.Assert.NotNull(failedState);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, failedState.Status);
        Xunit.Assert.StartsWith(diagnostic, failedState.Detail!, StringComparison.Ordinal);

        kernel = await repository.LoadAsync();
        goal = kernel.GetGoal(goal.Id);
        Xunit.Assert.True(SpecRefinementFailureResetEvaluation.Evaluate(workspace, goal));
        var dispatchFailure = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalDispatchOperations.EnsureRefinedForSpecConsumer(kernel, workspace, providers, goal));
        var dispatchDiagnostic = $"SPEC_REFINEMENT_FAILED goal={goal.Id.Value}{diagnostic["SPEC_REFINEMENT_FAILED".Length..]}";
        Xunit.Assert.Equal([dispatchDiagnostic, nextStep], dispatchFailure.Message.Split(Environment.NewLine));
    }

    [Xunit.Fact]
    public async Task CoordinatorFailureAndQuarantineSurfaceTypedConsumerRecoveryWithoutOverwrite()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, ModelFunctionCatalog.Empty);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var failedGoal = kernel.CreateGoal("Fail refinement with attributed phase");
        GoalRefinementWorkCoordinator.RecordPending(kernel, failedGoal.Id);
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(failedGoal.Id));
                return Task.FromResult((
                    true,
                    true,
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)[GoalRefinementWorkCoordinator.CreateMessage(failedGoal.Id)]));
            });

        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() =>
            GoalRefinementWorkCoordinator.ProcessAsync(
                repository,
                workspace,
                new InMemoryModelProviderRegistry([]),
                WorkerProfileCatalog.Default(),
                failedGoal.Id));
        Xunit.Assert.Contains("owner=durable-outbox phase=provider-refinement", failure.Message, StringComparison.Ordinal);
        var failedState = await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(failedGoal.Id));
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, failedState!.Status);
        Xunit.Assert.Contains("owner=durable-outbox phase=provider-refinement", failedState.Detail, StringComparison.Ordinal);
        var failedConsumer = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                awaitKernel(repository),
                workspace,
                new InMemoryModelProviderRegistry([]),
                failedGoal));
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_FAILED", failedConsumer.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("phase=provider-refinement", failedConsumer.Message, StringComparison.Ordinal);

        var quarantinedKernel = await repository.LoadAsync();
        var quarantinedGoal = quarantinedKernel.CreateGoal("Quarantine malformed refinement receipt");
        GoalRefinementWorkCoordinator.RecordPending(quarantinedKernel, quarantinedGoal.Id);
        var malformed = GoalRefinementWorkCoordinator.CreateMessage(quarantinedGoal.Id) with { PayloadJson = "{}" };
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(quarantinedKernel.ExportGoalSnapshot(quarantinedGoal.Id));
                return Task.FromResult((true, true, (IReadOnlyList<OrchestratorStateOutboxMessage>)[malformed]));
            });
        var quarantineResult = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            new InMemoryModelProviderRegistry([]),
            WorkerProfileCatalog.Default(),
            quarantinedGoal.Id);
        Xunit.Assert.True(quarantineResult.Claimed);
        var quarantineState = await repository.GetOutboxStateAsync(malformed.Id);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Quarantined, quarantineState!.Status);
        var loaded = await repository.LoadAsync();
        var quarantineConsumer = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                loaded,
                workspace,
                new InMemoryModelProviderRegistry([]),
                loaded.GetGoal(quarantinedGoal.Id)));
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_OPERATOR_RECOVERY", quarantineConsumer.Message, StringComparison.Ordinal);
        Xunit.Assert.Equal(
            OrchestratorStateOutboxEnsureDisposition.Quarantined,
            (await repository.EnsureOutboxMessageAsync(GoalRefinementWorkCoordinator.CreateMessage(quarantinedGoal.Id))).Disposition);
        Xunit.Assert.Equal("{}", (await repository.GetOutboxStateAsync(malformed.Id))!.Message.PayloadJson);

        static AgentOrchestratorKernel awaitKernel(SqliteOrchestratorStateRepository stateRepository) =>
            stateRepository.LoadAsync().GetAwaiter().GetResult();
    }

    [Xunit.Fact(DisplayName = "GoalLifecycleCommands_defers_fallback_refinement_until_a_spec_consumer")]
    public void GoalLifecycleCommandsDefersFallbackRefinementUntilSpecConsumer()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("missing-provider", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var objective = """
            Implement a rough feature objective.

            ## Acceptance
            1. First declared outcome is preserved.
            2. Second declared outcome is preserved.
            3. Third declared outcome is preserved.
            4. Fourth declared outcome is preserved.

            Target files/scopes:
            Scope confidence: unknown
            Includes:
            - none
            Exclusions:
            - none

            Verification:
            - Run the focused refinement test.
            - Inspect the rendered Planner brief.
            """;

        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            objective,
            workspace,
            providers);

        Xunit.Assert.Null(goal.RefinedSpec);
        Xunit.Assert.DoesNotContain(goal.Timeline, evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.StartsWith("spec_refinement outcome=pending", StringComparison.Ordinal));

        var readiness = GoalRefinementGate.Evaluate(
            goal,
            outboxState: null,
            new GoalRefinementClarificationFacts([]));

        Xunit.Assert.Equal(GoalRefinementReadiness.RepairRequired, readiness.Readiness);
        Xunit.Assert.Null(goal.RefinedSpec);
    }

    [Xunit.Fact(DisplayName = "GoalLifecycleCommands_returns_before_slow_refinement_and_durable_owner_holds_planner")]
    public async Task GoalLifecycleCommandsReturnsBeforeSlowRefinementAndDurableOwnerHoldsPlanner()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new BlockingModelProvider("slow-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("slow-refiner", "slow-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();

        var goal = ResearcherGoalPlanFixture.CreateAndActivate(kernel, AgentCatalog.Default().Agents,
            "Research and plan a focused implementation with tests.");

        Xunit.Assert.Null(goal.RefinedSpec);
        Xunit.Assert.False(provider.Started.Task.IsCompleted);

        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.TransactWithOutboxAsync(
            (persistedKernel, _) =>
            {
                persistedKernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    ShouldSave: true,
                    Result: true,
                    OutboxMessages: (IReadOnlyList<OrchestratorStateOutboxMessage>)[
                        GoalRefinementWorkCoordinator.CreateMessage(goal.Id)
                    ]));
            });

        var profile = new WorkerProfile("test-profile", "Write-Output {promptPath}");
        var researcher = goal.Tasks.First(task => task.RequiredRole == AgentRole.Researcher);
        _ = new GoalDispatchOperations().ProfileDispatchTask(
            kernel,
            workspace,
            goal,
            researcher,
            profile,
            AgentCatalog.Default().Agents,
            providers);
        Xunit.Assert.False(provider.Started.Task.IsCompleted);
        await repository.SaveAsync(kernel);

        var planner = goal.Tasks.First(task => task.RequiredRole == AgentRole.Planner);
        var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
            new GoalDispatchOperations().ProfileDispatchTask(
                kernel,
                workspace,
                goal,
                planner,
                profile,
                AgentCatalog.Default().Agents,
                providers));
        Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
        Xunit.Assert.False(provider.Started.Task.IsCompleted);

        var refinement = GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Xunit.Assert.False(refinement.IsCompleted);
        var competing = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.False(competing.Claimed);
        Xunit.Assert.False(competing.Attached);
        Xunit.Assert.Equal(1, provider.InvocationCount);

        provider.CompleteWith("""
            ```json
            {"behavioralContract":"Use the completed refined spec.","acceptanceCriteria":["Planner sees the spec"],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
            ```
            """);
        var refinementResult = await refinement.WaitAsync(TimeSpan.FromSeconds(2));
        Xunit.Assert.True(refinementResult.Claimed);
        Xunit.Assert.True(refinementResult.Attached);
        Xunit.Assert.Equal(1, provider.InvocationCount);
        Xunit.Assert.Empty(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
        var replay = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.False(replay.Claimed);
        Xunit.Assert.False(replay.Attached);

        var reloadedKernel = await repository.LoadAsync();
        var reloadedGoal = reloadedKernel.GetGoal(goal.Id);
        var reloadedResearcher = reloadedGoal.Tasks.First(task => task.RequiredRole == AgentRole.Researcher);
        Xunit.Assert.NotNull(reloadedResearcher.LastDispatch);
        var reloadedPlanner = reloadedGoal.Tasks.First(task => task.RequiredRole == AgentRole.Planner);
        var preflight = await Xunit.Assert.ThrowsAsync<WorkerSubscriptionPreflightException>(
            () => Task.Run(() => new GoalDispatchOperations().ProfileDispatchTask(
                reloadedKernel,
                workspace,
                reloadedGoal,
                reloadedPlanner,
                profile,
                AgentCatalog.Default().Agents,
                providers)));
        Xunit.Assert.Contains("missing-research-artifact", preflight.Message, StringComparison.Ordinal);
        Xunit.Assert.Equal("Use the completed refined spec.", reloadedGoal.RefinedSpec!.BehavioralContract);
    }

    [Xunit.Fact]
    public async Task SpecConsumer_missing_outbox_repairs_then_holds()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("missing-provider", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Research and plan a focused implementation with tests.",
            workspace,
            providers);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        Xunit.Assert.Empty(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));

        var launches = 0;
        GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
        {
            launches++;
            return new GoalRefinementWorkLaunchResult(true, 1, "test-launch");
        };
        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel,
                    workspace,
                    providers,
                    kernel.GetGoal(goal.Id)));
            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("repaired=true", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(1, launches);
            Xunit.Assert.Equal(
                GoalRefinementWorkCoordinator.MessageId(goal.Id),
                Xunit.Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind)).Id);

            var again = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel,
                    workspace,
                    providers,
                    kernel.GetGoal(goal.Id)));
            Xunit.Assert.Contains("repaired=false", again.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains(GoalRefinementWorkCoordinator.CadenceDeferredDetail, again.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(1, launches);
            Xunit.Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = null;
            GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
        }
    }

    [Xunit.Fact]
    public async Task SpecConsumer_resolved_answers_repair_launches_within_cadence()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Apply the answered API version clarification.");
        var correlationKey = $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:api-version";
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Integrate the selected API version.",
            ["The API version is explicit."],
            VerificationClass.TestVerifiable,
            [],
            [new RefinedSpecOpenQuestion(
                correlationKey, "Which API version should be used?", "external-contract", "Open")]));
        var clarifications = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = await clarifications.RaiseAsync(
            CollaborationItemType.Clarification, goal.Id.Value, "api version",
            "Question: Which API version should be used?", correlationKey);
        Xunit.Assert.True(await clarifications.TryResolveAsync(item.CorrelationKey!, "Use v2."));
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        Xunit.Assert.Null(await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id)));
        var readiness = GoalRefinementGate.Evaluate(kernel.GetGoal(goal.Id), null,
            new GoalRefinementClarificationFacts(await clarifications.ListAsync(goal.Id.Value)));
        Xunit.Assert.Equal(GoalRefinementReadiness.RepairRequired, readiness.Readiness);
        Xunit.Assert.Equal("resolved-answers-pending-sync", readiness.Detail);

        var now = new DateTimeOffset(2026, 11, 17, 19, 0, 0, TimeSpan.Zero);
        using var clock = GoalRefinementWorkCoordinator.UseClock(() => now);
        var attempts = SpecRefinementLaunchAttemptStore.ForWorkspace(workspace);
        attempts.Save(goal.Id, new SpecRefinementLaunchAttempt(now.AddMinutes(-1), 0, null,
            GoalRefinementWorkCoordinator.MessageId(goal.Id), workspace.SqliteStatePath));
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        var launches = 0;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, launchedGoalId) =>
        {
            Xunit.Assert.Equal(goal.Id, launchedGoalId);
            launches++;
            return new GoalRefinementWorkLaunchResult(true, 1, "test-launch");
        };
        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel, workspace, new InMemoryModelProviderRegistry([]), kernel.GetGoal(goal.Id)));

            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("state=repair=acquired", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("repaired=true", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("executor_started=true", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(1, launches);
            Xunit.Assert.Equal(now, attempts.Get(goal.Id)!.LastLaunchAt);
            Xunit.Assert.Equal(GoalRefinementWorkCoordinator.MessageId(goal.Id),
                Xunit.Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind)).Id);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Fact]
    public async Task SpecConsumer_pending_outbox_within_cadence_still_defers()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Wait for pending refinement work.");
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.TransactWithOutboxAsync((stored, _) =>
        {
            stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
            return Task.FromResult((true, true, (IReadOnlyList<OrchestratorStateOutboxMessage>)[
                GoalRefinementWorkCoordinator.CreateMessage(goal.Id)]));
        });
        var outboxState = await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id));
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Pending, outboxState!.Status);

        var now = new DateTimeOffset(2026, 11, 17, 19, 0, 0, TimeSpan.Zero);
        using var clock = GoalRefinementWorkCoordinator.UseClock(() => now);
        var attempts = SpecRefinementLaunchAttemptStore.ForWorkspace(workspace);
        var previousAttempt = new SpecRefinementLaunchAttempt(now.AddMinutes(-1), 0, null,
            GoalRefinementWorkCoordinator.MessageId(goal.Id), workspace.SqliteStatePath);
        attempts.Save(goal.Id, previousAttempt);
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        var launches = 0;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
        {
            launches++;
            return new GoalRefinementWorkLaunchResult(true, 1, "test-launch");
        };
        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel, workspace, new InMemoryModelProviderRegistry([]), kernel.GetGoal(goal.Id)));

            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("state=pending", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("repaired=false", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("executor_started=false", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("detail=executor-launch-deferred-cadence", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(0, launches);
            Xunit.Assert.Equal(previousAttempt, attempts.Get(goal.Id));
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Fact]
    public async Task SpecConsumer_missing_durable_work_repair_within_cadence_still_defers()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Repair missing durable refinement work.");
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        Xunit.Assert.Empty(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
        var readiness = GoalRefinementGate.Evaluate(kernel.GetGoal(goal.Id), null,
            new GoalRefinementClarificationFacts([]));
        Xunit.Assert.Equal(GoalRefinementReadiness.RepairRequired, readiness.Readiness);
        Xunit.Assert.Equal("missing-durable-work", readiness.Detail);

        var now = new DateTimeOffset(2026, 11, 17, 19, 0, 0, TimeSpan.Zero);
        using var clock = GoalRefinementWorkCoordinator.UseClock(() => now);
        var attempts = SpecRefinementLaunchAttemptStore.ForWorkspace(workspace);
        var previousAttempt = new SpecRefinementLaunchAttempt(now.AddMinutes(-1), 0, null,
            GoalRefinementWorkCoordinator.MessageId(goal.Id), workspace.SqliteStatePath);
        attempts.Save(goal.Id, previousAttempt);
        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        var launches = 0;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
        {
            launches++;
            return new GoalRefinementWorkLaunchResult(true, 1, "test-launch");
        };
        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel, workspace, new InMemoryModelProviderRegistry([]), kernel.GetGoal(goal.Id)));

            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("state=repair=acquired", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("repaired=true", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("executor_started=false", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Contains("detail=executor-launch-deferred-cadence", pending.Message, StringComparison.Ordinal);
            Xunit.Assert.Equal(0, launches);
            Xunit.Assert.Equal(previousAttempt, attempts.Get(goal.Id));
            Xunit.Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
    }

    [Xunit.Fact]
    public async Task SpecConsumer_hydrates_store_spec_instead_of_reliving_pending()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new FakeSmokeProvider(
            text: """
                ```json
                {"behavioralContract":"Hydrated spec from store.","acceptanceCriteria":["store wins"],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
                ```
                """,
            providerName: "hydrate-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("hydrate-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Research and plan a focused implementation with tests.",
            workspace,
            providers);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.TransactWithOutboxAsync(
            (persistedKernel, _) =>
            {
                persistedKernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    ShouldSave: true,
                    Result: true,
                    OutboxMessages: (IReadOnlyList<OrchestratorStateOutboxMessage>)[
                        GoalRefinementWorkCoordinator.CreateMessage(goal.Id)
                    ]));
            });

        var processed = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.True(processed.Claimed);
        Xunit.Assert.True(processed.Attached);
        Xunit.Assert.True(GoalRefinementWorkCoordinator.HasPendingWork(kernel.GetGoal(goal.Id)));

        GoalDispatchOperations.EnsureRefinedForSpecConsumer(
            kernel,
            workspace,
            providers,
            kernel.GetGoal(goal.Id));

        var hydrated = kernel.GetGoal(goal.Id);
        Xunit.Assert.False(GoalRefinementWorkCoordinator.HasPendingWork(hydrated));
        Xunit.Assert.Equal("Hydrated spec from store.", hydrated.RefinedSpec!.BehavioralContract);
    }

    [Xunit.Fact]
    public async Task TryLaunchFirstPending_repairs_missing_outbox_then_launches()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([]);
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Research and plan a focused implementation with tests.",
            workspace,
            providers);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        Xunit.Assert.Empty(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind));

        var launches = 0;
        GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
        GoalRefinementWorkCoordinator.LaunchOverride = (_, launchedId) =>
        {
            launches++;
            Xunit.Assert.Equal(goal.Id, launchedId);
            return new GoalRefinementWorkLaunchResult(true, 7, "test-launch");
        };
        try
        {
            GoalRefinementWorkCoordinator.TryLaunchFirstPending(repository, workspace);
            Xunit.Assert.Equal(1, launches);
            Xunit.Assert.Equal(
                GoalRefinementWorkCoordinator.MessageId(goal.Id),
                Xunit.Assert.Single(await repository.ListOutboxMessagesAsync(GoalRefinementWorkCoordinator.OutboxKind)).Id);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = null;
            GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
        }
    }

    [Xunit.Fact]
    public void TryLaunchIfDue_defers_within_cadence_then_relaunches()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var goalId = GoalId.New();
        var launches = 0;
        var now = new DateTimeOffset(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);
        GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
        using (GoalRefinementWorkCoordinator.UseClock(() => now))
        {
            GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
            {
                launches++;
                return new GoalRefinementWorkLaunchResult(true, launches, "test-launch");
            };
            try
            {
                var first = GoalRefinementWorkCoordinator.TryLaunchIfDue(workspace, goalId);
                Xunit.Assert.True(first.Started);
                Xunit.Assert.Equal(1, launches);

                now = now.AddMinutes(1);
                var deferred = GoalRefinementWorkCoordinator.TryLaunchIfDue(workspace, goalId);
                Xunit.Assert.False(deferred.Started);
                Xunit.Assert.Equal(GoalRefinementWorkCoordinator.CadenceDeferredDetail, deferred.Detail);
                Xunit.Assert.Equal(1, launches);

                now += GoalRefinementWorkCoordinator.RecoveryLaunchCadence;
                var second = GoalRefinementWorkCoordinator.TryLaunchIfDue(workspace, goalId);
                Xunit.Assert.True(second.Started);
                Xunit.Assert.Equal(2, launches);
            }
            finally
            {
                GoalRefinementWorkCoordinator.LaunchOverride = null;
                GoalRefinementWorkCoordinator.ResetRecoveryLaunchesForTests();
            }
        }
    }

    [Xunit.Fact(DisplayName = "GoalLifecycleCommands_records_auto_pipeline_decision_and_creates_scout_lane")]
    public void GoalLifecycleCommandsRecordsAutoPipelineDecisionAndCreatesScoutLane()
    {
        var kernel = new AgentOrchestratorKernel();

        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Update security token rollback behavior in src/Mcg.AgentOrchestrator.App/AuthPolicy.cs and tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AuthPolicyTests.cs");

        Xunit.Assert.Equal(
            [AgentRole.Planner, AgentRole.Developer, AgentRole.Tester, AgentRole.Reviewer],
            goal.Tasks.Select(task => task.RequiredRole));
        Xunit.Assert.Contains(goal.Timeline, evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.Contains("Intake pipeline decision (auto): scout", StringComparison.Ordinal) &&
            evt.Message.Contains("security-risk", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "GoalLifecycleCommands_simple_goal_overrides_pipeline_to_developer_only")]
    public void GoalLifecycleCommandsSimpleGoalOverridesPipelineToDeveloperOnly()
    {
        var kernel = new AgentOrchestratorKernel();

        var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Update security token rollback behavior in src/Mcg.AgentOrchestrator.App/AuthPolicy.cs and tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AuthPolicyTests.cs");

        var task = Xunit.Assert.Single(goal.Tasks);
        Xunit.Assert.Equal(AgentRole.Developer, task.RequiredRole);
        Xunit.Assert.Contains(goal.Timeline, evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.Contains("Intake pipeline decision (override): developer-only", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void GoalIntakePipelineRequestParserAcceptsDocumentedValuesCaseInsensitively()
    {
        Xunit.Assert.Equal(GoalIntakePipelineRequest.Auto, GoalIntakePipelineRequestParser.Parse("AUTO"));
        Xunit.Assert.Equal(GoalIntakePipelineRequest.Scout, GoalIntakePipelineRequestParser.Parse("Scout"));
        Xunit.Assert.Equal(GoalIntakePipelineRequest.DeveloperReviewer, GoalIntakePipelineRequestParser.Parse("Developer-Reviewer"));
        Xunit.Assert.Equal(GoalIntakePipelineRequest.DeveloperOnly, GoalIntakePipelineRequestParser.Parse("Developer-Only"));
        Xunit.Assert.Null(GoalIntakePipelineRequest.Auto.ToPipelineOverride());
        Xunit.Assert.Equal(GoalIntakePipeline.Scout, GoalIntakePipelineRequest.Scout.ToPipelineOverride());
        Xunit.Assert.Equal(GoalIntakePipeline.DeveloperReviewer, GoalIntakePipelineRequest.DeveloperReviewer.ToPipelineOverride());
        Xunit.Assert.Equal(GoalIntakePipeline.DeveloperOnly, GoalIntakePipelineRequest.DeveloperOnly.ToPipelineOverride());
        Xunit.Assert.Equal("auto", GoalIntakePipelineRequest.Auto.ToCanonicalValue());
        Xunit.Assert.Equal("scout", GoalIntakePipelineRequest.Scout.ToCanonicalValue());
        Xunit.Assert.Equal("developer-reviewer", GoalIntakePipelineRequest.DeveloperReviewer.ToCanonicalValue());
        Xunit.Assert.Equal("developer-only", GoalIntakePipelineRequest.DeveloperOnly.ToCanonicalValue());

        var exception = Xunit.Assert.Throws<ArgumentException>(() => GoalIntakePipelineRequestParser.Parse("two-role"));
        Xunit.Assert.Contains("auto, scout, developer-reviewer, developer-only", exception.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void GoalObjectivePlannerAutomaticPipelinePreservesAllRiskReasons()
    {
        const string objective =
            "Migrate authentication token rollback through an external service API across " +
            "src/Mcg.AgentOrchestrator.App/AuthPolicy.cs " +
            "tests/Mcg.AgentOrchestrator.Infrastructure.Tests/AuthPolicyTests.cs " +
            "scripts/RepairAuth.ps1 and config/auth.json.";

        var plan = GoalObjectivePlanner.Build(objective);

        Xunit.Assert.Contains("high-risk", plan.RiskLabels);
        Xunit.Assert.Contains("security-risk", plan.RiskLabels);
        Xunit.Assert.Contains("multi-scope", plan.RiskLabels);
        Xunit.Assert.Contains("external-dependency", plan.RiskLabels);
        Xunit.Assert.Contains("complex", plan.RiskLabels);
        Xunit.Assert.Equal(GoalIntakePipeline.Scout, plan.PipelineDecision.Pipeline);
        Xunit.Assert.False(plan.PipelineDecision.IsOverride);
        Xunit.Assert.Contains("high-risk objective needs pre-acceptance review", plan.PipelineDecision.Reasons);
        Xunit.Assert.Contains("security-risk objective needs pre-acceptance review", plan.PipelineDecision.Reasons);
        Xunit.Assert.Contains("multi-scope objective needs reviewer coverage across touched areas", plan.PipelineDecision.Reasons);
        Xunit.Assert.Contains("external-dependency objective needs integration-risk review", plan.PipelineDecision.Reasons);
        Xunit.Assert.Contains("complex objective needs reviewer coverage before acceptance", plan.PipelineDecision.Reasons);
    }

    [Xunit.Fact]
    public void GoalLifecycleCommandsUnsatisfiedForcedPipelineFailsBeforeGoalMutation()
    {
        var kernel = new AgentOrchestratorKernel();
        var agentsWithoutTester = AgentCatalog.Default().Agents
            .Where(agent => agent.Role != AgentRole.Tester)
            .ToArray();
        var plan = GoalObjectivePlanner.Build(
            "Update src/Mcg.AgentOrchestrator.App/Cli/CliCommandHelp.cs with focused tests.",
            GoalIntakePipeline.Scout);

        var exception = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalLifecycleCommands.CreateAndActivateGoal(kernel, agentsWithoutTester, plan));

        Xunit.Assert.Empty(kernel.Goals);
        Xunit.Assert.Contains("missing available agent role(s): Tester", exception.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("No goal was created", exception.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void RequestedPipelineReuseRequiresExplicitPersistedSource()
    {
        const string objective = "Design the implementation and verification approach for a new operator workflow.";
        var automaticPlan = GoalObjectivePlanner.Build(objective);
        var requestedPlan = GoalObjectivePlanner.Build(objective, GoalIntakePipeline.Scout);
        var kernel = new AgentOrchestratorKernel();
        var existingGoal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            automaticPlan);

        Xunit.Assert.Equal(GoalIntakePipeline.Scout, automaticPlan.PipelineDecision.Pipeline);
        Xunit.Assert.False(automaticPlan.PipelineDecision.IsOverride);
        var exception = Xunit.Assert.Throws<InvalidOperationException>(() =>
            GoalLifecycleCommands.EnsureRequestedPipelineMatchesPersistedGoal(requestedPlan, existingGoal));

        Xunit.Assert.Contains("Requested workflow='scout'", exception.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("persisted workflow='scout'", exception.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("selectionSource='automatic'", exception.Message, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "GoalObjectivePlanner_classifies_meta_commentary_by_actionable_work")]
    public void GoalObjectivePlannerClassifiesMetaCommentaryByActionableWork()
    {
        var objective =
            "Update docs/operator-runbook.md with one short clarification about stuck-goal timing. " +
            "Note: this validates the router/classifier regression where a trivial docs goal was labeled complex.";

        var plan = GoalObjectivePlanner.Build(objective, simple: false);

        Xunit.Assert.Equal(TaskComplexity.Simple, plan.EstimatedComplexity);
        Xunit.Assert.DoesNotContain("complex", plan.RiskLabels);
        Xunit.Assert.Contains("docs/operator-runbook.md", plan.FileScopes);
        Xunit.Assert.Equal(GoalIntakePipeline.Scout, plan.PipelineDecision.Pipeline);
    }

    [Xunit.Fact]
    public void GoalObjectivePlanner_WrappedRiskPhrase_PreservesComplexClassification()
    {
        const string objective =
            "Implement the retry ledger in src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs and fix the race\n" +
            "condition in the worker dispatch queue.";

        var plan = GoalObjectivePlanner.Build(objective);

        Xunit.Assert.Equal(TaskComplexity.Complex, plan.EstimatedComplexity);
        Xunit.Assert.Contains("complex", plan.RiskLabels);
        Xunit.Assert.Equal(GoalIntakePipeline.Scout, plan.PipelineDecision.Pipeline);
    }

    [Xunit.Fact]
    public void GoalObjectivePlanner_FileScopes_AgreeWithSharedInference()
    {
        const string objective = """
            Expected to change:
            - src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs
            Do not change config/acceptance-manifest.json.
            """;

        var plan = GoalObjectivePlanner.Build(objective, simple: false);
        var inferred = GoalFileScopeInference.FromText(objective)
            .Select(scope => scope.Path)
            .ToArray();

        Xunit.Assert.Equal(inferred, plan.FileScopes);
    }

    public static IEnumerable<object[]> LineOrientedFileScopeObjectives()
    {
        yield return
        [
            """
            Do not change config/acceptance-manifest.json
            Expected to change:
            - src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs
            """,
            new[] { "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs" }
        ];
        yield return
        [
            string.Join(
                "\n",
                BacklogIntakePlanner.TargetScopeHeadingLine,
                BacklogIntakePlanner.PreciseScopeMarkerLine,
                BacklogIntakePlanner.ScopeIncludesHeadingLine,
                "- src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs",
                BacklogIntakePlanner.ScopeExclusionsHeadingLine,
                "- config/acceptance-manifest.json"),
            new[] { "src/Mcg.AgentOrchestrator.App/Orchestration/ConductorDriver.cs" }
        ];
    }

    [Xunit.Theory]
    [Xunit.MemberData(nameof(LineOrientedFileScopeObjectives))]
    public void GoalObjectivePlanner_FileScopes_PreserveLineOrientedInference(
        string objective,
        string[] expectedScopes)
    {
        var plan = GoalObjectivePlanner.Build(objective, simple: false);

        Xunit.Assert.Equal(expectedScopes, plan.FileScopes);
        Xunit.Assert.Equal(
            GoalFileScopeInference.FromText(objective).Select(scope => scope.Path),
            plan.FileScopes);
    }

    [Xunit.Fact]
    public void GoalObjectivePlanner_ProhibitionOnly_UsesImplicitScopeRouting()
    {
        var plan = GoalObjectivePlanner.Build(
            "Do not change config/acceptance-manifest.json.",
            simple: false);

        Xunit.Assert.Empty(plan.FileScopes);
        Xunit.Assert.Contains("scope-implicit", plan.RiskLabels);
        Xunit.Assert.Equal(GoalIntakePipeline.Scout, plan.PipelineDecision.Pipeline);
    }

    [Xunit.Fact(DisplayName = "GoalLifecycleCommands_records_capability_warning_for_remote_git_instructions")]
    public void GoalLifecycleCommandsRecordsCapabilityWarningForRemoteGitInstructions()
    {
        var kernel = new AgentOrchestratorKernel();

        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Update docs/operator-runbook.md after git fetch and git rebase onto origin/main.");

        var warnings = goal.Timeline
            .Where(evt => evt.Kind == ProgressKind.GoalPolicyDecision &&
                evt.Message.Contains("Brief capability warning", StringComparison.Ordinal))
            .Select(evt => evt.Message)
            .ToArray();
        Xunit.Assert.Contains(warnings, warning => warning.Contains("git fetch", StringComparison.Ordinal));
        Xunit.Assert.Contains(warnings, warning => warning.Contains("git rebase", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "GoalObjectivePlan_surfaces_fetch_warning_before_goal_creation")]
    public void GoalObjectivePlanSurfacesFetchWarningBeforeGoalCreation()
    {
        var kernel = new AgentOrchestratorKernel();
        var plan = GoalObjectivePlanner.Build(
            "Update docs/operator-runbook.md after git fetch and rebase onto origin/main.",
            simple: false);

        var output = AsyncLocalConsoleRouter.Capture(() => GoalObjectivePlanTextView.PrintGoalObjectivePlan(plan));

        Xunit.Assert.Empty(kernel.Goals);
        Xunit.Assert.Contains("\"capabilityWarnings\"", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("Brief capability warning", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("git fetch", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("git rebase", output, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "GoalObjectivePlan_surfaces_gh_warning_before_goal_creation")]
    public void GoalObjectivePlanSurfacesGhWarningBeforeGoalCreation()
    {
        var kernel = new AgentOrchestratorKernel();
        var plan = GoalObjectivePlanner.Build(
            "Update docs/operator-runbook.md after gh pr checkout 123 and compare https://github.com/example/repo.",
            simple: false);

        var output = AsyncLocalConsoleRouter.Capture(() => GoalObjectivePlanTextView.PrintGoalObjectivePlan(plan));

        Xunit.Assert.Empty(kernel.Goals);
        Xunit.Assert.Contains("\"capabilityWarnings\"", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("Brief capability warning", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("gh CLI", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("remote repository URL", output, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Dashboard_retry_records_capability_warning_for_gh_cli_instruction")]
    public async Task DashboardRetryRecordsCapabilityWarningForGhCliInstruction()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(
            "Retry lint",
            [new TaskSpec(TaskId.New(), "Do retryable work", AgentRole.Developer)]);
        var task = goal.Tasks.Single();
        kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "needs retry");

        var payload = new RetryOperatorIntentPayload(
            "Retry after running gh pr checkout and git push.",
            RetryRoundKind: null,
            RetryCause: RetryCause.ContractClarification);
        var intentId = Guid.NewGuid().ToString("N");
        var intent = new OperatorIntentRecord(
            intentId,
            intentId,
            OperatorIntentVerbs.Retry,
            goal.Id.Value,
            task.Id.Value,
            System.Text.Json.JsonSerializer.Serialize(payload, payload.GetType(), OperatorIntentJson.Options),
            [],
            Actor: "operator",
            Channel: "test",
            AuthenticationAssurance: "test",
            CreatedAt: DateTimeOffset.UtcNow);
        var queued = new
        {
            Persisted = await SqliteOperatorIntentStore
                .ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory)
                .EnqueueAsync(intent)
        };

        Xunit.Assert.Equal(OperatorIntentStatus.Pending, queued.Persisted.Status);
        Xunit.Assert.DoesNotContain(
            goal.Timeline,
            evt => evt.Message.Contains("Brief capability warning", StringComparison.Ordinal));

        var coordinator = OperatorIntentCoordinator.CreateDefault(workspace);
        var execution = coordinator.ExecutePending(kernel, goal);
        coordinator.CompletePersisted([goal.Id]);

        Xunit.Assert.True(execution.MutatedGoalState);
        var warnings = goal.Timeline
            .Where(evt => evt.Kind == ProgressKind.GoalPolicyDecision &&
                evt.Message.Contains("Brief capability warning", StringComparison.Ordinal))
            .Select(evt => evt.Message)
            .ToArray();
        Xunit.Assert.Contains(warnings, warning => warning.Contains("gh CLI", StringComparison.Ordinal));
        Xunit.Assert.Contains(warnings, warning => warning.Contains("git push", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_selects_named_refiner_binding_when_not_first")]
    public async Task SelectsNamedRefinerBindingWhenNotFirst()
    {
        var json = """
            ```json
            {
              "behavioralContract": "The intended refiner model was used.",
              "acceptanceCriteria": ["Selected by name"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            ```
            """;
        var provider = new FakeSmokeProvider(text: json, providerName: "fake-refiner");
        var registry = new InMemoryModelProviderRegistry([provider]);
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "wrong-first-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: "wrong-refiner"),
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "intended-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: ModelFunctionPurposes.SpecRefiner)
        ]);
        var service = new GoalRefinementService(
            registry,
            catalog,
            new FakeCollaborationItemStore(),
            new SpecRefinerPrecedentStore(Path.Combine(CreateTempDirectory(), "precedents.json")));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Refine with intended model");

        var result = await service.RefineAsync(kernel, goal.Id);

        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Xunit.Assert.Equal("intended-model", provider.LastRequest!.Options.ModelName);
        Xunit.Assert.Equal("The intended refiner model was used.", kernel.GetGoal(goal.Id).RefinedSpec!.BehavioralContract);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_throws_when_refiner_binding_missing_among_other_bindings")]
    public async Task ThrowsWhenRefinerBindingMissingAmongOtherBindings()
    {
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "wrong-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: "wrong-refiner")
        ]);
        var (service, kernel, goalId, _) = BuildScenario(catalog);

        var ex = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RefineAsync(kernel, goalId));

        Xunit.Assert.Contains(ModelFunctionPurposes.SpecRefiner, ex.Message);
        Xunit.Assert.Contains("wrong-refiner", ex.Message);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_throws_when_refiner_binding_is_duplicated")]
    public async Task ThrowsWhenRefinerBindingIsDuplicated()
    {
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "first-model", ModelCapability.Text, SubscriptionMode.ApiKey)),
            new ModelFunctionBinding(
                "other-purpose",
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "second-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: ModelFunctionPurposes.SpecRefiner)
        ]);
        var (service, kernel, goalId, _) = BuildScenario(catalog);

        var ex = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RefineAsync(kernel, goalId));

        Xunit.Assert.Contains(ModelFunctionPurposes.SpecRefiner, ex.Message);
        Xunit.Assert.Contains("Multiple model-function bindings", ex.Message);
    }

    // --- Clean auto-refine (no ask forks) ---

    [Xunit.Fact(DisplayName = "GoalRefinementService_auto_refines_when_all_forks_are_decide")]
    public async Task AutoRefinesWhenAllForksAreDecide()
    {
        var json = """
            ```json
            {
              "behavioralContract": "The service exposes goal status via REST.",
              "acceptanceCriteria": ["GET /goals/{id} returns 200"],
              "verificationClass": "TestVerifiable",
              "decisions": [{"question": "HTTP method?", "choice": "GET", "rationale": "Idempotent."}],
              "forks": [{"kind": "observable-behavior", "refinerConfidence": "high", "blastRadius": "low", "question": "HTTP method?", "choice": "GET", "rationale": "Idempotent."}]
            }
            ```
            """;

        var (service, kernel, goalId, collab) = BuildScenario(responseJson: json);

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        var goal = kernel.GetGoal(goalId);
        Xunit.Assert.NotNull(goal.RefinedSpec);
        Xunit.Assert.Equal("The service exposes goal status via REST.", goal.RefinedSpec!.BehavioralContract);
        Xunit.Assert.Empty(collab.Items); // no clarification items raised
    }

    // --- Security fork clarification ---

    [Xunit.Fact(DisplayName = "GoalRefinementService_raises_clarification_for_security_fork")]
    public async Task RaisesClarificationForSecurityFork()
    {
        var json = """
            ```json
            {
              "behavioralContract": "The system integrates with an external API.",
              "acceptanceCriteria": ["Endpoint responds correctly"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "refinerConfidence": "low", "blastRadius": "high", "question": "Which API version to target?", "choice": "", "rationale": "Unclear from objective."}]
            }
            ```
            """;

        var (service, kernel, goalId, collab) = BuildScenario(responseJson: json);

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        var goal = kernel.GetGoal(goalId);
        Xunit.Assert.NotNull(goal.RefinedSpec);
        Xunit.Assert.True(goal.RefinedSpec!.HasOpenQuestions);
        Xunit.Assert.Single(collab.Items);
        Xunit.Assert.Equal(CollaborationItemType.Clarification, collab.Items[0].Type);
        Xunit.Assert.Equal(CollaborationItemStatus.Raised, collab.Items[0].Status);
        Xunit.Assert.NotNull(collab.Items[0].CorrelationKey);
        Xunit.Assert.StartsWith(GoalRefinementService.CorrelationKeyPrefix, collab.Items[0].CorrelationKey);
        Xunit.Assert.Equal("security", collab.Items[0].Subject);
        Xunit.Assert.DoesNotContain("Which API version to target?", collab.Items[0].Subject, StringComparison.Ordinal);
        Xunit.Assert.InRange(collab.Items[0].Subject.Length, 1, 80);
        Xunit.Assert.Contains("Question: Which API version to target?", collab.Items[0].Body, StringComparison.Ordinal);
        Xunit.Assert.Equal(1, collab.Items.Count(item => item.Body.Contains("Goal objective:", StringComparison.Ordinal)));
    }

    [Xunit.Fact]
    public async Task ClarificationBodyUsesPersistedTopicKey()
    {
        var json = """
            {
              "behavioralContract": "Preserve stranded edits.",
              "acceptanceCriteria": ["Disposition is explicit"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "topicKey": "stranded-edits-preservation-mechanism", "refinerConfidence": "low", "blastRadius": "high", "question": "How are stranded edits preserved?", "choice": "", "rationale": "Operator decision required."}]
            }
            """;
        var (service, kernel, goalId, collab) = BuildScenario(responseJson: json);

        var result = await service.RefineAsync(kernel, goalId);
        var clarification = Xunit.Assert.Single(collab.Items);
        var persistedTopicKey = clarification.CorrelationKey![
            (clarification.CorrelationKey.LastIndexOf(':') + 1)..];
        var displayedTopicLine = clarification.Body
            .Split('\n', StringSplitOptions.TrimEntries)
            .Single(line => line.StartsWith("Topic key:", StringComparison.Ordinal));

        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Xunit.Assert.Equal($"Topic key: {persistedTopicKey}", displayedTopicLine);
        Xunit.Assert.Equal(persistedTopicKey, clarification.Subject);
        Xunit.Assert.DoesNotContain("How are stranded edits preserved?", clarification.Subject, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void LongTopicKeysWithSharedPrefixesRemainDistinct()
    {
        var first = GoalRefinementService.NormalizeTopicKey(
            "shared-topic-prefix-that-exceeds-the-limit-alpha",
            null,
            "first");
        var second = GoalRefinementService.NormalizeTopicKey(
            "shared-topic-prefix-that-exceeds-the-limit-beta",
            null,
            "second");

        Xunit.Assert.InRange(first.Length, 1, 35);
        Xunit.Assert.InRange(second.Length, 1, 35);
        Xunit.Assert.NotEqual(first, second);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementGate_summarizes_pending_clarifications_without_repeating_questions")]
    public async Task GoalRefinementGateSummarizesPendingClarificationsWithoutRepeatingQuestions()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Choose an API contract");
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        const string firstQuestion = "Which API version should be used?";
        const string secondQuestion = "Should retries use exponential backoff?";
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "api version",
            $"Question: {firstQuestion}",
            $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:api-version");
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "retry backoff",
            $"Question: {secondQuestion}",
            $"{GoalRefinementService.CorrelationKeyPrefix}{goal.Id.Value}:retry-backoff");

        var blocked = GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(
            workspace,
            goal,
            eventWriter: null,
            out var reason);

        Xunit.Assert.True(blocked);
        Xunit.Assert.Contains("2 pending", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains($"attention show {goal.Id.Value[..8]}", reason, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain(firstQuestion, reason, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain(secondQuestion, reason, StringComparison.Ordinal);
    }

    private static async Task SetClarificationRaisedAtAsync(
        OrchestratorWorkspace workspace, string id, DateTimeOffset raisedAt)
    {
        var path = Path.Combine(workspace.OrchestratorDirectory, StoreSchemaRegistry.CollaborationItems.Database);
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE collaboration_items SET raised_at = $time WHERE id = $id";
        command.Parameters.AddWithValue("$time", raisedAt.ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        Xunit.Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<(OrchestratorWorkspace Workspace, Goal Goal, CollaborationItemStore Store)>
        ReviseBriefWithOpenClarificationsAsync()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Add a benchmark");
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var topics = new[]
        {
            "brief-gap-v1-123456789abcd",
            "ownership-v1-123456789abcdef0",
            AcceptanceCriterionFeasibility.BuildTopicKey("Measure throughput on the target host")
        };
        foreach (var topic in topics)
        {
            var body = $"Question: Resolve {topic}?";
            if (topic == topics[2])
                body += "\nFork kind: feasibility";
            await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value, topic,
                body, SpecClarificationKey.Build(goal.Id, topic));
        }

        kernel.ReviseGoalBrief(goal.Id, "Measure throughput on the test host");
        goal = kernel.GetGoal(goal.Id);
        foreach (var item in await store.ListAsync(goal.Id.Value))
            await SetClarificationRaisedAtAsync(workspace, item.Id, goal.AuthoritativeBrief.RecordedAt.AddTicks(-1));
        return (workspace, goal, store);
    }

    private static async Task<(OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel, Goal Goal, CollaborationItemStore Store)>
        ReviseActiveGoalWithClarificationsAsync()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Benchmark throughput");
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        foreach (var topic in new[] { "host", "sample-size" })
        {
            await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
                topic, $"Question: Choose {topic}?", SpecClarificationKey.Build(goal.Id, topic));
        }

        kernel.ReviseGoalBrief(goal.Id, "Measure throughput on the test host");
        goal = kernel.GetGoal(goal.Id);
        Xunit.Assert.Equal(2, goal.AuthoritativeBrief.Version);
        Xunit.Assert.NotEqual(GoalStatus.Draft, goal.Status);
        foreach (var item in await store.ListAsync(goal.Id.Value))
            await SetClarificationRaisedAtAsync(workspace, item.Id, goal.AuthoritativeBrief.RecordedAt.AddTicks(-1));
        return (workspace, kernel, goal, store);
    }

    [Xunit.Fact]
    public async Task TickFactsSupersedePriorBriefClarificationsSoRevisedGoalLeavesAwaitingClarification()
    {
        var (workspace, _, goal, store) = await ReviseActiveGoalWithClarificationsAsync();
        var before = await store.ListAsync(goal.Id.Value);
        Xunit.Assert.Equal(2, before.Count);
        Xunit.Assert.All(before, item => Xunit.Assert.Equal(CollaborationItemStatus.Raised, item.Status));
        var open = GoalRefinementGate.HasOpenClarification(workspace, goal);
        Xunit.Assert.True(open);
        Xunit.Assert.Equal(GoalLifecycleState.AwaitingClarification,
            GoalLifecycle.ResolveState(goal, new GoalLifecycleFacts(HasOpenClarification: open)));

        var pending = GoalRefinementGate.HasOpenClarificationAfterPriorBriefSupersession(workspace, goal);

        Xunit.Assert.False(pending);
        var after = (await store.ListAsync(goal.Id.Value)).ToDictionary(item => item.Id);
        foreach (var original in before)
        {
            var item = after[original.Id];
            Xunit.Assert.Equal(CollaborationItemStatus.Resolved, item.Status);
            Xunit.Assert.StartsWith("item-superseded", item.Resolution!, StringComparison.Ordinal);
        }
        Xunit.Assert.NotEqual(GoalLifecycleState.AwaitingClarification,
            GoalLifecycle.ResolveState(goal, new GoalLifecycleFacts(HasOpenClarification: pending)));
    }

    [Xunit.Fact]
    public Task TickFactsKeepClarificationRaisedAtCurrentBriefCutoffOpen() =>
        AssertCurrentClarificationBlocksAsync(0);

    [Xunit.Fact]
    public Task TickFactsKeepClarificationRaisedAfterCurrentBriefCutoffOpen() =>
        AssertCurrentClarificationBlocksAsync(1);

    private static async Task AssertCurrentClarificationBlocksAsync(int ticksAfterCutoff)
    {
        var (workspace, _, goal, store) = await ReviseActiveGoalWithClarificationsAsync();
        var current = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
            "api-version", "Question: Which API version?", SpecClarificationKey.Build(goal.Id, "api-version"));
        await SetClarificationRaisedAtAsync(workspace, current.Id,
            goal.AuthoritativeBrief.RecordedAt.AddTicks(ticksAfterCutoff));

        var pending = GoalRefinementGate.HasOpenClarificationAfterPriorBriefSupersession(workspace, goal);

        Xunit.Assert.True(pending);
        var remaining = Xunit.Assert.Single(await store.ListAsync(goal.Id.Value),
            item => item.Status == CollaborationItemStatus.Raised);
        Xunit.Assert.Equal(current.Id, remaining.Id);
        Xunit.Assert.Equal(GoalLifecycleState.AwaitingClarification,
            GoalLifecycle.ResolveState(goal, new GoalLifecycleFacts(HasOpenClarification: pending)));
    }

    [Xunit.Fact]
    public async Task BoardAndMonitoringReadsLeavePriorBriefClarificationOpenAndUnwritten()
    {
        var (workspace, kernel, goal, store) = await ReviseActiveGoalWithClarificationsAsync();
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        await repository.SaveAsync(kernel);
        var before = await store.ListAsync(goal.Id.Value);
        Xunit.Assert.Equal(2, before.Count);

        async Task AssertStillOpenAsync()
        {
            var items = (await store.ListAsync(goal.Id.Value)).ToDictionary(item => item.Id);
            Xunit.Assert.Equal(before.Count, items.Count);
            foreach (var original in before)
            {
                var item = items[original.Id];
                Xunit.Assert.Equal(CollaborationItemStatus.Raised, item.Status);
                Xunit.Assert.Null(item.Resolution);
                Xunit.Assert.Empty(item.AnswerHistory ?? []);
            }
        }

        var output = CaptureConsole(() => GoalBoardCommand.Run(
            ["goals", "--board", "--all"], repository, workspace,
            processSnapshotFactory: () => ProcessCommandLineSnapshot.Empty));
        Xunit.Assert.Contains("attention=2", output, StringComparison.Ordinal);
        await AssertStillOpenAsync();

        Xunit.Assert.True(GoalMonitoringSubscriptionCommand.ReadLifecycleFacts(workspace, goal).HasOpenClarification);
        await AssertStillOpenAsync();
        Xunit.Assert.Contains(goal.Id, GoalRefinementGate.OpenClarificationGoalIds(workspace, [goal.Id]));
        await AssertStillOpenAsync();

        Xunit.Assert.False(GoalRefinementGate.HasOpenClarificationAfterPriorBriefSupersession(workspace, goal));
    }

    [Xunit.Fact]
    public async Task RevisedBriefSupersedesPriorVersionClarificationsInTheEvaluatingTick()
    {
        var (workspace, goal, store) = await ReviseBriefWithOpenClarificationsAsync();
        var before = await store.ListAsync(goal.Id.Value);
        Xunit.Assert.Equal(3, before.Count);
        Xunit.Assert.All(before, item => Xunit.Assert.Equal(CollaborationItemStatus.Raised, item.Status));

        GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(workspace, goal, null, out _);

        var after = (await store.ListAsync(goal.Id.Value)).ToDictionary(item => item.Id);
        foreach (var original in before)
        {
            var item = after[original.Id];
            Xunit.Assert.Equal(CollaborationItemStatus.Resolved, item.Status);
            Xunit.Assert.Contains("item-superseded", item.Resolution!, StringComparison.Ordinal);
            Xunit.Assert.Contains("brief v2", item.Resolution!, StringComparison.Ordinal);
            Xunit.Assert.Equal(item.Resolution, Xunit.Assert.Single(item.AnswerHistory!).Text);
        }
    }

    [Xunit.Fact]
    public async Task RevisedBriefSupersessionLeavesNoStaleEscalationOrAwaitingReason()
    {
        var (workspace, goal, _) = await ReviseBriefWithOpenClarificationsAsync();
        var events = CreateTempDirectory();
        var writer = new GoalLifecycleEventWriter(events);
        writer.AppendGoalCreated(goal.Id, goal.Objective);

        var blocked = GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(
            workspace, goal, writer, out var reason);

        Xunit.Assert.False(blocked);
        Xunit.Assert.Empty(reason);
        Xunit.Assert.False(GoalRefinementGate.HasOpenClarification(workspace, goal));
        Xunit.Assert.DoesNotContain("StaleClarificationDetected",
            await File.ReadAllTextAsync(writer.EventFilePath(goal.Id)), StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task ClarificationRaisedAtOrAfterCurrentBriefCutoffStaysOpenAndPending()
    {
        var (workspace, goal, store) = await ReviseBriefWithOpenClarificationsAsync();
        var cutoff = goal.AuthoritativeBrief.RecordedAt;
        var currentIds = new List<string>();
        foreach (var topic in new[] { "api-version", "retry-policy" })
        {
            var item = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value,
                topic, $"Question: Choose {topic}?", SpecClarificationKey.Build(goal.Id, topic));
            await SetClarificationRaisedAtAsync(workspace, item.Id, cutoff.AddTicks(currentIds.Count));
            currentIds.Add(item.Id);
        }

        Xunit.Assert.True(GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(
            workspace, goal, null, out var reason));
        Xunit.Assert.Contains("2 pending", reason, StringComparison.Ordinal);
        var items = await store.ListAsync(goal.Id.Value);
        Xunit.Assert.Equal(5, items.Count);
        foreach (var item in items)
        {
            var expected = currentIds.Contains(item.Id) ? CollaborationItemStatus.Raised : CollaborationItemStatus.Resolved;
            Xunit.Assert.Equal(expected, item.Status);
        }
    }

    [Xunit.Fact]
    public async Task SpecClarificationSupersessionLeavesDecisionAndVerifyItemsOpenAndReturnsCount()
    {
        var (workspace, goal, store) = await ReviseBriefWithOpenClarificationsAsync();
        var cutoff = goal.AuthoritativeBrief.RecordedAt;
        foreach (var type in new[] { CollaborationItemType.Decision, CollaborationItemType.Verify, CollaborationItemType.Clarification })
        {
            var item = await store.RaiseAsync(type, goal.Id.Value, type.ToString(), "Review scope", $"other:{type}");
            await SetClarificationRaisedAtAsync(workspace, item.Id, cutoff.AddTicks(-1));
        }

        var otherGoal = GoalId.New();
        var peer = await store.RaiseAsync(CollaborationItemType.Clarification, otherGoal.Value,
            "API", "Which API version?", SpecClarificationKey.Build(otherGoal, "api-version"));
        await SetClarificationRaisedAtAsync(workspace, peer.Id, cutoff.AddTicks(-1));

        Xunit.Assert.Equal(3, await store.ResolveOpenSpecClarificationsRaisedBeforeAsync(goal.Id.Value, "superseded", cutoff));
        Xunit.Assert.Equal(0, await store.ResolveOpenSpecClarificationsRaisedBeforeAsync(goal.Id.Value, "retry", cutoff));
        Xunit.Assert.Equal(CollaborationItemStatus.Raised, Xunit.Assert.Single(await store.ListAsync(otherGoal.Value)).Status);
        var items = await store.ListAsync(goal.Id.Value);
        Xunit.Assert.Equal(6, items.Count);
        foreach (var item in items)
        {
            if (SpecClarificationKey.IsSpecClarification(item.CorrelationKey))
                Xunit.Assert.Equal("superseded", item.Resolution);
            else
                Xunit.Assert.Equal(CollaborationItemStatus.Raised, item.Status);
        }
    }

    [Xunit.Fact]
    public async Task StaleClarificationEscalationStillFiresForCurrentVersionResolvedIdentity()
    {
        var (workspace, goal, store) = await ReviseBriefWithOpenClarificationsAsync();
        var events = CreateTempDirectory();
        var writer = new GoalLifecycleEventWriter(events);
        var key = SpecClarificationKey.Build(goal.Id, "api-version");
        const string body = "Question: Which API version?";
        await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value, "API", body, key);
        Xunit.Assert.True(await store.TryResolveAsync(key, "Version 3"));
        var reopened = await store.RaiseAsync(CollaborationItemType.Clarification, goal.Id.Value, "API", body, key);
        await SetClarificationRaisedAtAsync(workspace, reopened.Id, goal.AuthoritativeBrief.RecordedAt);

        Xunit.Assert.True(GoalRefinementGate.TryBuildAwaitingClarificationEscalationReason(
            workspace, goal, writer, out var reason));
        Xunit.Assert.StartsWith("Stale spec clarification detected for goal", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains($"attention dismiss {goal.Id.Value[..8]}", reason, StringComparison.Ordinal);
        Xunit.Assert.Contains("StaleClarificationDetected",
            await File.ReadAllTextAsync(writer.EventFilePath(goal.Id)), StringComparison.Ordinal);
        Xunit.Assert.Equal(reopened.Id, Xunit.Assert.Single(await store.ListAsync(goal.Id.Value),
            item => item.Status == CollaborationItemStatus.Raised).Id);
    }

    // --- Resolve clarification and record precedent ---

    [Xunit.Fact(DisplayName = "GoalRefinementService_resolving_clarification_records_precedent")]
    public async Task ResolvingClarificationRecordsPrecedent()
    {
        var json = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;

        var tempDir = CreateTempDirectory();
        var precedentStore = new SpecRefinerPrecedentStore(Path.Combine(tempDir, "precedents.json"));
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: json,
            precedentStore: precedentStore);

        await service.RefineAsync(kernel, goalId);
        var correlationKey = collab.Items[0].CorrelationKey!;

        var resolved = await service.TryResolveOpenClarificationAsync(correlationKey, "Stripe");

        Xunit.Assert.True(resolved);
        var precedent = await precedentStore.TryGetPrecedentAsync("security");
        Xunit.Assert.NotNull(precedent);
        Xunit.Assert.Equal("Stripe", precedent!.Choice);
        var resolvedItem = Xunit.Assert.Single(collab.Items);
        var authoritativeAnswer = Xunit.Assert.Single(resolvedItem.AnswerHistory!);
        Xunit.Assert.Equal(resolvedItem.Id, precedent.OriginItemId);
        Xunit.Assert.Equal(resolvedItem.GoalId, precedent.OriginGoalId);
        Xunit.Assert.Equal(authoritativeAnswer.Id, precedent.OriginAnswerId);
        Xunit.Assert.Equal(authoritativeAnswer.BriefVersion, precedent.OriginBriefVersion);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_kernel_resolve_falls_back_when_goal_missing")]
    public async Task KernelResolveFallsBackWhenGoalMissing()
    {
        var json = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;

        var tempDir = CreateTempDirectory();
        var precedentStore = new SpecRefinerPrecedentStore(Path.Combine(tempDir, "precedents.json"));
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: json,
            precedentStore: precedentStore);

        await service.RefineAsync(kernel, goalId);
        var correlationKey = collab.Items[0].CorrelationKey!;
        var resolved = false;
        var warningOutput = CaptureConsoleError(() =>
        {
            resolved = service.TryResolveOpenClarificationAsync(
                new AgentOrchestratorKernel(),
                correlationKey,
                "Stripe").GetAwaiter().GetResult();

            Xunit.Assert.True(resolved);
        });

        var resolvedItem = Xunit.Assert.Single(collab.Items);
        Xunit.Assert.Equal(CollaborationItemStatus.Resolved, resolvedItem.Status);
        Xunit.Assert.Equal("Stripe", resolvedItem.Resolution);
        var precedent = await precedentStore.TryGetPrecedentAsync("security");
        Xunit.Assert.NotNull(precedent);
        Xunit.Assert.Equal("Stripe", precedent!.Choice);
        Xunit.Assert.Equal(resolvedItem.Id, precedent.OriginItemId);
        Xunit.Assert.Equal(resolvedItem.AuthoritativeAnswer!.Id, precedent.OriginAnswerId);
        Xunit.Assert.Contains("Warning:", warningOutput, StringComparison.Ordinal);
        Xunit.Assert.Contains(correlationKey, warningOutput, StringComparison.Ordinal);
    }

    // --- Precedent reuse: second goal with same forkKind does not re-ask ---

    [Xunit.Fact(DisplayName = "GoalRefinementService_reuses_precedent_for_same_forkKind")]
    public async Task ReusesPrecedentForSameForkKind()
    {
        var json = """
            ```json
            {
              "behavioralContract": "Integrates with billing again.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;

        var tempDir = CreateTempDirectory();
        var precedentStore = new SpecRefinerPrecedentStore(Path.Combine(tempDir, "precedents.json"));

        // Pre-seed precedent for the same forkKind
        await precedentStore.RecordPrecedentAsync("security", "Stripe", "Resolved previously.", default);

        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: json,
            precedentStore: precedentStore);

        var result = await service.RefineAsync(kernel, goalId);

        // An unlinked precedent without an origin cannot answer the fork.
        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Xunit.Assert.Single(collab.Items);
        var goal = kernel.GetGoal(goalId);
        Xunit.Assert.True(goal.RefinedSpec!.HasOpenQuestions);
        Xunit.Assert.Empty(goal.RefinedSpec.Decisions);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_linked_precedent_with_missing_origin_fails_closed")]
    public async Task LinkedPrecedentWithMissingOriginFailsClosed()
    {
        const string json = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "topicKey": "billing-provider", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;
        var tempDir = CreateTempDirectory();
        var precedentStore = new SpecRefinerPrecedentStore(Path.Combine(tempDir, "precedents.json"));
        await precedentStore.RecordPrecedentAsync(
            "billing-provider",
            "A",
            "Malformed linked guidance.",
            originItemId: "missing-item");
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: json,
            precedentStore: precedentStore);

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        Xunit.Assert.Empty(result.Spec.Decisions);
        Xunit.Assert.Single(collab.Items);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_superseded_answer_is_authoritative_for_matching_later_fork")]
    public async Task SupersededAnswerIsAuthoritativeForMatchingLaterFork()
    {
        const string matchingJson = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "topicKey": "billing-provider", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;
        const string differentTopicJson = """
            ```json
            {
              "behavioralContract": "Integrates with shipping.",
              "acceptanceCriteria": ["Shipment created"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "topicKey": "shipping-provider", "refinerConfidence": "low", "blastRadius": "high", "question": "UPS or FedEx?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;

        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([
            new FakeSmokeProvider(text: matchingJson, providerName: "fake-refiner")
        ]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var firstGoal = kernel.CreateGoal("Choose a billing provider");
        var service = CreateWorkspaceService(workspace, providers);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);

        await service.RefineAsync(kernel, firstGoal.Id);
        var firstItem = Xunit.Assert.Single(await store.ListAsync(firstGoal.Id.Value));
        Xunit.Assert.True(await service.TryResolveOpenClarificationAsync(firstItem.CorrelationKey!, "A"));
        var superseded = await store.SupersedeClarificationAsync(
            firstGoal.Id.Value,
            firstItem.Id,
            "B",
            HumanInputAnswerOrigin.Operator,
            firstGoal.AuthoritativeBrief.Version);

        var secondGoal = kernel.CreateGoal("Choose the same billing provider again");
        var matchingResult = await service.RefineAsync(kernel, secondGoal.Id);
        var matchingDecision = Xunit.Assert.Single(matchingResult.Spec.Decisions);

        Xunit.Assert.Equal("B", matchingDecision.Choice);
        Xunit.Assert.Equal("B", superseded.AuthoritativeAnswer!.Text);
        Xunit.Assert.Contains(superseded.Id, matchingDecision.Rationale, StringComparison.Ordinal);
        Xunit.Assert.Contains(superseded.AuthoritativeAnswer.Id, matchingDecision.Rationale, StringComparison.Ordinal);
        var firstAnswer = Xunit.Assert.Single(superseded.AnswerHistory!, answer => answer.Text == "A");
        Xunit.Assert.True(firstAnswer.IsRetracted);
        Xunit.Assert.NotNull(firstAnswer.SupersededByAnswerId);

        await new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath)
            .RecordPrecedentAsync(
                "billing-provider",
                "A",
                "Legacy snapshot restored during rollback.");
        var rollbackGoal = kernel.CreateGoal("Choose the billing provider after snapshot rollback");
        var rollbackResult = await service.RefineAsync(kernel, rollbackGoal.Id);
        var rollbackDecision = Xunit.Assert.Single(rollbackResult.Spec.Decisions);
        Xunit.Assert.Equal("B", rollbackDecision.Choice);
        Xunit.Assert.Contains(
            superseded.AuthoritativeAnswer.Id,
            rollbackDecision.Rationale,
            StringComparison.Ordinal);

        var differentProviders = new InMemoryModelProviderRegistry([
            new FakeSmokeProvider(text: differentTopicJson, providerName: "fake-refiner")
        ]);
        var thirdGoal = kernel.CreateGoal("Choose a shipping provider");
        var differentResult = await CreateWorkspaceService(workspace, differentProviders)
            .RefineAsync(kernel, thirdGoal.Id);

        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, differentResult.Outcome);
        Xunit.Assert.Empty(differentResult.Spec.Decisions);
        Xunit.Assert.Single(await store.ListAsync(thirdGoal.Id.Value));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_linked_precedent_remains_applicable_after_origin_brief_revision")]
    public async Task LinkedPrecedentRemainsApplicableAfterOriginBriefRevision()
    {
        const string matchingJson = """
            ```json
            {
              "behavioralContract": "Integrates with billing.",
              "acceptanceCriteria": ["Charge applied"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "topicKey": "billing-provider", "refinerConfidence": "low", "blastRadius": "high", "question": "Stripe or Paddle?", "choice": "", "rationale": "No prior art."}]
            }
            ```
            """;
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([
            new FakeSmokeProvider(text: matchingJson, providerName: "fake-refiner")
        ]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var originGoal = kernel.CreateGoal("Choose a billing provider.");
        var service = CreateWorkspaceService(workspace, providers);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);

        await service.RefineAsync(kernel, originGoal.Id);
        var originItem = Xunit.Assert.Single(await store.ListAsync(originGoal.Id.Value));
        Xunit.Assert.True(await service.TryResolveOpenClarificationAsync(
            kernel,
            originItem.CorrelationKey!,
            "A"));
        var authoritativeAnswer = Xunit.Assert.Single(
            await store.ListAsync(originGoal.Id.Value)).AuthoritativeAnswer;
        Xunit.Assert.NotNull(authoritativeAnswer);
        kernel.ReviseGoalBrief(
            originGoal.Id,
            "Choose a billing provider under the revised compliance constraints.",
            "Clarify the compliance basis without replacing the provider answer.");
        var laterGoal = kernel.CreateGoal("Choose the same billing provider again.");

        var result = await service.RefineAsync(kernel, laterGoal.Id);

        var decision = Xunit.Assert.Single(result.Spec.Decisions);
        Xunit.Assert.Equal(2, originGoal.AuthoritativeBrief.Version);
        Xunit.Assert.Equal(1, authoritativeAnswer.BriefVersion);
        Xunit.Assert.Equal("A", decision.Choice);
        Xunit.Assert.Contains("brief: 1", decision.Rationale, StringComparison.Ordinal);
        Xunit.Assert.Empty(await store.ListAsync(laterGoal.Id.Value));
    }

    // --- HasOpenClarification static helper ---

    [Xunit.Fact(DisplayName = "HasOpenClarification_true_when_raised_clarification_item_exists")]
    public void HasOpenClarificationTrueWhenRaisedClarificationItemExists()
    {
        var items = new[]
        {
            new CollaborationItem(
                "id1", CollaborationItemType.Clarification, "goal-1",
                CollaborationItemStatus.Raised, "Q?", "body",
                "spec-clarification:abc:external-contract:xyz", DateTimeOffset.UtcNow, null, null)
        };

        Xunit.Assert.True(GoalRefinementService.HasOpenClarification(items));
    }

    [Xunit.Fact(DisplayName = "HasOpenClarification_false_when_clarification_is_resolved")]
    public void HasOpenClarificationFalseWhenClarificationResolved()
    {
        var items = new[]
        {
            new CollaborationItem(
                "id1", CollaborationItemType.Clarification, "goal-1",
                CollaborationItemStatus.Resolved, "Q?", "body",
                "spec-clarification:abc:external-contract:xyz", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "answer")
        };

        Xunit.Assert.False(GoalRefinementService.HasOpenClarification(items));
    }

    [Xunit.Fact(DisplayName = "HasOpenClarification_true_when_clarification_is_delivered_but_unresolved")]
    public void HasOpenClarificationTrueWhenClarificationDeliveredButUnresolved()
    {
        var items = new[]
        {
            new CollaborationItem(
                "id1", CollaborationItemType.Clarification, "goal-1",
                CollaborationItemStatus.Delivered, "Q?", "body",
                "spec-clarification:abc:external-contract:xyz", DateTimeOffset.UtcNow, null, null)
        };

        Xunit.Assert.True(GoalRefinementService.HasOpenClarification(items));
    }

    [Xunit.Fact(DisplayName = "HasOpenClarification_false_when_no_items")]
    public void HasOpenClarificationFalseWhenNoItems()
    {
        Xunit.Assert.False(GoalRefinementService.HasOpenClarification([]));
    }

    [Xunit.Fact(DisplayName = "HasOpenClarification_false_when_raised_item_has_non_spec_clarification_key")]
    public void HasOpenClarificationFalseWhenRaisedItemHasNonSpecClarificationKey()
    {
        var items = new[]
        {
            new CollaborationItem(
                "id1", CollaborationItemType.Clarification, "goal-1",
                CollaborationItemStatus.Raised, "Q?", "body",
                "inbox-landing-abc", DateTimeOffset.UtcNow, null, null)
        };

        Xunit.Assert.False(GoalRefinementService.HasOpenClarification(items));
    }

    // --- SpecRefinerPlanner.Parse ---

    [Xunit.Fact(DisplayName = "SpecRefinerPlanner_Parse_valid_fenced_json_returns_structured_output")]
    public void ParseValidFencedJsonReturnsStructuredOutput()
    {
        var json = """
            ```json
            {
              "behavioralContract": "The API returns goal status.",
              "acceptanceCriteria": ["GET /goals/{id} returns 200", "404 for unknown"],
              "verificationClass": "TestVerifiable",
              "decisions": [{"question": "HTTP method?", "choice": "GET", "rationale": "Idempotent."}],
              "forks": [{"kind": "observable-behavior", "refinerConfidence": "high", "blastRadius": "low", "question": "HTTP method?", "choice": "GET", "rationale": "Idempotent."}]
            }
            ```
            """;

        var output = SpecRefinerPlanner.Parse(json);

        Xunit.Assert.True(output.IsValid);
        Xunit.Assert.Equal("The API returns goal status.", output.BehavioralContract);
        Xunit.Assert.Equal(2, output.AcceptanceCriteria.Count);
        Xunit.Assert.Equal(VerificationClass.TestVerifiable, output.VerificationClass);
        Xunit.Assert.Single(output.Decisions);
        Xunit.Assert.Equal("GET", output.Decisions[0].Choice);
        Xunit.Assert.Single(output.Forks);
        Xunit.Assert.Equal("observable-behavior", output.Forks[0].Kind);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_preserves_declared_acceptance_criteria_exactly")]
    public async Task GoalRefinementServicePreservesDeclaredAcceptanceCriteriaExactly()
    {
        var objective = """
            Implement the reviewer validation change.

            ## Acceptance
            1. A reviewer superset is accepted.
            2. Extra attestations are recorded as informational.
            3. Every declared criterion is registered.
            4. The conductor reports the task failure reason.

            Target files/scopes:
            Scope confidence: unknown
            Includes:
            - none
            Exclusions:
            - none

            Verification:
            - Run the focused refinement test.
            - Inspect the rendered Planner brief.
            """;
        var response = """
            ```json
            {
              "behavioralContract": "Reviewer validation accepts diligent supersets.",
              "acceptanceCriteria": [
                "none",
                "",
                " none ",
                "Run the focused refinement test.",
                "Inspect the rendered Planner brief."
              ],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            ```
            """;
        var (service, kernel, goalId, _) = BuildScenario(responseJson: response, objective: objective);

        var result = await service.RefineAsync(kernel, goalId);

        string[] declaredCriteria =
        [
            "A reviewer superset is accepted.",
            "Extra attestations are recorded as informational.",
            "Every declared criterion is registered.",
            "The conductor reports the task failure reason."
        ];
        var persistedCriteria = kernel.GetGoal(goalId).RefinedSpec!.AcceptanceCriteria;
        Xunit.Assert.Equal(declaredCriteria, result.Spec.AcceptanceCriteria);
        Xunit.Assert.Equal(declaredCriteria, persistedCriteria);
        Xunit.Assert.DoesNotContain(persistedCriteria, string.IsNullOrWhiteSpace);
        Xunit.Assert.DoesNotContain(
            persistedCriteria,
            criterion => string.Equals(criterion.Trim(), "none", StringComparison.OrdinalIgnoreCase));

        var planner = kernel.GetGoal(goalId).Tasks.First(task => task.RequiredRole == AgentRole.Planner);
        var brief = kernel.BuildTaskBrief(goalId, planner.Id).Content;
        Xunit.Assert.Equal(
            declaredCriteria.Select((criterion, index) => $"{index + 1}. {criterion}"),
            ExtractRenderedAcceptanceCriteria(brief));

        var contractRoot = CreateTempDirectory();
        File.WriteAllText(Path.Combine(contractRoot, "seed.txt"), "seed");
        var completePlan = WorkerDispatchTestSupport.PlannerContractPlanFixture().Replace(
            "## Target seams and symbols",
            """
            2. Map the second acceptance criterion to the same concrete source, ownership, edge-contract, and verification sections below.
            3. Map the third acceptance criterion to the same concrete source, ownership, edge-contract, and verification sections below.
            4. Map the fourth acceptance criterion to the same concrete source, ownership, edge-contract, and verification sections below.

            ## Target seams and symbols
            """,
            StringComparison.Ordinal);
        var contractResult = PlannerOutputContract.Resolve(
            completePlan,
            string.Empty,
            contractRoot,
            acceptanceCriteria: persistedCriteria);
        Xunit.Assert.True(contractResult.Succeeded, contractResult.Diagnostic);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_deduplicates_refiner_criteria_when_none_are_declared")]
    public async Task GoalRefinementServiceDeduplicatesRefinerCriteriaWhenNoneAreDeclared()
    {
        var response = """
            ```json
            {
              "behavioralContract": "Add deterministic benchmark support.",
              "acceptanceCriteria": [
                "The benchmark result is deterministic.",
                "THE BENCHMARK RESULT IS DETERMINISTIC.",
                "The focused benchmark test passes."
              ],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            ```
            """;
        var (service, kernel, goalId, _) = BuildScenario(
            responseJson: response,
            objective: "Add deterministic benchmark support.");

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(
            [
                "The benchmark result is deterministic.",
                "The focused benchmark test passes."
            ],
            result.Spec.AcceptanceCriteria);
    }

    [Xunit.Fact(DisplayName = "SpecRefinerPlanner_Parse_RealWorldDependent_verificationClass_parsed")]
    public void ParseRealWorldDependentVerificationClassParsed()
    {
        var json = """
            ```json
            {
              "behavioralContract": "Deploys to production.",
              "acceptanceCriteria": [],
              "verificationClass": "RealWorldDependent",
              "decisions": [],
              "forks": []
            }
            ```
            """;

        var output = SpecRefinerPlanner.Parse(json);

        Xunit.Assert.True(output.IsValid);
        Xunit.Assert.Equal(VerificationClass.RealWorldDependent, output.VerificationClass);
    }

    [Xunit.Fact(DisplayName = "SpecRefinerPlanner_Parse_missing_behavioralContract_returns_invalid")]
    public void ParseMissingBehavioralContractReturnsInvalid()
    {
        var json = """
            ```json
            {"acceptanceCriteria": [], "verificationClass": "TestVerifiable", "decisions": [], "forks": []}
            ```
            """;

        var output = SpecRefinerPlanner.Parse(json);

        Xunit.Assert.False(output.IsValid);
        Xunit.Assert.NotEmpty(output.ValidationErrors);
    }

    [Xunit.Fact(DisplayName = "SpecRefinerPlanner_Parse_empty_string_returns_invalid")]
    public void ParseEmptyStringReturnsInvalid()
    {
        Xunit.Assert.False(SpecRefinerPlanner.Parse(string.Empty).IsValid);
    }

    [Xunit.Fact(DisplayName = "SubscriptionCliCompleter_claude_completion_uses_direct_mode_and_stdout_can_parse")]
    public async Task SubscriptionCliCompleterClaudeCompletionUsesDirectModeAndStdoutCanParse()
    {
        string? capturedCommand = null;
        string? capturedPrompt = null;
        Task<string> FakeRunner(string command, string workingDirectory, CancellationToken cancellationToken)
        {
            capturedCommand = command;
            capturedPrompt = File.ReadAllText(Path.Combine(workingDirectory, "spec-refiner-prompt.md"));
            return Task.FromResult("""
                ```json
                {
                  "behavioralContract": "Use subscription CLI for spec refinement and ask about ambiguous auth identity.",
                  "acceptanceCriteria": ["CLI stdout is parsed", "Operator chooses the auth identity source"],
                  "verificationClass": "TestVerifiable",
                  "decisions": [],
                  "forks": [
                    {
                      "question": "Which auth identity source should operators use?",
                      "options": ["single shared key", "per-operator keys", "Discord identity"],
                      "recommended": "per-operator keys",
                      "disposition": "ASK"
                    }
                  ]
                }
                ```
                """);
        }

        var completer = new SubscriptionCliCompleter(
            "claude --model {subscriptionModelName} --permission-mode {permissionMode} --sandbox {sandboxMode} --cwd {workingDirectory} -p (Get-Content -Raw {promptPath}) -c reasoning={subscriptionReasoningEffort}",
            "claude-cli",
            "claude-sonnet-4-6",
            null,
            FakeRunner);

        var stdout = await completer.CompleteAsync(
            SpecRefinerPlanner.BuildPrompt("Refine this goal"),
            "spec-refiner-prompt.md",
            default);
        var output = SpecRefinerPlanner.Parse(stdout);

        Xunit.Assert.True(output.IsValid);
        Xunit.Assert.Equal("Use subscription CLI for spec refinement and ask about ambiguous auth identity.", output.BehavioralContract);
        Xunit.Assert.Single(output.Forks);
        Xunit.Assert.Equal("Which auth identity source should operators use?", output.Forks[0].Question);
        Xunit.Assert.Contains("Refine this goal", capturedPrompt!);
        Xunit.Assert.Contains("--model 'claude-sonnet-4-6'", capturedCommand!);
        Xunit.Assert.False(capturedCommand!.Contains("--permission-mode 'plan'", StringComparison.Ordinal));
        Xunit.Assert.True(capturedCommand.Contains("--permission-mode 'default'", StringComparison.Ordinal));
        Xunit.Assert.Contains("--sandbox 'read-only'", capturedCommand!);
        Xunit.Assert.Contains("reasoning='high'", capturedCommand!);
    }

    [Xunit.Fact(DisplayName = "SubscriptionCliCompleter_codex_completion_keeps_readonly_sandbox")]
    public async Task SubscriptionCliCompleterCodexCompletionKeepsReadonlySandbox()
    {
        string? capturedCommand = null;
        Task<string> FakeRunner(string command, string workingDirectory, CancellationToken cancellationToken)
        {
            capturedCommand = command;
            return Task.FromResult("{}");
        }

        var completer = new SubscriptionCliCompleter(
            "codex exec --model {subscriptionModelName} -c model_reasoning_effort={subscriptionReasoningEffort} --sandbox {sandboxMode} --cd {workingDirectory} (Get-Content -Raw {promptPath})",
            "codex-cli",
            AgentCatalog.OpenAiSubscriptionModelAlias,
            "medium",
            FakeRunner);

        await completer.CompleteAsync("Return JSON", "codex-prompt.md", default);

        Xunit.Assert.True(capturedCommand is not null);
        Xunit.Assert.True(capturedCommand!.Contains($"--model '{AgentCatalog.OpenAiSubscriptionModelAlias}'", StringComparison.Ordinal));
        Xunit.Assert.True(capturedCommand.Contains("--sandbox 'read-only'", StringComparison.Ordinal));
        Xunit.Assert.True(capturedCommand.Contains("model_reasoning_effort='medium'", StringComparison.Ordinal));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_uses_subscription_cli_when_binding_has_subscription")]
    public async Task GoalRefinementServiceUsesSubscriptionCliWhenBindingHasSubscription()
    {
        const string response = """
            ```json
            {
              "behavioralContract": "Subscription CLI refined the goal.",
              "acceptanceCriteria": ["No API provider is required"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": []
            }
            ```
            """;
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.Capable,
                new ModelProfile("missing-api-provider", "unused-api-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Subscription: new SubscriptionLaunchProfile("claude-cli", "claude-sonnet-4-6"))
        ]);
        var profiles = new WorkerProfileCatalog([
            new WorkerProfile("claude-cli", "claude --model {subscriptionModelName} --permission-mode {permissionMode} -p (Get-Content -Raw {promptPath})")
        ]);
        var (service, kernel, goalId, _) = BuildScenario(
            catalog,
            workerProfiles: profiles,
            subscriptionCompleterFactory: sub => new SubscriptionCliCompleter(
                profiles.GetRequired(sub.WorkerProfileName).CommandTemplate,
                sub.WorkerProfileName,
                sub.ModelAlias ?? string.Empty,
                sub.ReasoningEffort,
                (_, _, _) => Task.FromResult(response)));

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Xunit.Assert.Equal(RefinementDisposition.Completed, result.Disposition);
        var receipt = GoalRefinementGate.BuildPolicyReceipt(result);
        Xunit.Assert.Contains("outcome=completed", receipt, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("reason_code=", receipt, StringComparison.Ordinal);
        var recordedGoal = kernel.GetGoal(goalId);
        Xunit.Assert.Equal("Subscription CLI refined the goal.", recordedGoal.RefinedSpec!.BehavioralContract);
        var rawDecision = Xunit.Assert.Single(recordedGoal.Timeline.Where(evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.StartsWith("Spec refiner raw output: ", StringComparison.Ordinal)));
        var rawPath = rawDecision.Message["Spec refiner raw output: ".Length..];
        Xunit.Assert.Equal(response, await File.ReadAllTextAsync(rawPath));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_subscription_timeout_records_fallback_reason_and_invocation")]
    public async Task GoalRefinementServiceSubscriptionTimeoutRecordsFallbackReasonAndInvocation()
    {
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.Capable,
                new ModelProfile("unused-api", "unused-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Subscription: new SubscriptionLaunchProfile("codex-cli", "gpt-test", "medium"))
        ]);
        var profiles = new WorkerProfileCatalog([
            new WorkerProfile("codex-cli", "codex exec --model {subscriptionModelName} {promptPath}")
        ]);
        var (service, kernel, goalId, _) = BuildScenario(
            catalog,
            workerProfiles: profiles,
            subscriptionCompleterFactory: sub => new SubscriptionCliCompleter(
                profiles.GetRequired(sub.WorkerProfileName).CommandTemplate,
                sub.WorkerProfileName,
                sub.ModelAlias ?? string.Empty,
                sub.ReasoningEffort,
                async (_, _, cancellationToken) =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return string.Empty;
                }),
            subscriptionTimeout: TimeSpan.FromMilliseconds(25));

        var result = await service.RefineAsync(kernel, goalId);
        var receipt = GoalRefinementGate.BuildPolicyReceipt(result);

        Xunit.Assert.Equal(RefinementDisposition.Fallback, result.Disposition);
        Xunit.Assert.Equal("subscription-timeout", result.Failure!.ReasonCode);
        Xunit.Assert.True(result.Invocation.PromptCharacterCount > 0);
        Xunit.Assert.True(result.Invocation.PromptUtf8ByteCount >= result.Invocation.PromptCharacterCount);
        Xunit.Assert.Equal("OpenAICodexCli", result.Invocation.ProviderKind);
        Xunit.Assert.Equal("codex-cli", result.Invocation.WorkerProfile);
        Xunit.Assert.Equal("gpt-test", result.Invocation.Model);
        Xunit.Assert.Equal("medium", result.Invocation.ReasoningEffort);
        Xunit.Assert.Contains("outcome=fallback", receipt, StringComparison.Ordinal);
        Xunit.Assert.Contains("reason_code=subscription-timeout", receipt, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_selects_subscription_refiner_binding_by_identity_when_not_first")]
    public async Task GoalRefinementServiceSelectsSubscriptionRefinerBindingByIdentityWhenNotFirst()
    {
        var catalog = new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.Capable,
                new ModelProfile("missing-api-provider", "wrong-api-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: "wrong-refiner",
                Subscription: new SubscriptionLaunchProfile("claude-cli", "claude-sonnet-4-6")),
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.Capable,
                new ModelProfile("missing-api-provider", "intended-api-model", ModelCapability.Text, SubscriptionMode.ApiKey),
                Name: ModelFunctionPurposes.SpecRefiner,
                Subscription: new SubscriptionLaunchProfile("codex-cli", AgentCatalog.OpenAiSubscriptionModelAlias, "medium"))
        ]);
        var profiles = new WorkerProfileCatalog([
            new WorkerProfile("claude-cli", "claude --model {subscriptionModelName} --permission-mode {permissionMode} -p (Get-Content -Raw {promptPath})"),
            new WorkerProfile("codex-cli", "codex exec --model {subscriptionModelName} -c model_reasoning_effort={subscriptionReasoningEffort} --sandbox {sandboxMode} --cd {workingDirectory} (Get-Content -Raw {promptPath})")
        ]);
        SubscriptionLaunchProfile? capturedSubscription = null;
        string? capturedCommand = null;
        var (service, kernel, goalId, _) = BuildScenario(
            catalog,
            workerProfiles: profiles,
            subscriptionCompleterFactory: sub =>
            {
                capturedSubscription = sub;
                return new SubscriptionCliCompleter(
                    profiles.GetRequired(sub.WorkerProfileName).CommandTemplate,
                    sub.WorkerProfileName,
                    sub.ModelAlias ?? string.Empty,
                    sub.ReasoningEffort,
                    (command, _, _) =>
                    {
                        capturedCommand = command;
                        return Task.FromResult("""
                            ```json
                            {
                              "behavioralContract": "The typed subscription refiner was used.",
                              "acceptanceCriteria": ["Selected by binding identity"],
                              "verificationClass": "TestVerifiable",
                              "decisions": [],
                              "forks": []
                            }
                            ```
                            """);
                    });
            });

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, result.Outcome);
        Xunit.Assert.NotNull(capturedSubscription);
        var provider = WorkerProviderCatalog.Default().ResolveProfile(capturedSubscription!.WorkerProfileName);
        Xunit.Assert.Equal(ProviderKind.OpenAICodexCli, provider.Identity.Kind);
        Xunit.Assert.True(capturedCommand is not null);
        Xunit.Assert.Contains($"--model '{AgentCatalog.OpenAiSubscriptionModelAlias}'", capturedCommand!);
        Xunit.Assert.Equal("The typed subscription refiner was used.", kernel.GetGoal(goalId).RefinedSpec!.BehavioralContract);
    }

    // --- SpecRefinerPlanner.ClassifyFork ---

    [Xunit.Fact(DisplayName = "ClassifyFork_ordinary_low_confidence_high_blast_radius_returns_Decide")]
    public void ClassifyForkOrdinaryLowConfidenceHighBlastReturnsDecide()
    {
        var fork = new SpecRefinementFork("external-contract", "low", "high", "Which API?", "", "Unclear.");

        Xunit.Assert.Equal(SpecForkDisposition.Decide, SpecRefinerPlanner.ClassifyFork(fork));
    }

    [Xunit.Fact(DisplayName = "ClassifyFork_med_confidence_high_blast_radius_non_high_stakes_returns_Decide")]
    public void ClassifyForkMedConfidenceHighBlastNonHighStakesReturnsDecide()
    {
        var fork = new SpecRefinementFork("other", "med", "high", "Which API?", "REST", "Standard.");

        Xunit.Assert.Equal(SpecForkDisposition.Decide, SpecRefinerPlanner.ClassifyFork(fork));
    }

    [Xunit.Fact(DisplayName = "ClassifyFork_ordinary_fork_decides_under_Conservative_and_full_auto")]
    public void ClassifyForkOrdinaryForkDecidesUnderConservativeAndFullAuto()
    {
        var fork = new SpecRefinementFork("external-contract", "med", "high", "Which API?", "REST", "Standard.");
        var fullAuto = ConductorAutonomyPolicy.Permissive with { Name = "full-auto" };

        Xunit.Assert.Equal(SpecForkDisposition.Decide, SpecRefinerPlanner.ClassifyFork(fork, ConductorAutonomyPolicy.Conservative));
        Xunit.Assert.Equal(SpecForkDisposition.Decide, SpecRefinerPlanner.ClassifyFork(fork, fullAuto));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementService_ordinary_fork_decides_under_Conservative_and_full_auto")]
    public async Task GoalRefinementServiceOrdinaryForkDecidesUnderConservativeAndFullAuto()
    {
        var json = """
            ```json
            {
              "behavioralContract": "The system integrates with an external API.",
              "acceptanceCriteria": ["Endpoint responds correctly"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "external-contract", "refinerConfidence": "med", "blastRadius": "high", "question": "Which API version to target?", "choice": "REST v2", "rationale": "Likely current default."}]
            }
            ```
            """;
        var conservative = BuildScenario(responseJson: json);
        var fullAuto = BuildScenario(responseJson: json);

        var conservativeResult = await conservative.Service.RefineAsync(
            conservative.Kernel,
            conservative.GoalId,
            ConductorAutonomyPolicy.Conservative);
        var fullAutoResult = await fullAuto.Service.RefineAsync(
            fullAuto.Kernel,
            fullAuto.GoalId,
            ConductorAutonomyPolicy.Permissive with { Name = "full-auto" });

        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, conservativeResult.Outcome);
        Xunit.Assert.Empty(conservative.Collaboration.Items);
        Xunit.Assert.Equal("REST v2", Xunit.Assert.Single(conservativeResult.Spec.Decisions).Choice);
        Xunit.Assert.Equal(RefinementOutcome.AutoRefined, fullAutoResult.Outcome);
        Xunit.Assert.Empty(fullAuto.Collaboration.Items);
        Xunit.Assert.Equal("REST v2", fullAuto.Kernel.GetGoal(fullAuto.GoalId).RefinedSpec!.Decisions.Single().Choice);
    }

    [Xunit.Fact(DisplayName = "ClassifyFork_low_confidence_low_blast_radius_returns_Decide")]
    public void ClassifyForkLowConfidenceLowBlastReturnsDecide()
    {
        var fork = new SpecRefinementFork("other", "low", "low", "Variable name?", "goalId", "Convention.");

        Xunit.Assert.Equal(SpecForkDisposition.Decide, SpecRefinerPlanner.ClassifyFork(fork));
    }

    [Xunit.Fact(DisplayName = "GoalRefinementGate_ask_fork_blocks_dispatch_until_collaboration_resolved")]
    public async Task GoalRefinementGateAskForkBlocksDispatchUntilResolved()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var json = """
            ```json
            {
              "behavioralContract": "Integrates with an external API.",
              "acceptanceCriteria": ["Endpoint responds correctly"],
              "verificationClass": "TestVerifiable",
              "decisions": [],
              "forks": [{"kind": "security", "refinerConfidence": "low", "blastRadius": "high", "question": "Which API version to target?", "choice": "", "rationale": "Unclear from objective."}]
            }
            ```
            """;
        var provider = new FakeSmokeProvider(text: json, providerName: "fake-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Integrate API with unspecified version",
            workspace,
            providers);
        await CreateWorkspaceService(workspace, providers).RefineAsync(kernel, goal.Id);
        _ = CreateMigratedStateRepository(workspace.SqliteStatePath);

        Xunit.Assert.True(GoalRefinementGate.HasOpenClarification(workspace, goal));
        var blocked = Xunit.Assert.ThrowsAny<InvalidOperationException>(
            () => new GoalDispatchOperations().SubscriptionDispatchReadyTasks(
                kernel,
                workspace,
                goal,
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                providers));
        Xunit.Assert.Contains("Resolve spec clarification", blocked.Message);

        var item = (await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).ListAsync(goal.Id.Value))
            .Single();
        var resolved = await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory)
            .TryResolveAsync(item.CorrelationKey!, "Use v2.");

        Xunit.Assert.True(resolved);
        Xunit.Assert.False(GoalRefinementGate.HasOpenClarification(workspace, goal));
        var readiness = GoalRefinementGate.Evaluate(
            goal,
            outboxState: null,
            new GoalRefinementClarificationFacts(
                await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).ListAsync(goal.Id.Value)));
        Xunit.Assert.Equal(GoalRefinementReadiness.RepairRequired, readiness.Readiness);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementGate_bulk_open_clarification_matches_per_goal_helper")]
    public async Task GoalRefinementGateBulkOpenClarificationMatchesPerGoalHelper()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var openGoal = kernel.CreateGoal("Needs operator decision");
        var resolvedGoal = kernel.CreateGoal("Resolved operator decision");
        var missingGoal = kernel.CreateGoal("No clarification");
        var unrelatedGoal = kernel.CreateGoal("Outside current run");
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);

        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            openGoal.Id.Value,
            "open",
            "body",
            $"spec-clarification:{openGoal.Id.Value}:open");
        var resolvedItem = await store.RaiseAsync(
            CollaborationItemType.Clarification,
            resolvedGoal.Id.Value,
            "resolved",
            "body",
            $"spec-clarification:{resolvedGoal.Id.Value}:resolved");
        await store.TryResolveAsync(resolvedItem.CorrelationKey!, "done");
        await store.RaiseAsync(
            CollaborationItemType.Clarification,
            unrelatedGoal.Id.Value,
            "unrelated",
            "body",
            $"spec-clarification:{unrelatedGoal.Id.Value}:unrelated");

        var bulk = GoalRefinementGate.OpenClarificationGoalIds(
            workspace,
            [openGoal.Id, resolvedGoal.Id, missingGoal.Id]);

        Xunit.Assert.Equal(GoalRefinementGate.HasOpenClarification(workspace, openGoal), bulk.Contains(openGoal.Id));
        Xunit.Assert.Equal(GoalRefinementGate.HasOpenClarification(workspace, resolvedGoal), bulk.Contains(resolvedGoal.Id));
        Xunit.Assert.Equal(GoalRefinementGate.HasOpenClarification(workspace, missingGoal), bulk.Contains(missingGoal.Id));
        Xunit.Assert.DoesNotContain(unrelatedGoal.Id, bulk);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementGate_is_idempotent_for_refined_goal")]
    public async Task GoalRefinementGateIsIdempotentForRefinedGoal()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new FakeSmokeProvider(text: "{} ", providerName: "fake-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Do one thing");

        await CreateWorkspaceService(workspace, providers).RefineAsync(kernel, goal.Id);
        var first = GoalRefinementGate.Evaluate(goal, null, new GoalRefinementClarificationFacts([]));
        var second = GoalRefinementGate.Evaluate(goal, null, new GoalRefinementClarificationFacts([]));

        Xunit.Assert.Equal(GoalRefinementReadiness.Ready, first.Readiness);
        Xunit.Assert.Equal(first, second);
    }

    [Xunit.Fact(DisplayName = "GoalRefinementGate_records_distinct_countable_fallback_receipt")]
    public async Task GoalRefinementGateRecordsDistinctCountableFallbackReceipt()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var providers = new InMemoryModelProviderRegistry([]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("missing-provider", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Refine one objective");

        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    true,
                    true,
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)[GoalRefinementWorkCoordinator.CreateMessage(goal.Id)]));
            });
        _ = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        kernel = await repository.LoadAsync();

        var receipt = Xunit.Assert.Single(kernel.GetTimeline(goal.Id).Where(evt =>
            evt.Kind == ProgressKind.GoalPolicyDecision &&
            evt.Message.StartsWith("spec_refinement outcome=fallback", StringComparison.Ordinal)));
        Xunit.Assert.Contains("outcome=fallback", receipt.Message, StringComparison.Ordinal);
        Xunit.Assert.Contains("reason_code=provider-unavailable", receipt.Message, StringComparison.Ordinal);
    }

    // --- Answer-back: a store-only resolution (the listener path) is synced into the spec by the gate ---

    [Xunit.Fact(DisplayName = "Spec_consumer_guard_syncs_store_resolved_answer_into_spec_and_resumes")]
    public async Task SpecConsumerGuardSyncsStoreResolvedAnswerIntoSpecAndResumes()
    {
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new CountingResponseModelProvider(
            "fake-refiner",
            """
                ```json
                {"behavioralContract":"Integrate billing.","acceptanceCriteria":["works"],"verificationClass":"TestVerifiable","decisions":[],"forks":[{"kind":"security","refinerConfidence":"low","blastRadius":"high","question":"Which API version?","choice":"","rationale":"unspecified"}]}
                ```
                """);
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel, AgentCatalog.Default().Agents, "Integrate API with unspecified version", workspace, providers);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    true,
                    true,
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)[GoalRefinementWorkCoordinator.CreateMessage(goal.Id)]));
            });
        var initial = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.True(initial.Attached);
        Xunit.Assert.Equal(1, provider.InvocationCount);
        kernel = await repository.LoadAsync();
        goal = kernel.GetGoal(goal.Id);

        // Refinement raised a clarification: goal is awaiting and the spec has an open question.
        Xunit.Assert.True(GoalRefinementGate.HasOpenClarification(workspace, goal));
        Xunit.Assert.True(kernel.GetGoal(goal.Id).RefinedSpec!.HasOpenQuestions);

        // Listener path: resolve in the collaboration store ONLY (no kernel / no write lock).
        var item = (await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).ListAsync(goal.Id.Value)).Single();
        await CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory).TryResolveAsync(item.CorrelationKey!, "v2");
        Xunit.Assert.False(GoalRefinementGate.HasOpenClarification(workspace, goal));

        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
            new GoalRefinementWorkLaunchResult(false, null, "test-launch-suppressed");
        try
        {
            var pending = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel,
                    workspace,
                    providers,
                    kernel.GetGoal(goal.Id)));
            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", pending.Message, StringComparison.Ordinal);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }
        Xunit.Assert.Equal(1, provider.InvocationCount);
        Xunit.Assert.Equal(
            OrchestratorStateOutboxStatus.Pending,
            (await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id)))!.Status);

        var synchronized = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.True(synchronized.Attached);
        Xunit.Assert.Equal(1, provider.InvocationCount);
        var synced = (await repository.LoadAsync()).GetGoal(goal.Id).RefinedSpec!;
        Xunit.Assert.False(synced.HasOpenQuestions);
        Xunit.Assert.Contains(synced.Decisions, decision => decision.Choice == "v2");
        Xunit.Assert.Contains(synced.ClarificationAnswerHistory, answer => answer.Text == "v2");
    }

    [Xunit.Fact(DisplayName = "SubscriptionCliCompleter_BuildStartInfo_uses_utf8_stdio_encoding")]
    public void SubscriptionCliCompleterBuildStartInfoUsesUtf8StdioEncoding()
    {
        var startInfo = SubscriptionCliCompleter.BuildStartInfo("claude -p prompt", CreateTempDirectory());

        Xunit.Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardOutputEncoding);
        Xunit.Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardErrorEncoding);
    }

    [Xunit.Fact]
    public async Task Refine_InfeasibleMakespan_RaisesOneHighQuestion()
    {
        const string criterion =
            "Measure before/after gate makespan on this host while the machine is idle.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion));

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(RefinementOutcome.AwaitingClarification, result.Outcome);
        var question = Xunit.Assert.Single(result.Spec.OpenQuestions);
        Xunit.Assert.Equal(AcceptanceCriterionFeasibility.ForkKind, question.ForkKind);
        Xunit.Assert.Equal(AcceptanceCriterionFeasibility.FixedBlastRadius, question.BlastRadius);
        Xunit.Assert.Equal(criterion, question.Criterion);
        var item = Xunit.Assert.Single(collab.Items);
        Xunit.Assert.Contains("Blast radius: high", item.Body, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public async Task Refine_OrdinaryMeasurementForkForInfeasibleCriterion_IsDecided()
    {
        const string criterion =
            "Measure before/after gate makespan on this host while the machine is idle.";
        const string forks = """
            [{"kind":"observable-behavior","topicKey":"makespan-measurement-method","refinerConfidence":"low","blastRadius":"high","question":"How should makespan measurement be asserted?","choice":"","rationale":"Method is unspecified."}]
            """;
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion, forks));

        var result = await service.RefineAsync(kernel, goalId);

        var feasibility = Xunit.Assert.Single(result.Spec.OpenQuestions);
        Xunit.Assert.Equal(AcceptanceCriterionFeasibility.ForkKind, feasibility.ForkKind);
        Xunit.Assert.Equal("How should makespan measurement be asserted?", Xunit.Assert.Single(result.Spec.Decisions).Question);
        Xunit.Assert.Single(collab.Items);
    }

    [Xunit.Fact]
    public async Task Resolve_Scenario_ReleasesWithheldMeasurementFork()
    {
        const string criterion =
            "Measure before/after gate makespan on this host while the machine is idle.";
        const string forks = """
            [{"kind":"security","topicKey":"makespan-measurement-method","refinerConfidence":"low","blastRadius":"high","question":"How should makespan measurement be asserted?","choice":"","rationale":"Method is unspecified."}]
            """;
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion, forks));
        await service.RefineAsync(kernel, goalId);
        var feasibilityKey = collab.Items.Single().CorrelationKey!;

        var resolved = await service.TryResolveOpenClarificationAsync(
            kernel,
            feasibilityKey,
            "supply-reproducing-scenario: checked-in isolated benchmark harness");

        Xunit.Assert.True(resolved);
        var question = Xunit.Assert.Single(kernel.GetGoal(goalId).RefinedSpec!.OpenQuestions);
        Xunit.Assert.Equal("Open", question.Status);
        Xunit.Assert.Equal("makespan-measurement-method", question.TopicKey);
        Xunit.Assert.Equal(2, collab.Items.Count);
        var released = Xunit.Assert.Single(collab.Items.Where(item => item.CorrelationKey == question.Id));
        Xunit.Assert.Equal("makespan-measurement-method", released.Subject);
        Xunit.Assert.DoesNotContain(question.Question, released.Subject, StringComparison.Ordinal);
        Xunit.Assert.Contains($"Question: {question.Question}", released.Body, StringComparison.Ordinal);
        Xunit.Assert.Equal(
            1,
            collab.Items.Count(item =>
                !CollaborationItemLifecycle.IsTerminal(item.Status) &&
                item.Body.Contains("Goal objective:", StringComparison.Ordinal)));
    }

    [Xunit.Fact]
    public async Task Refine_UnrelatedMeasurementForkSharingGoalToken_IsNotWithheld()
    {
        const string criterion =
            "Drive two concurrent goals through dispatch and compare their results.";
        const string forks = """
            [{"kind":"security","topicKey":"goals-list-ordering","refinerConfidence":"low","blastRadius":"high","question":"How should the goals list assert ordering?","choice":"","rationale":"Ordering method is unspecified."}]
            """;
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion, forks));

        var result = await service.RefineAsync(kernel, goalId);

        Xunit.Assert.Equal(2, result.Spec.OpenQuestions.Count);
        Xunit.Assert.All(result.Spec.OpenQuestions, question => Xunit.Assert.Equal("Open", question.Status));
        Xunit.Assert.Contains(result.Spec.OpenQuestions, question => question.TopicKey == "goals-list-ordering");
        Xunit.Assert.Equal(2, collab.Items.Count);
    }

    [Xunit.Fact]
    public async Task Refine_AnsweredMeasurement_DoesNotSuppressFeasibility()
    {
        const string criterion =
            "Measure before/after gate makespan on this host while the machine is idle.";
        const string forks = """
            [{"kind":"security","topicKey":"makespan-measurement-method","refinerConfidence":"low","blastRadius":"high","question":"How should makespan measurement be asserted?","choice":"","rationale":"Method is unspecified."}]
            """;
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion, forks));
        kernel.SetGoalRefinedSpec(goalId, new RefinedSpec(
            "Existing spec",
            [criterion],
            VerificationClass.TestVerifiable,
            [],
            [new RefinedSpecOpenQuestion(
                "spec-clarification:goal:makespan-measurement-method",
                "How should makespan measurement be asserted?",
                "security",
                "Answered",
                "Use conductor event timestamps.",
                "makespan-measurement-method")]));

        var result = await service.RefineAsync(kernel, goalId);

        var question = Xunit.Assert.Single(result.Spec.OpenQuestions);
        Xunit.Assert.Equal(AcceptanceCriterionFeasibility.ForkKind, question.ForkKind);
        Xunit.Assert.Single(collab.Items);
    }

    [Xunit.Fact]
    public async Task Resolve_ReScopeStillInfeasible_RaisesNewQuestion()
    {
        const string original =
            "Measure wall-clock performance on this host while the machine is idle.";
        const string replacement =
            "Drive two concurrent goals through dispatch and compare their results.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(original));
        await service.RefineAsync(kernel, goalId);
        var firstKey = collab.Items.Single().CorrelationKey!;

        var resolved = await service.TryResolveOpenClarificationAsync(
            kernel,
            firstKey,
            $"re-scope: {replacement}");

        Xunit.Assert.True(resolved);
        var spec = kernel.GetGoal(goalId).RefinedSpec!;
        Xunit.Assert.Equal([replacement], spec.AcceptanceCriteria);
        var question = Xunit.Assert.Single(spec.OpenQuestions);
        Xunit.Assert.Equal(replacement, question.Criterion);
        Xunit.Assert.Equal(2, collab.Items.Count);
        Xunit.Assert.Equal(
            1,
            collab.Items.Count(item =>
                !CollaborationItemLifecycle.IsTerminal(item.Status) &&
                item.Body.Contains("Goal objective:", StringComparison.Ordinal)));
    }

    [Xunit.Fact]
    public async Task Resolve_OperatorOwned_RetainsCriterionAndCreatesObligation()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion));
        await service.RefineAsync(kernel, goalId);

        var resolved = await service.TryResolveOpenClarificationAsync(
            kernel,
            collab.Items.Single().CorrelationKey!,
            "OPERATOR-OWNED");

        Xunit.Assert.True(resolved);
        var spec = kernel.GetGoal(goalId).RefinedSpec!;
        Xunit.Assert.Equal([criterion], spec.AcceptanceCriteria);
        Xunit.Assert.Equal([criterion], spec.OperatorOwnedAcceptanceCriteria);
        var obligation = Xunit.Assert.Single(kernel.GetGoal(goalId).CriterionEvidenceObligations);
        Xunit.Assert.Equal(CriterionEvidenceOwner.Operator, obligation.Owner);
        Xunit.Assert.Empty(spec.OpenQuestions);
    }

    [Xunit.Fact]
    public async Task Resolve_Scenario_KeepsCriterionAndClearsQuestion()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion));
        await service.RefineAsync(kernel, goalId);

        var resolved = await service.TryResolveOpenClarificationAsync(
            kernel,
            collab.Items.Single().CorrelationKey!,
            "supply-reproducing-scenario: checked-in isolated benchmark harness");

        Xunit.Assert.True(resolved);
        var spec = kernel.GetGoal(goalId).RefinedSpec!;
        Xunit.Assert.Equal([criterion], spec.AcceptanceCriteria);
        Xunit.Assert.Empty(spec.OpenQuestions);
    }

    [Xunit.Fact]
    public async Task Resolve_InvalidFeasibilityAnswer_LeavesQuestionOpen()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion));
        await service.RefineAsync(kernel, goalId);

        var resolved = await service.TryResolveOpenClarificationAsync(
            kernel,
            collab.Items.Single().CorrelationKey!,
            "Measure it with two conductor gates.");

        Xunit.Assert.False(resolved);
        Xunit.Assert.True(kernel.GetGoal(goalId).RefinedSpec!.HasOpenQuestions);
        Xunit.Assert.Equal(CollaborationItemStatus.Raised, collab.Items.Single().Status);
    }

    [Xunit.Fact]
    public async Task Resolve_StoreOnlyInvalidFeasibilityAnswer_LeavesQuestionOpen()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var (service, kernel, goalId, collab) = BuildScenario(
            responseJson: BuildFeasibilityJson(criterion));
        await service.RefineAsync(kernel, goalId);

        var resolved = await service.TryResolveOpenClarificationAsync(
            collab.Items.Single().CorrelationKey!,
            "Measure it with two conductor gates.");

        Xunit.Assert.False(resolved);
        Xunit.Assert.Equal(CollaborationItemStatus.Raised, collab.Items.Single().Status);
    }

    [Xunit.Fact]
    public async Task DispatchPreflight_OpenFeasibility_StartsNoWorker()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new FakeSmokeProvider(
            text: BuildFeasibilityJson(criterion),
            providerName: "fake-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Add deterministic benchmark support",
            workspace,
            providers);
        await CreateWorkspaceService(workspace, providers).RefineAsync(kernel, goal.Id);
        _ = CreateMigratedStateRepository(workspace.SqliteStatePath);

        var blocked = Xunit.Assert.ThrowsAny<InvalidOperationException>(() =>
            new GoalDispatchOperations().SubscriptionDispatchReadyTasks(
                kernel,
                workspace,
                goal,
                AgentCatalog.Default().Agents,
                WorkerProfileCatalog.Default(),
                providers));

        Xunit.Assert.Contains("Resolve spec clarification", blocked.Message, StringComparison.Ordinal);
        Xunit.Assert.All(goal.Tasks, task => Xunit.Assert.Null(task.LastDispatch));
    }

    [Xunit.Fact]
    public async Task EnsureRefined_StoreAnswer_AppliesFeasibleReScope()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        const string replacement = "Assert the pure duration mapper output.";
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new FakeSmokeProvider(
            text: BuildFeasibilityJson(criterion),
            providerName: "fake-refiner");
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Add deterministic benchmark support",
            workspace,
            providers);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    true,
                    true,
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)[GoalRefinementWorkCoordinator.CreateMessage(goal.Id)]));
            });
        _ = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        kernel = await repository.LoadAsync();
        goal = kernel.GetGoal(goal.Id);
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = (await store.ListAsync(goal.Id.Value)).Single();
        await store.TryResolveAsync(item.CorrelationKey!, $"re-scope: {replacement}");

        var facts = new GoalRefinementClarificationFacts(await store.ListAsync(goal.Id.Value));
        var result = GoalRefinementGate.Evaluate(
            kernel.GetGoal(goal.Id),
            await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id)),
            facts);
        Xunit.Assert.Equal(GoalRefinementReadiness.RepairRequired, result.Readiness);
        _ = await repository.EnsureOutboxMessageAsync(GoalRefinementWorkCoordinator.CreateMessage(goal.Id));
        var synchronized = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        Xunit.Assert.True(synchronized.Attached);
        var updated = (await repository.LoadAsync()).GetGoal(goal.Id).RefinedSpec!;

        Xunit.Assert.Equal([replacement], updated.AcceptanceCriteria);
        Xunit.Assert.Empty(updated.OpenQuestions);
    }

    [Xunit.Fact]
    public async Task InvalidStoreOnlyFeasibilityAnswerDoesNotReenqueueAfterCoordinatorAttempt()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var provider = new CountingResponseModelProvider(
            "fake-refiner",
            BuildFeasibilityJson(criterion));
        var providers = new InMemoryModelProviderRegistry([provider]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        var kernel = new AgentOrchestratorKernel();
        var goal = GoalLifecycleCommands.CreateAndActivateGoal(
            kernel,
            AgentCatalog.Default().Agents,
            "Add deterministic benchmark support",
            workspace,
            providers);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.TransactWithOutboxAsync(
            (stored, _) =>
            {
                stored.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
                return Task.FromResult((
                    true,
                    true,
                    (IReadOnlyList<OrchestratorStateOutboxMessage>)[GoalRefinementWorkCoordinator.CreateMessage(goal.Id)]));
            });
        _ = await GoalRefinementWorkCoordinator.ProcessAsync(
            repository,
            workspace,
            providers,
            WorkerProfileCatalog.Default(),
            goal.Id);
        kernel = await repository.LoadAsync();
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var item = Xunit.Assert.Single(await store.ListAsync(goal.Id.Value));
        Xunit.Assert.True(await store.TryResolveAsync(item.CorrelationKey!, "Measure it with two conductor gates."));

        var previousLaunchOverride = GoalRefinementWorkCoordinator.LaunchOverride;
        GoalRefinementWorkCoordinator.LaunchOverride = (_, _) =>
            new GoalRefinementWorkLaunchResult(false, null, "test-launch-suppressed");
        try
        {
            var first = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel,
                    workspace,
                    providers,
                    kernel.GetGoal(goal.Id)));
            Xunit.Assert.StartsWith("SPEC_REFINEMENT_PENDING", first.Message, StringComparison.Ordinal);

            _ = await GoalRefinementWorkCoordinator.ProcessAsync(
                repository,
                workspace,
                providers,
                WorkerProfileCatalog.Default(),
                goal.Id);
            kernel = await repository.LoadAsync();

            var second = Xunit.Assert.Throws<InvalidOperationException>(() =>
                GoalDispatchOperations.EnsureRefinedForSpecConsumer(
                    kernel,
                    workspace,
                    providers,
                    kernel.GetGoal(goal.Id)));
            Xunit.Assert.Contains("Stale spec clarification detected", second.Message, StringComparison.Ordinal);
        }
        finally
        {
            GoalRefinementWorkCoordinator.LaunchOverride = previousLaunchOverride;
        }

        Xunit.Assert.Equal(1, provider.InvocationCount);
        Xunit.Assert.Null(
            await repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(goal.Id)));
    }

    [Xunit.Fact]
    public void EnsureRefined_InFlightSpec_IsNotRetroactivelyChecked()
    {
        const string criterion =
            "Benchmark wall-clock performance on this host while the machine is idle.";
        var root = CreateTempDirectory();
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Already dispatched work");
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Existing in-flight contract",
            [criterion],
            VerificationClass.RealWorldDependent,
            [],
            []));

        var result = GoalRefinementGate.Evaluate(
            kernel.GetGoal(goal.Id),
            null,
            new GoalRefinementClarificationFacts([]));

        Xunit.Assert.Equal(GoalRefinementReadiness.Ready, result.Readiness);
        Xunit.Assert.Equal([criterion], kernel.GetGoal(goal.Id).RefinedSpec!.AcceptanceCriteria);
    }

    [Xunit.Fact]
    public async Task SyncAnsweredClarificationsPreservesRecordedBriefVersionAcrossClockSkew()
    {
        var scenario = BuildScenario();
        var goal = scenario.Kernel.GetGoal(scenario.GoalId);
        scenario.Kernel.ReviseGoalBrief(goal.Id, "Revised brief");
        const string questionId = "spec-clarification:clock-skew";
        scenario.Kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Contract",
            ["Criterion"],
            VerificationClass.TestVerifiable,
            [],
            [new RefinedSpecOpenQuestion(questionId, "Which contract?", "external-contract", "Open")]));
        var recordedAnswer = new HumanInputAnswerRecord(
            "answer-v2",
            "Use the revised contract",
            DateTimeOffset.MinValue,
            BriefVersion: 2);
        scenario.Collaboration.Add(new CollaborationItem(
            "clarification-v2",
            CollaborationItemType.Clarification,
            goal.Id.Value,
            CollaborationItemStatus.Resolved,
            "Contract choice",
            "Choose the contract",
            questionId,
            DateTimeOffset.MinValue,
            DateTimeOffset.MinValue,
            recordedAnswer.Text,
            [recordedAnswer]));

        var updated = await scenario.Service.SyncAnsweredClarificationsAsync(scenario.Kernel, goal.Id);

        var answer = Xunit.Assert.Single(updated!.ClarificationAnswerHistory);
        Xunit.Assert.Equal("answer-v2", answer.Id);
        Xunit.Assert.Equal(2, answer.BriefVersion);
    }

    [Xunit.Fact]
    public async Task ResolveOpenClarificationStampsCurrentAuthoritativeBriefVersion()
    {
        var scenario = BuildScenario();
        var goal = scenario.Kernel.GetGoal(scenario.GoalId);
        scenario.Kernel.ReviseGoalBrief(goal.Id, "Revised brief");
        var questionId = $"spec-clarification:{goal.Id.Value}:versioned-answer";
        scenario.Kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
            "Contract",
            ["Criterion"],
            VerificationClass.TestVerifiable,
            [],
            [new RefinedSpecOpenQuestion(questionId, "Which contract?", "external-contract", "Open")]));
        await scenario.Collaboration.RaiseAsync(
            CollaborationItemType.Clarification,
            goal.Id.Value,
            "Contract choice",
            "Choose the contract",
            questionId);

        var resolved = await scenario.Service.TryResolveOpenClarificationAsync(
            scenario.Kernel,
            questionId,
            "Use the revised contract");

        Xunit.Assert.True(resolved);
        var item = Xunit.Assert.Single(scenario.Collaboration.Items);
        Xunit.Assert.Equal(2, Xunit.Assert.Single(item.AnswerHistory!).BriefVersion);
    }

    // --- Helpers ---

    private static string[] ExtractRenderedAcceptanceCriteria(string brief)
    {
        var normalizedBrief = brief.ReplaceLineEndings("\n");
        const string acceptanceHeading = "Acceptance criteria (authoritative list validated by PlannerOutputContract):\n";
        var acceptanceHeadingIndex = normalizedBrief.IndexOf(acceptanceHeading, StringComparison.Ordinal);
        Xunit.Assert.True(acceptanceHeadingIndex >= 0, "Planner brief is missing its acceptance criteria heading.");
        var acceptanceStart = acceptanceHeadingIndex + acceptanceHeading.Length;
        var acceptanceEnd = normalizedBrief.IndexOf("\n\n", acceptanceStart, StringComparison.Ordinal);
        Xunit.Assert.True(acceptanceEnd >= 0, "Planner brief acceptance criteria block is not terminated.");
        return normalizedBrief[acceptanceStart..acceptanceEnd].Split('\n');
    }

    private static string BuildFeasibilityJson(string criterion, string forks = "[]") => $$"""
        ```json
        {
          "behavioralContract": "Exercise the requested behavior.",
          "acceptanceCriteria": [{{System.Text.Json.JsonSerializer.Serialize(criterion)}}],
          "verificationClass": "TestVerifiable",
          "decisions": [],
          "forks": {{forks}}
        }
        ```
        """;

    private static GoalRefinementService CreateWorkspaceService(
        OrchestratorWorkspace workspace,
        IModelProviderRegistry providers) =>
        new(
            providers,
            ModelFunctionCatalogStore.Load(workspace.ModelFunctionCatalogPath),
            CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
            new SpecRefinerPrecedentStore(workspace.SpecRefinerPrecedentsPath),
            WorkerProfileCatalog.Default(),
            rawOutputDirectory: workspace.LogDirectory);

    private const string RecoveryRefiner = "recovery-refiner";
    private const string RecoveryResponse = """
        {"behavioralContract":"Recovered contract","acceptanceCriteria":["Refinement can resume"],"verificationClass":"TestVerifiable","decisions":[],"forks":[]}
        """;

    private static void SaveRecoveryBinding(OrchestratorWorkspace workspace) =>
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(ModelFunctionPurposes.SpecRefiner, ModelLane.CheapApi,
                new ModelProfile(RecoveryRefiner, "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));

    private static async Task<RefinementRecoveryScenario> CreateFailedRefinementAsync()
    {
        var workspace = OrchestratorWorkspace.ForDirectory(CreateTempDirectory());
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, ModelFunctionCatalog.Empty);
        var repository = CreateMigratedStateRepository(workspace.SqliteStatePath);
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Resume refinement on the original brief");
        GoalRefinementWorkCoordinator.RecordPending(kernel, goal.Id);
        await repository.SaveAsync(kernel);
        await repository.EnsureOutboxMessageAsync(GoalRefinementWorkCoordinator.CreateMessage(goal.Id));
        var scenario = new RefinementRecoveryScenario(workspace, repository, goal.Id);
        var failure = await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => scenario.ProcessAsync());
        Xunit.Assert.Contains("No model-function binding found", failure.Message, StringComparison.Ordinal);
        Xunit.Assert.Equal(OrchestratorStateOutboxStatus.Failed, (await scenario.ReadStateAsync())!.Status);
        return scenario;
    }

    private sealed record RefinementRecoveryScenario(
        OrchestratorWorkspace Workspace, SqliteOrchestratorStateRepository Repository, GoalId GoalId)
    {
        public Task<OrchestratorStateOutboxState?> ReadStateAsync() =>
            Repository.GetOutboxStateAsync(GoalRefinementWorkCoordinator.MessageId(GoalId));

        public Task<GoalRefinementWorkProcessResult> ProcessAsync(IModelProviderRegistry? providers = null) =>
            GoalRefinementWorkCoordinator.ProcessAsync(Repository, Workspace,
                providers ?? new InMemoryModelProviderRegistry([]), WorkerProfileCatalog.Default(), GoalId);

        public string Recover()
        {
            IReadOnlyList<AgentDefinition> agents = AgentCatalog.Default().Agents;
            var providers = new InMemoryModelProviderRegistry([]);
            var profiles = WorkerProfileCatalog.Default();
            Goal? currentGoal = null;
            return CaptureConsole(() => CliPersistentStateRunner.ExecuteCommand(
                ["recover", GoalId.Value, "Retry spec refinement"], Repository, Workspace,
                ref agents, providers, ref profiles, ref currentGoal));
        }
    }

    private static (
        GoalRefinementService Service,
        AgentOrchestratorKernel Kernel,
        GoalId GoalId,
        FakeCollaborationItemStore Collaboration)
    BuildScenario(
        ModelFunctionCatalog? catalog = null,
        string responseJson = "{}",
        SpecRefinerPrecedentStore? precedentStore = null,
        WorkerProfileCatalog? workerProfiles = null,
        Func<SubscriptionLaunchProfile, SubscriptionCliCompleter>? subscriptionCompleterFactory = null,
        string objective = "Integrate the billing system",
        TimeSpan? subscriptionTimeout = null)
    {
        var provider = new FakeSmokeProvider(text: responseJson, providerName: "fake-refiner");
        var registry = new InMemoryModelProviderRegistry([provider]);

        var effectiveCatalog = catalog ?? new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("fake-refiner", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]);

        var collab = new FakeCollaborationItemStore();
        var tempDir = CreateTempDirectory();
        var prec = precedentStore ?? new SpecRefinerPrecedentStore(
            Path.Combine(tempDir, "precedents.json"));

        var service = new GoalRefinementService(
            registry,
            effectiveCatalog,
            collab,
            prec,
            workerProfiles,
            subscriptionCompleterFactory,
            subscriptionTimeout: subscriptionTimeout,
            rawOutputDirectory: Path.Combine(tempDir, "logs"));
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal(objective);

        return (service, kernel, goal.Id, collab);
    }

    private sealed class BlockingModelProvider(string providerName) : IModelProvider
    {
        private readonly TaskCompletionSource<string> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _invocationCount;

        public string ProviderName { get; } = providerName;
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public void CompleteWith(string response) => _response.TrySetResult(response);

        public async Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocationCount);
            Started.TrySetResult(true);
            var text = await _response.Task.WaitAsync(cancellationToken);
            return new ModelResponse(text, new ModelUsage(1, 1), "stop");
        }
    }

    private sealed class ThrowIfInvokedModelProvider(string providerName) : IModelProvider
    {
        private int _invocationCount;

        public string ProviderName => providerName;
        public int InvocationCount => Volatile.Read(ref _invocationCount);

        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocationCount);
            throw new InvalidOperationException("provider must not be invoked by a spec consumer");
        }
    }

    private sealed class CountingResponseModelProvider(string providerName, string response) : IModelProvider
    {
        private int _invocationCount;

        public string ProviderName => providerName;
        public int InvocationCount => Volatile.Read(ref _invocationCount);
        public ModelRequest? LastRequest { get; private set; }

        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            Interlocked.Increment(ref _invocationCount);
            return Task.FromResult(new ModelResponse(response, new ModelUsage(1, 1), "stop"));
        }
    }
}

public sealed class GoalScopeCollisionConsoleViewTests
{
    [Xunit.Fact(DisplayName = "Goal_scope_collision_advisory_renders_attributed_operator_evidence")]
    public void RendersAttributedOperatorEvidence()
    {
        var conflictingGoal = new Goal(
            GoalId.New(),
            $"Generated intake objective\n\n{BacklogIntakePlanner.TargetScopeHeadingLine}\n- src/Feature/File.cs",
            [new TaskSpec(TaskId.New(), "Implement planned work.", AgentRole.Developer)]);
        var report = GoalScopeCollisionAdvisor.Build(
            ["Change src/Feature/File.cs."],
            [conflictingGoal]);

        var output = AsyncLocalConsoleRouter.Capture(() =>
            GoalScopeCollisionReportTextView.Print(report, "backlog-123", "Feature heading"));

        Xunit.Assert.Contains("Scope collision advisory:", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("item=backlog-123", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("heading=\"Feature heading\"", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("\"intakeItemId\":\"backlog-123\"", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("overlap-detected", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("uncheckableGoals=0", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("uncomparedGoals=0", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("\"inputGoalCount\":1", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("\"eligibleGoalCount\":1", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("\"uncheckableGoalCount\":0", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("\"uncomparedGoalCount\":0", output, StringComparison.Ordinal);
        Xunit.Assert.Contains(conflictingGoal.Id.Value[..8], output, StringComparison.Ordinal);
        Xunit.Assert.Contains("src/Feature/File.cs", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("Explicit", output, StringComparison.Ordinal);
        Xunit.Assert.Contains("Inferred", output, StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "Goal_scope_collision_advisory_never_renders_false_all_clear")]
    public void NeverRendersFalseAllClear()
    {
        var report = GoalScopeCollisionAdvisor.Build(["No paths declared."], []);

        var output = AsyncLocalConsoleRouter.Capture(() =>
            GoalScopeCollisionReportTextView.Print(report));

        Xunit.Assert.Contains("insufficient-evidence", output, StringComparison.Ordinal);
        Xunit.Assert.DoesNotContain("no-overlap-detected", output, StringComparison.Ordinal);
    }
}
