using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe. Each walk owns its goal and each Git case uses a private repository.
public sealed class MainDriftDispatchGateTests : AcceptanceCohortWorkflowTests
{
    private const string MainRevision = "current-main";
    private const string GoalRevision = "current-goal";
    private static readonly MainDriftSymbolCollision Collision =
        new("RepeatedPolicy", "src/GoalPolicy.cs", "main-policy-commit", "src/MainPolicy.cs");

    [Theory]
    [InlineData(AgentRole.Tester, true)]
    [InlineData(AgentRole.Tester, false)]
    [InlineData(AgentRole.Reviewer, true)]
    [InlineData(AgentRole.Reviewer, false)]
    public void Evaluate_HoldsForEitherKindOfDrift(AgentRole role, bool conflictOnly)
    {
        var receipt = new MainDriftReceipt(GoalId.New(), MainRevision, GoalRevision, "base",
            conflictOnly ? ["src/Conflict.cs"] : [], conflictOnly ? [] : [Collision]);

        var decision = MainDriftDispatchGate.Evaluate(receipt, MainRevision, GoalRevision, role);

        Assert.True(decision.Hold);
        Assert.Contains(conflictOnly ? "src/Conflict.cs" : Collision.Identifier, decision.Reason);
    }

    [Fact]
    public void Evaluate_ReasonNamesEveryConflictAndCollisionField()
    {
        var receipt = new MainDriftReceipt(GoalId.New(), MainRevision, GoalRevision, "base",
            ["src/FirstConflict.cs", "src/SecondConflict.cs"],
            [Collision, new("DuplicatedMapper", "src/GoalMapper.cs", "main-mapper-commit", "src/MainMapper.cs")]);

        var decision = MainDriftDispatchGate.Evaluate(receipt, MainRevision, GoalRevision, AgentRole.Tester);

        Assert.True(decision.Hold);
        Assert.All(receipt.ConflictPaths, path => Assert.Contains(path, decision.Reason));
        Assert.All(receipt.Collisions, collision =>
        {
            Assert.Contains(collision.Identifier, decision.Reason);
            Assert.Contains(collision.GoalPath, decision.Reason);
            Assert.Contains(collision.MainCommit, decision.Reason);
            Assert.Contains(collision.MainPath, decision.Reason);
        });
    }

