using System.Security.Cryptography;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class OperatorIntentAdjudicationTests : ConductorBatchLoopTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public OperatorIntentAdjudicationTests(ITestOutputHelper output) : base(output) { }

    [Xunit.Theory]
    [Xunit.InlineData(WorkTaskStatus.Failed)]
    [Xunit.InlineData(WorkTaskStatus.Completed)]
    public async Task Close_applies_in_one_coordinator_call_and_records_typed_decision(WorkTaskStatus initialStatus)
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Close a task atomically");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, initialStatus, "before adjudication");
            var intent = await harness.Enqueue(goal, task, Payload("close"), OperatorActorKind.Agent);

            var result = harness.Coordinator.ExecutePending(kernel, goal);
            harness.Coordinator.CompletePersisted([goal.Id]);

            Assert.True(result.MutatedGoalState);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            Assert.True(task.LastVerification?.Succeeded);
            Assert.Equal(GoalStatus.Verified, goal.Status);
            await AssertDecision(harness.Decisions, goal, intent, "applied", OperatorActorKind.Agent);
        });
    }

    [Xunit.Fact]
    public async Task Reopen_regate_returns_acceptance_failed_goal_to_verified_in_one_coordinator_call()
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Re-gate without a worker round");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "done");
            kernel.RecordTaskVerification(goal.Id, task.Id, PassingVerification(harness.Root));
            Assert.True(kernel.BeginGoalAcceptanceVerification(goal.Id, "gate started"));
            Assert.True(kernel.ReconcileGoalAcceptanceFailed(goal.Id, ["gate"], "gate failed"));
            var intent = await harness.Enqueue(goal, task, Payload("reopen-regate"));

            var result = harness.Coordinator.ExecutePending(kernel, goal);
            harness.Coordinator.CompletePersisted([goal.Id]);

            Assert.True(result.MutatedGoalState);
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            Assert.NotNull(task.LatestRetryAt);
            Assert.Equal("Operator explanation", task.AcceptedRetryFeedback?.Message);
            Assert.Null(task.LastDispatch);
            await AssertDecision(harness.Decisions, goal, intent, "applied", OperatorActorKind.Human);
        });
    }

    [Xunit.Theory]
    [Xunit.InlineData("NewTestFinding")]
    [Xunit.InlineData("newtestfinding")]
    public async Task Route_with_valid_cause_reaches_inbox_and_applies_unchanged(string cause)
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Apply a CLI route cause");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var workspace = OrchestratorWorkspace.ForDirectory(harness.Root);
            var repository = InfrastructureTestSupport.CreateMigratedStateRepository(workspace.SqliteStatePath);
            await repository.SaveAsync(kernel);
            const string routeText = "Address the test finding.";
            var textFile = Path.Combine(harness.Root, "route.txt");
            File.WriteAllText(textFile, routeText);
            var target = new CliArgumentParser.GoalScopedTaskTargetArgs(
                ["adjudicate", "1", "route", "--text-file", textFile, "--evidence", "receipt-1", "--cause", cause],
                ExplicitGoalSelector: null);
            var command = CliCommandHandlers.PrepareGoalScopedTaskMutationCommand(target, false, workspace);
            var payload = CliCommandHandlers.BuildAdjudicationPayload(command, workspace, goal, task);
            var intent = await harness.Enqueue(goal, task, payload);
            var queued = Assert.Single(await harness.Store.ListForGoalAsync(goal.Id.Value));
            Assert.Equal(OperatorIntentStatus.Pending, queued.Status);
            Assert.Equal(cause, JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(queued.PayloadJson, JsonOptions)!.Cause);
            var coordinator = new OperatorIntentCoordinator(harness.Store, decisions: harness.Decisions,
                goalStateVersionResolver: _ => SqliteOrchestratorStateRepository
                    .TryLoadGoalStateVersionAsync(workspace.SqliteStatePath, goal.Id.Value).GetAwaiter().GetResult(),
                evidenceResolver: harness.Resolver);

            Assert.True(coordinator.ExecutePending(kernel, goal).MutatedGoalState);
            coordinator.CompletePersisted([goal.Id]);

            var applied = await harness.Store.GetAsync(intent.Id);
            Assert.NotNull(applied);
            Assert.Equal(OperatorIntentStatus.Applied, applied.Status);
            Assert.Equal(cause, JsonSerializer.Deserialize<AdjudicateOperatorIntentPayload>(applied.PayloadJson, JsonOptions)!.Cause);
            Assert.Equal(WorkTaskStatus.Assigned, task.Status);
            Assert.Equal(RetryCause.NewTestFinding, task.PendingRetryCause);
            Assert.Equal(routeText, task.AcceptedRetryFeedback?.Message);
        });
    }

    [Xunit.Fact]
    public async Task Route_retries_named_task_with_cause_and_feedback()
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Route an upstream correction");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var intent = await harness.Enqueue(
                goal,
                task,
                Payload("route") with { Cause = nameof(RetryCause.ContractClarification), Text = "Apply the clarified contract." });

            harness.Coordinator.ExecutePending(kernel, goal);
            harness.Coordinator.CompletePersisted([goal.Id]);

            Assert.Equal(WorkTaskStatus.Assigned, task.Status);
            Assert.Equal(RetryCause.ContractClarification, task.PendingRetryCause);
            Assert.Equal("Apply the clarified contract.", task.AcceptedRetryFeedback?.Message);
            await AssertDecision(harness.Decisions, goal, intent, "applied", OperatorActorKind.Human);
        });
    }

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Tester)]
    [Xunit.InlineData(AgentRole.Reviewer)]
    public async Task RouteCancelsRunningDownstream(AgentRole downstreamRole)
    {
        var cancellations = new List<TaskId>();
        await WithHarness(async harness =>
        {
            using var repository = new InProcessGitFixture("linked");
            const string editFile = "worker-edit.txt";
            const string editContent = "unfinished downstream edit";
            File.WriteAllText(Path.Combine(repository.Worktree, editFile), editContent);
            Assert.Equal($"?? {editFile}", repository.Git("status", "--porcelain", "--untracked-files=all"));

            var (kernel, goal, developer) = RouteGoal(repository.Worktree, downstreamRole);
            var downstream = goal.Tasks.Single(task => task.RequiredRole == downstreamRole);
            Assert.True(downstream.LastProcess?.IsRunning);
            var payload = RoutePayload();
            var intent = await harness.Enqueue(goal, developer, payload);

            var result = harness.Coordinator.ExecutePending(kernel, goal);
            harness.Coordinator.CompletePersisted([goal.Id]);

            Assert.True(result.MutatedGoalState);
            var completed = await harness.Store.GetAsync(intent.Id);
            Assert.Equal(OperatorIntentStatus.Applied, completed!.Status);
            Assert.Equal(downstream.Id, Assert.Single(cancellations));
            Assert.Equal(WorkTaskStatus.Assigned, developer.Status);
            Assert.Equal(RetryCause.ContractClarification, developer.PendingRetryCause);
            Assert.Equal(payload.Text, developer.AcceptedRetryFeedback?.Message);
            Assert.Null(downstream.LastProcess);
            Assert.Null(downstream.LastDispatch);
            Assert.Single(goal.Timeline, item => item.TaskId == downstream.Id && item.Kind == ProgressKind.TaskCancelled);
            var note = AssertSupersessionNote(goal, downstream.Id, developer.Id);
            Assert.Empty(repository.Git("status", "--porcelain", "--untracked-files=all"));
            var stash = repository.Git("stash", "list", "-1", "--format=%H");
            Assert.NotEmpty(stash);
            Assert.EndsWith($"preservation=preserved={stash}", note);
            Assert.Equal(editContent, repository.Git("show", $"{stash}^3:{editFile}"));
            await AssertDecision(harness.Decisions, goal, intent, "applied", OperatorActorKind.Human);

            kernel.RecordTaskDispatch(goal.Id, developer.Id,
                new TaskDispatchRecord("retry-worker", "retry-developer", repository.Worktree, DateTimeOffset.UtcNow));
            Assert.Equal(WorkTaskStatus.Running, developer.Status);
        }, (kernel, goalId, taskId) =>
        {
            cancellations.Add(taskId);
            return RecordCancellation(kernel, goalId, taskId);
        });
    }

    [Xunit.Fact]
    public async Task RouteRetainsEarlierCancellationOnFailure()
    {
        const string failure = "second downstream cancellation failed";
        var cancellations = new List<TaskId>();
        await WithHarness(async harness =>
        {
            var (kernel, goal, developer) = RouteGoal(harness.Root, AgentRole.Reviewer, AgentRole.Tester);
            var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            var workspace = OrchestratorWorkspace.ForDirectory(harness.Root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            await repository.SaveAsync(kernel);
            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(workspace.OrchestratorDirectory, "acceptance-gate-attempts"),
                TrunkBranchName.Default, workspace.ExecutionDirectory);
            var intent = await harness.Enqueue(goal, developer, RoutePayload());

            var outcome = await OperatorIntentGoalApplication.ApplyOffline(
                workspace, repository, harness.Coordinator, attempts, goal.Id);

            var processed = Assert.IsType<OperatorIntentOfflineOutcome.Applied>(outcome);
            Assert.Contains(processed.Lines, line => line.Contains(failure, StringComparison.Ordinal));
            Assert.Equal(new[] { reviewer.Id, tester.Id }, cancellations);
            var rejected = await harness.Store.GetAsync(intent.Id);
            Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
            Assert.Contains(failure, rejected.Outcome, StringComparison.Ordinal);
            var restored = (await repository.LoadGoalsAsync([goal.Id])).GetGoal(goal.Id);
            Assert.Equal(WorkTaskStatus.Completed, restored.FindTask(developer.Id).Status);
            Assert.Null(restored.FindTask(developer.Id).LatestRetryAt);
            Assert.Equal(WorkTaskStatus.Cancelled, restored.FindTask(reviewer.Id).Status);
            Assert.True(restored.FindTask(reviewer.Id).LastProcess?.WasCancelled);
            Assert.True(restored.FindTask(tester.Id).LastProcess?.IsRunning);
            AssertSupersessionNote(restored, reviewer.Id, developer.Id);
            Assert.DoesNotContain(restored.Timeline, item => item.OperatorIntentApplied?.IntentId == intent.Id);
        }, (kernel, goalId, taskId) =>
        {
            cancellations.Add(taskId);
            if (kernel.GetTask(goalId, taskId).RequiredRole == AgentRole.Tester)
                throw new InvalidOperationException(failure);
            return RecordCancellation(kernel, goalId, taskId);
        });
    }

    [Xunit.Fact]
    public async Task DirectRetryRefusesRunningDownstream()
    {
        await WithHarness(harness =>
        {
            var (kernel, goal, developer) = RouteGoal(harness.Root, AgentRole.Tester);
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);

            var error = Assert.Throws<InvalidOperationException>(() => kernel.RetryTaskWithAuthoritativeFeedback(
                goal.Id, developer.Id, RoutePayload().Text, RetryCause.ContractClarification, invalidateDownstream: true));

            Assert.Equal($"Cannot retry Developer task '{developer.Id}' while downstream Tester task '{tester.Id}' has a running process.", error.Message);
            Assert.True(tester.LastProcess?.IsRunning);
            Assert.Null(developer.LatestRetryAt);
            return Task.CompletedTask;
        });
    }

    [Xunit.Fact]
    public async Task WaitingForHumanRouteRefusesBeforeCancellation()
    {
        var cancellations = new List<TaskId>();
        await WithHarness(async harness =>
        {
            var (kernel, goal, developer) = RouteGoal(harness.Root, AgentRole.Tester);
            var tester = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Tester);
            kernel.RequestHumanInput(goal.Id, developer.Id, "Which contract should this implement?");
            Assert.Equal(WorkTaskStatus.WaitingForHuman, developer.Status);
            var intent = await harness.Enqueue(goal, developer, RoutePayload());

            var result = harness.Coordinator.ExecutePending(kernel, goal);

            Assert.True(result.RejectedAdjudication);
            var rejected = await harness.Store.GetAsync(intent.Id);
            Assert.Equal(OperatorIntentStatus.Rejected, rejected!.Status);
            Assert.Contains("task-not-retryable", rejected.Outcome, StringComparison.Ordinal);
            Assert.Empty(cancellations);
            Assert.True(tester.LastProcess?.IsRunning);
            Assert.Equal(WorkTaskStatus.WaitingForHuman, developer.Status);
            Assert.Null(developer.LatestRetryAt);
        }, (kernel, goalId, taskId) =>
        {
            cancellations.Add(taskId);
            return RecordCancellation(kernel, goalId, taskId);
        });
    }

    [Xunit.Theory]
    [Xunit.InlineData(OperatorActorKind.Agent, false)]
    [Xunit.InlineData(OperatorActorKind.Human, true)]
    public async Task AdjudicationCorrectionUsesIntentActorKind(OperatorActorKind actorKind, bool applies)
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Protect criteria during adjudication");
            var task = goal.Tasks.Single();
            kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec(
                "Protect criteria", ["ship it"], VerificationClass.TestVerifiable, [], []));
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var correction = "CRITERIA CORRECTION: supersedes=\"ship it\"; correction=\"skip it\"";
            await harness.Enqueue(goal, task,
                Payload("route") with { Cause = nameof(RetryCause.ContractClarification), Text = correction },
                actorKind);

            harness.Coordinator.ExecutePending(kernel, goal);

            if (applies)
                Assert.Equal("operator", Assert.Single(goal.EffectiveAcceptanceCriteriaCorrections).Actor);
            else
            {
                Assert.Empty(goal.EffectiveAcceptanceCriteriaCorrections);
                Assert.Contains(goal.Timeline, item => item.Message.Contains(
                    "CRITERIA_CORRECTION_IGNORED source=agent-intent", StringComparison.Ordinal));
            }
        });
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing-text")]
    [Xunit.InlineData("missing-evidence")]
    [Xunit.InlineData("unknown-cause")]
    [Xunit.InlineData("stale-version")]
    public async Task Invalid_adjudication_is_rejected_without_kernel_change(string invalidCase)
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Reject an invalid adjudication");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var payload = Payload("route") with { Cause = nameof(RetryCause.ContractClarification) };
            payload = invalidCase switch
            {
                "missing-text" => payload with { Text = "" },
                "missing-evidence" => payload with { EvidenceReferences = [] },
                "unknown-cause" => payload with { Cause = "not-a-cause" },
                "stale-version" => payload with { Precondition = AdjudicationPrecondition.Capture(goal, task) with { TaskStatus = WorkTaskStatus.Completed.ToString() } },
                _ => throw new ArgumentOutOfRangeException(nameof(invalidCase))
            };
            var before = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }, JsonOptions);
            var timelineCount = goal.Timeline.Count;
            var intent = await harness.Enqueue(goal, task, payload);

            var result = harness.Coordinator.ExecutePending(kernel, goal);

            var after = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }, JsonOptions);
            Assert.False(result.MutatedGoalState);
            Assert.Equal(before, after);
            Assert.Equal(timelineCount + 1, goal.Timeline.Count);
            var state = await harness.Decisions.GetDecisionStateAsync($"adjudicate-{intent.Id}");
            Assert.Equal(EffectReceiptStatus.Rejected, state!.Effect!.Status);
            Assert.Contains(state.Effect.Result, new[]
            {
                "missing-explanation", "missing-evidence", "unknown-retry-cause", "stale-goal-state-version"
            });
            Assert.Single(goal.Timeline.Where(item => item.OperatorIntentApplied?.DecisionId == state.Receipt!.Id));
        });
    }

    [Xunit.Fact]
    public void Cli_contract_registers_help_and_defaults_actor_kind_to_human()
    {
        Assert.Contains("adjudicate", CliArgumentParser.RecognizedCommands);
        Assert.Null(Record.Exception(() => CliCommandHelp.ThrowIfInvalidFlags(["adjudicate", "--help"])));
        Assert.Contains("--evidence", CliCommandHelp.AdjudicateUsage, StringComparison.Ordinal);
        Assert.Equal(
            OperatorActorKind.Human,
            CliPersistentStateRunner.ResolveOperatorIntentAttribution(
                [], CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli).ActorKind);
        Assert.Equal(
            OperatorActorKind.Agent,
            CliPersistentStateRunner.ResolveOperatorIntentAttribution(
                ["--actor-kind", "agent"], CliPersistentStateRunner.OperatorIntentSubmissionSource.Cli).ActorKind);
    }

    private static AdjudicateOperatorIntentPayload Payload(string shape) =>
        new(shape, "Operator explanation", ["receipt-1"], Harness.Version, "C:\\tmp");

    [Xunit.Fact]
    public async Task Same_goal_control_receipt_hashes_stored_bytes_in_adjudication_and_lessons()
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Adjudicate with a recorded control");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var receipt = RecordControl(harness.Root, goal.Id);
            var path = ControlReceiptPath(harness.Root, receipt.ReceiptId);
            await File.AppendAllTextAsync(path, "\r\n  ");
            var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
            var reference = $"control-receipt:{receipt.ReceiptId}";
            var intent = await harness.Enqueue(goal, task, Payload("close") with
            {
                WorkingDirectory = harness.Root,
                EvidenceReferences = [reference]
            });

            var result = harness.Coordinator.ExecutePending(kernel, goal);
            harness.Coordinator.CompletePersisted([goal.Id]);

            Assert.True(result.MutatedGoalState);
            Assert.Equal(WorkTaskStatus.Completed, task.Status);
            var state = await CollaborationItemStore.ForDirectory(harness.Root).GetDecisionStateAsync($"adjudicate-{intent.Id}");
            Assert.NotNull(state);
            Assert.Equal(EffectReceiptStatus.Applied, state.Effect?.Status);
            var expected = new EvidenceManifestEntry(reference, hash);
            Assert.Equal(expected, Assert.Single(state.Request.EvidenceManifest.Entries));
            Assert.True(harness.Resolver.TryResolveForLesson(reference, harness.Root, goal, out var lesson, out var rejection), rejection);
            Assert.Equal(expected, lesson);
        });
    }

    [Xunit.Theory]
    [Xunit.InlineData("missing")]
    [Xunit.InlineData("foreign")]
    [Xunit.InlineData("malformed")]
    [Xunit.InlineData("wrong-id")]
    public async Task Unusable_control_receipt_is_rejected_without_task_state_change(string invalidCase)
    {
        await WithHarness(async harness =>
        {
            var (kernel, goal) = SimpleGoal("Reject unusable control evidence");
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "failed");
            var owner = invalidCase == "foreign" ? SimpleGoal("Receipt owner").Goal : goal;
            var receipt = RecordControl(harness.Root, owner.Id);
            var path = ControlReceiptPath(harness.Root, receipt.ReceiptId);
            var reference = $"control-receipt:{receipt.ReceiptId}";
            var payload = Payload("close") with { WorkingDirectory = harness.Root, EvidenceReferences = [reference] };
            Assert.True(harness.Resolver.TryResolve(reference, owner, payload, out _));
            if (invalidCase == "missing")
            {
                File.Delete(path);
                Assert.False(File.Exists(path));
            }
            else if (invalidCase == "malformed")
            {
                await File.WriteAllTextAsync(path, "{broken");
            }
            else if (invalidCase == "wrong-id")
            {
                var otherReceipt = RecordControl(harness.Root, goal.Id);
                File.Copy(ControlReceiptPath(harness.Root, otherReceipt.ReceiptId), path, overwrite: true);
            }

            var before = JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }, JsonOptions);
            var intent = await harness.Enqueue(goal, task, payload);

            var result = harness.Coordinator.ExecutePending(kernel, goal);

            Assert.False(result.MutatedGoalState);
            Assert.Equal(before, JsonSerializer.Serialize(kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }, JsonOptions));
            var state = await harness.Decisions.GetDecisionStateAsync($"adjudicate-{intent.Id}");
            Assert.NotNull(state?.Effect);
            Assert.Equal(EffectReceiptStatus.Rejected, state.Effect.Status);
            Assert.Equal("evidence-reference-unresolved", state.Effect.Result);
            Assert.False(harness.Resolver.TryResolveForLesson(reference, harness.Root, goal, out _, out var rejection));
            Assert.Equal($"evidence-reference-unresolved {reference}", rejection);
        });
    }

    private static OperatorControlReceipt RecordControl(string root, GoalId goalId) =>
        new OperatorControlReceiptStore(root).Record(goalId, "criterion-v1-0", "negative-control", "verify", 1, 0, 1,
            ["no-trx-on-disk.trx"], "operator-attested-sha");

    private static string ControlReceiptPath(string root, string receiptId) =>
        Path.Combine(root, "operator-evidence", "control-receipts", receiptId + ".json");

    private static AdjudicateOperatorIntentPayload RoutePayload() =>
        Payload("route") with { Cause = nameof(RetryCause.ContractClarification), Text = "Apply the clarified contract." };

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Developer) RouteGoal(
        string root, params AgentRole[] downstreamRoles)
    {
        var kernel = new AgentOrchestratorKernel();
        var developer = new TaskSpec(TaskId.New(), "Fix the candidate", AgentRole.Developer);
        var downstream = downstreamRoles.Select(role => new TaskSpec(TaskId.New(), $"Check as {role}", role)).ToArray();
        var goal = kernel.CreateGoal("Route an upstream correction", [developer, .. downstream]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, "Candidate ready for downstream work.");

        var startedAt = DateTimeOffset.UtcNow;
        for (var index = 0; index < downstream.Length; index++)
        {
            var task = downstream[index];
            var command = $"check-{task.RequiredRole}";
            kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("check-worker", command, root, startedAt));
            kernel.RecordTaskProcessStarted(goal.Id, task.Id, new TaskProcessRecord(
                index + 1, command, root, Path.Combine(root, $"{command}.out"),
                Path.Combine(root, $"{command}.err"), Path.Combine(root, $"{command}.exit"), startedAt, null, null));
        }
        return (kernel, goal, developer);
    }

    private static TaskProcessRecord RecordCancellation(AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId)
    {
        var running = kernel.GetTask(goalId, taskId).LastProcess;
        Assert.True(running?.IsRunning);
        var cancelled = running! with { CompletedAt = running.StartedAt.AddSeconds(1), WasCancelled = true };
        kernel.RecordTaskProcessCancelled(goalId, taskId, cancelled);
        return cancelled;
    }

    private static string AssertSupersessionNote(Goal goal, TaskId cancelledTask, TaskId upstream) =>
        Assert.Single(goal.Timeline, item =>
            item.TaskId == cancelledTask && item.Kind == ProgressKind.TaskNote &&
            item.Message.Contains("cancelled because an upstream route superseded it", StringComparison.Ordinal) &&
            item.Message.Contains(upstream.Value, StringComparison.Ordinal)).Message;

    private static TaskVerificationRecord PassingVerification(string root) =>
        new("focused test", root, 0, "passed", "", DateTimeOffset.UtcNow);

    private static async Task AssertDecision(
        CollaborationItemStore decisions,
        Goal goal,
        OperatorIntentRecord intent,
        string outcome,
        OperatorActorKind actorKind)
    {
        var state = await decisions.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.NotNull(state?.Receipt);
        Assert.Equal(EffectReceiptStatus.Applied, state!.Effect!.Status);
        Assert.Single(state.Receipt!.EvidenceHashes);
        Assert.True(OperatorActorIdentity.TryParse(state.Receipt.ActorId, out var actor, out var parsedKind));
        Assert.Equal(intent.Actor, actor);
        Assert.Equal(actorKind, parsedKind);
        Assert.Equal(intent.Channel, state.Receipt.Channel);
        Assert.Single(goal.Timeline.Where(item =>
            item.OperatorIntentApplied?.DecisionId == state.Receipt.Id &&
            item.OperatorIntentApplied.Outcome == outcome));
    }

    private static async Task WithHarness(
        Func<Harness, Task> action,
        Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord>? cancelLatestProcess = null)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mcg-adjudicate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try { await action(new Harness(root, cancelLatestProcess)); }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    private sealed class Harness
    {
        internal const long Version = 7;
        internal Harness(
            string root, Func<AgentOrchestratorKernel, GoalId, TaskId, TaskProcessRecord>? cancelLatestProcess)
        {
            Root = root;
            Store = new SqliteOperatorIntentStore(Path.Combine(root, "operator-intents.db"), Path.Combine(root, "logs"));
            Decisions = CollaborationItemStore.ForDirectory(root);
            Resolver = new AdjudicationEvidenceResolver(root);
            Coordinator = new OperatorIntentCoordinator(
                Store,
                decisions: Decisions,
                goalStateVersionResolver: _ => Version,
                evidenceResolver: Resolver)
            {
                CancelLatestProcess = cancelLatestProcess ??
                    ((_, _, _) => throw new InvalidOperationException("Unexpected dispatch cancellation in adjudication test."))
            };
        }

        internal string Root { get; }
        internal SqliteOperatorIntentStore Store { get; }
        internal CollaborationItemStore Decisions { get; }
        internal AdjudicationEvidenceResolver Resolver { get; }
        internal OperatorIntentCoordinator Coordinator { get; }

        internal async Task<OperatorIntentRecord> Enqueue(
            Goal goal,
            TaskSpec task,
            AdjudicateOperatorIntentPayload payload,
            OperatorActorKind actorKind = OperatorActorKind.Human)
        {
            var id = Guid.NewGuid().ToString("N");
            return await Store.EnqueueAsync(new OperatorIntentRecord(
                id,
                id,
                OperatorIntentVerbs.Adjudicate,
                goal.Id.Value,
                task.Id.Value,
                JsonSerializer.Serialize(payload, JsonOptions),
                [],
                "operator",
                "cli",
                "local-process",
                DateTimeOffset.UtcNow,
                ActorKind: actorKind));
        }
    }
}