    [Theory]
    [InlineData(AgentRole.Tester, "missing", 1)]
    [InlineData(AgentRole.Tester, "stale-main", 1)]
    [InlineData(AgentRole.Tester, "stale-goal", 1)]
    [InlineData(AgentRole.Tester, "clean", 1)]
    [InlineData(AgentRole.Reviewer, "missing", 1)]
    [InlineData(AgentRole.Reviewer, "stale-main", 1)]
    [InlineData(AgentRole.Reviewer, "stale-goal", 1)]
    [InlineData(AgentRole.Reviewer, "clean", 1)]
    [InlineData(AgentRole.Developer, "drift", 0)]
    [InlineData(AgentRole.Researcher, "drift", 0)]
    [InlineData(AgentRole.Planner, "drift", 0)]
    [InlineData(AgentRole.Ideation, "drift", 0)]
    public void NegativeControls_ProceedAndStartDispatch(AgentRole role, string receiptState, int expectedReads)
    {
        var goal = CreateAssignedGoal(role);
        var drift = new MainDriftReceipt(goal.Id, MainRevision, GoalRevision, "base", ["src/Conflict.cs"], [Collision]);
        var receipt = receiptState switch
        {
            "missing" => null,
            "stale-main" => drift with { MainRevision = "old-main" },
            "stale-goal" => drift with { GoalRevision = "old-goal" },
            "clean" => drift with { ConflictPaths = [], Collisions = [] },
            "drift" => drift,
            _ => throw new ArgumentOutOfRangeException(nameof(receiptState), receiptState, "Unknown receipt state.")
        };
        var reads = 0;
        var dispatches = 0;
        var driver = CreateDriver(_ => dispatches++);
        driver.ReadMainDriftObservation = candidate =>
        {
            Assert.Same(goal, candidate);
            reads++;
            return (receipt, MainRevision, GoalRevision);
        };

        var decision = MainDriftDispatchGate.Evaluate(receipt, MainRevision, GoalRevision, role);
        var advance = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

        Assert.False(decision.Hold);
        Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
        Assert.Equal(1, dispatches);
        Assert.Equal(expectedReads, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReviewerCollision_HoldsAndRecordsGateReason(bool ideationFirst)
    {
        AgentDefinition[] agents =
        [
            AgentCatalog.AnthropicDefault().GetRequired(AgentRole.Ideation),
            AgentCatalog.Default().GetRequired(AgentRole.Reviewer)
        ];
        var goal = ideationFirst
            ? CreateAssignedGoal(agents, AgentRole.Ideation, AgentRole.Reviewer)
            : CreateAssignedGoal(agents, AgentRole.Reviewer);
        var batch = DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(goal, agents);
        Assert.All(goal.Tasks, task => Assert.Contains(task.Id, batch.TaskIds));

        var repo = CreateAcceptanceCohortRepository();
        try
        {
            var (_, receipt, store) = WriteMatchingCollision(repo, goal.Id);
            var startedTasks = new List<TaskId>();
            var driver = CreateDriver(candidate => startedTasks.AddRange(
                DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(candidate, agents).TaskIds), dispatchAgents: agents);
            driver.ReadMainDriftObservation = candidate =>
                MainDriftDispatchIntegration.ObserveMainDrift(store, repo, TrunkBranchName.Default, candidate.Id);
            var expected = MainDriftDispatchGate.Evaluate(receipt, receipt.MainRevision, receipt.GoalRevision, AgentRole.Reviewer);

            var advance = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            var held = Assert.IsType<ConductorAdvanceOutcome.Held>(advance.Outcome);
            var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
            Assert.Equal(DispatchStartPolicy.StageName, decision.Stage);
            Assert.Equal("Hold", decision.Action);
            Assert.Equal("read-only-integration-hold", decision.DiscriminatingEvidence);
            Assert.Equal(expected.Reason, held.Reason);
            Assert.Equal(expected.Reason, decision.Reason);
            Assert.Equal(expected.Reason,
                Assert.Single(decision.Facts, fact => fact.Name == "readOnlyIntegrationHoldReason").Value);
            Assert.Empty(startedTasks);

            string[] factNames =
            [
                "goalId", "unreconciledTaskIdPrefix", "leaseRecoveryStatus", "concurrentLeaseRefusal",
                "integrationCanDispatch", "integrationMessage", "readOnlyIntegrationHoldReason",
                "startOutcomeCategory", "startOutcomeReason", "readinessVerdict", "readinessReason",
                "cancelledPredecessorBlocker", "assignedTasksBlockedReason",
                "workspacePreparationLeaseUnavailableMessage", "workspacePreparationFailureMessage"
            ];
            Assert.Equal(factNames, decision.Facts.Select(fact => fact.Name));
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameProviderReviewerCollision_RespectsPendingIdeationIntent(bool ideationHeld)
    {
        var agents = AgentCatalog.Default().Agents;
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateAssignedGoal(kernel, agents, AgentRole.Ideation, AgentRole.Reviewer);
        var ideation = goal.Tasks[0];
        var reviewer = goal.Tasks[1];
        Assert.Equal(ideation.Id, Assert.Single(DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(goal, agents).TaskIds));

        var repo = CreateAcceptanceCohortRepository();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(repo);
            var profiles = WorkerProfileCatalog.Default();
            var intents = SqliteOperatorIntentStore.ForDirectories(workspace.OrchestratorDirectory, workspace.LogDirectory);
            if (ideationHeld)
            {
                var intent = await intents.EnqueueAsync(new OperatorIntentRecord(
                    Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), OperatorIntentVerbs.Retry,
                    goal.Id.Value, ideation.Id.Value, "{}", [], "operator", "cli", "local-process", DateTimeOffset.UtcNow));
                Assert.Equal(OperatorIntentStatus.Pending, intent.Status);
                Assert.Contains(ideation.Id.Value, intents.ListHeldTaskIds(goal.Id.Value));
            }

            var selectedTask = ideationHeld ? reviewer : ideation;
            var policy = ConductorAutonomyPolicy.Permissive;
            IReadOnlySet<TaskId> Preview(Goal candidate) => GoalDispatchOperations.PreviewSubscriptionStartTaskIds(
                kernel, workspace, candidate, agents, profiles, policy.AllowsAutonomousHighRiskOwnership, DateTimeOffset.UtcNow, null);
            Assert.Equal(selectedTask.Id, Assert.Single(Preview(goal)));

            var (_, receipt, _) = WriteMatchingCollision(repo, goal.Id);
            var startedTasks = new List<TaskId>();
            var driver = CreateDriver(candidate => startedTasks.AddRange(Preview(candidate)));
            MainDriftDispatchIntegration.Configure(driver, kernel, workspace, agents, profiles, () => DateTimeOffset.UtcNow);
            var observe = driver.ReadMainDriftObservation!;
            var reads = 0;
            driver.ReadMainDriftObservation = candidate =>
            {
                reads++;
                return observe(candidate);
            };

            var advance = driver.AdvanceOnce(goal, policy);

            if (ideationHeld)
            {
                var held = Assert.IsType<ConductorAdvanceOutcome.Held>(advance.Outcome);
                var expected = MainDriftDispatchGate.Evaluate(receipt, receipt.MainRevision, receipt.GoalRevision, AgentRole.Reviewer);
                Assert.Equal(expected.Reason, held.Reason);
                Assert.Equal(expected.Reason, Assert.IsType<PolicyDecisionRecord>(held.Decision).Reason);
                Assert.Empty(startedTasks);
                Assert.Equal(1, reads);
            }
            else
            {
                Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
                Assert.Equal(ideation.Id, Assert.Single(startedTasks));
                Assert.Equal(0, reads);
            }
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    [Fact]
    public void DeveloperDispatch_IntegratesCleanMainDespiteStoredCollision()
    {
        var goal = CreateAssignedGoal(AgentRole.Reviewer, AgentRole.Developer);
        var repo = CreateAcceptanceCohortRepository();
        try
        {
            var (worktree, receipt, store) = WriteMatchingCollision(repo, goal.Id);
            var stored = Assert.IsType<MainDriftReceipt>(store.Read(goal.Id));
            Assert.Equal(Assert.Single(receipt.Collisions), Assert.Single(stored.Collisions));
            var dispatchHeads = new List<string>();
            var reads = 0;
            var driver = CreateDriver(_ => dispatchHeads.Add(RunGitOutput(worktree, "rev-parse", "HEAD").Trim()),
                candidate => ConductorDriver.IntegrateMainBeforeDispatch(repo, candidate, AgentRole.Developer, TrunkBranchName.Default));
            driver.ReadMainDriftObservation = candidate =>
            {
                reads++;
                return MainDriftDispatchIntegration.ObserveMainDrift(store, repo, TrunkBranchName.Default, candidate.Id);
            };

            var advance = driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive);

            Assert.IsType<ConductorAdvanceOutcome.Executed>(advance.Outcome);
            var dispatchedHead = Assert.Single(dispatchHeads);
            Assert.Equal($"Integrate {TrunkBranchName.Default} into {GoalWorktrees.BranchName(goal.Id)} before Developer dispatch",
                RunGitOutput(worktree, "show", "-s", "--format=%s", dispatchedHead).Trim());
            Assert.Equal(new[] { receipt.GoalRevision, receipt.MainRevision },
                RunGitOutput(worktree, "show", "-s", "--format=%P", dispatchedHead).Trim().Split(' '));
            Assert.Equal(0, reads);
        }
        finally
        {
            DeleteDirectory(repo);
        }
    }

    private static Goal CreateAssignedGoal(params AgentRole[] roles) =>
        CreateAssignedGoal(AgentCatalog.Default().Agents, roles);

    private static Goal CreateAssignedGoal(IReadOnlyList<AgentDefinition> agents, params AgentRole[] roles) =>
        CreateAssignedGoal(new AgentOrchestratorKernel(), agents, roles);

    private static Goal CreateAssignedGoal(AgentOrchestratorKernel kernel, IReadOnlyList<AgentDefinition> agents, params AgentRole[] roles)
    {
        var goal = kernel.CreateGoal("Dispatch with a stored main drift receipt",
            roles.Select(role => new TaskSpec(TaskId.New(), $"Assigned {role} work", role)).ToArray());
        kernel.ActivateGoal(goal.Id, agents);
        Assert.Equal(roles, goal.Tasks.Select(task => task.RequiredRole));
        Assert.All(goal.Tasks, task => Assert.Equal(WorkTaskStatus.Assigned, task.Status));
        return goal;
    }

    private static (string Worktree, MainDriftReceipt Receipt, MainDriftReceiptStore Store) WriteMatchingCollision(
        string repo, GoalId goalId)
    {
        var mergeBase = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
        var goalHead = CreateWorktreeCandidate(repo, goalId, "GoalPolicy.cs", "class RepeatedPolicy { }");
        var worktree = GoalWorktrees.Ensure(repo, goalId);
        File.WriteAllText(Path.Combine(repo, "MainPolicy.cs"), "class RepeatedPolicy { }");
        RunGit(repo, "add", "MainPolicy.cs");
        RunGit(repo, "commit", "-m", "Add main policy");
        var mainHead = RunGitOutput(repo, "rev-parse", "HEAD").Trim();
        var receipt = new MainDriftReceipt(goalId, mainHead, goalHead, mergeBase, [],
            [new("RepeatedPolicy", "GoalPolicy.cs", mainHead, "MainPolicy.cs")]);
        var store = new MainDriftReceiptStore(Path.Combine(repo, ".orchestrator"));
        store.Write(receipt);
        return (worktree, receipt, store);
    }

    private static ConductorDriver CreateDriver(
        Action<Goal> start, Func<Goal, DeveloperBranchIntegrationResult>? integrateDeveloper = null,
        IReadOnlyList<AgentDefinition>? dispatchAgents = null) => new(
        getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
        getRunningPaidWorkerCount: () => 0,
        createWorkspace: _ => throw new InvalidOperationException("Unexpected workspace creation."),
        dispatchAndStart: candidate =>
        {
            start(candidate);
            return DispatchStartOutcome.Started();
        },
        startRecordedDispatches: _ => throw new InvalidOperationException("Unexpected recorded dispatch."),
        buildServerShutdown: null,
        runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected acceptance verification."),
        runAdvisorySemanticAcceptance: null,
        retryTask: null,
        recordTaskNote: null,
        recordCriterionRetryFeedback: null,
        clearCriterionRetryFeedback: null,
        rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected landing rebase."),
        land: (_, _) => throw new InvalidOperationException("Unexpected landing."),
        afterSuccessfulLanding: null,
        record: _ => throw new InvalidOperationException("Unexpected goal recording."),
        cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
        writeEscalation: (_, _, reason) => throw new InvalidOperationException($"Unexpected escalation: {reason}"),
        classifyChangeRisk: _ => null,
        integrateMainBeforeDeveloperDispatch: integrateDeveloper)
        {
            SelectMainDriftDispatchTaskIds = (goal, policy) => DispatchReadinessRules.SelectFirstParallelSafeAssignedBatch(
                goal, dispatchAgents ?? AgentCatalog.Default().Agents, policy.AllowsAutonomousHighRiskOwnership).TaskIds
        };
}
