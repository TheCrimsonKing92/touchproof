using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using System.Text.Json;

internal static class SliceBatchExecutionFixture
{
    internal static Goal CreateBatch(
        AgentOrchestratorKernel kernel,
        OrchestratorWorkspace workspace,
        IReadOnlyList<AgentDefinition> agents,
        IModelProviderRegistry providers)
    {
        using var samples = PlanSampleProviderBridge.Use(providers);
        var profiles = WorkerProfileCatalog.Default();
        Goal? currentGoal = null;

        CaptureConsole(() => CliCommandDispatcher.ExecuteCommand(
            ["plan", "Implement three slices", "--slice-batch", "--confirm-plan", "--epic", CliCommandTestBase.SeedCreationEpic(workspace)],
            kernel,
            workspace,
            ref agents,
            providers,
            ref profiles,
            ref currentGoal));

        return Xunit.Assert.Single(kernel.Goals.Where(goal => goal.SliceBatchParentId is null));
    }

    internal static ConductorDriver CreateDriver(
        AgentOrchestratorKernel kernel,
        ICollection<GoalId> workspaceCreations,
        ICollection<GoalId> dispatches,
        string? repository = null,
        Action<Goal>? beforeDispatch = null)
    {
        var driver = new ConductorDriver(
            getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
            getRunningPaidWorkerCount: () => dispatches.Count,
            createWorkspace: goal =>
            {
                workspaceCreations.Add(goal.Id);
                return "unused";
            },
            dispatchAndStart: goal =>
            {
                beforeDispatch?.Invoke(goal);
                dispatches.Add(goal.Id);
                return DispatchStartOutcome.Started();
            },
            startRecordedDispatches: null,
            buildServerShutdown: null,
            runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
            runAdvisorySemanticAcceptance: null,
            retryTask: null,
            recordTaskNote: null,
            recordCriterionRetryFeedback: null,
            clearCriterionRetryFeedback: null,
            rebaseOntoMain: _ => new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.AlreadyFastForwardable,
                "goal/test",
                "Current.",
                [],
                null),
            land: (goal, _) => new LandingResult(
                goal.Id.Value,
                goal.Id.Value[..8],
                new LandingDecision.Promote(),
                "integration",
                true,
                "Landed."),
            afterSuccessfulLanding: null,
            record: _ => { },
            cleanup: _ => new GoalWorktreeRemoveResult("Clean.", null, [], null),
            writeEscalation: (_, _, _) => { },
            classifyChangeRisk: _ => null);
        driver.SliceBatchParentExecutionGuard = new SliceBatchParentExecutionGuard(() => kernel.Goals);
        driver.SliceBatchAdmissionEvaluator = new SliceBatchAdmissionEvaluator(
            () => kernel.Goals,
            _ => [],
            kernel.RecordGoalPolicyDecision,
            new SliceBatchSiblingDependencyCoordinator(repository));
        return driver;
    }

    internal static (
        AgentOrchestratorKernel Kernel,
        OrchestratorWorkspace Workspace,
        IReadOnlyList<AgentDefinition> Agents,
        IModelProviderRegistry Providers) CreateContext(string plannerOutput)
    {
        var root = Path.Combine(Path.GetTempPath(), "mcg-slice-batch-execution", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var workspace = OrchestratorWorkspace.ForDirectory(root);
        var kernel = new AgentOrchestratorKernel();
        var planner = new AgentDefinition(
            AgentId.New(),
            "Test-Planner",
            AgentRole.Planner,
            new ModelProfile("Fake", "fake-plan-model", ModelCapability.Text, SubscriptionMode.ApiKey),
            ExecutionPolicy: AgentExecutionPolicy.ApiOnly);
        var developer = new AgentDefinition(
            AgentId.New(),
            "Test-Developer",
            AgentRole.Developer,
            new ModelProfile("Fake", "fake-dev-model", ModelCapability.Text, SubscriptionMode.ApiKey),
            ExecutionPolicy: AgentExecutionPolicy.ApiOnly);
        var reviewer = new AgentDefinition(
            AgentId.New(), "Test-Reviewer", AgentRole.Reviewer,
            new ModelProfile("Fake", "fake-review-model", ModelCapability.Text, SubscriptionMode.ApiKey),
            ExecutionPolicy: AgentExecutionPolicy.ApiOnly);
        var streamReviewer = reviewer with { Id = AgentId.New(), Name = "Test-Stream-Reviewer" };
        IReadOnlyList<AgentDefinition> agents = [planner, developer, reviewer, streamReviewer];
        IModelProviderRegistry providers = new InMemoryModelProviderRegistry([
            new FakeSmokeProvider(plannerOutput, providerName: "Fake")
        ]);
        ModelFunctionCatalogStore.Save(workspace.ModelFunctionCatalogPath, new ModelFunctionCatalog([
            new ModelFunctionBinding(
                ModelFunctionPurposes.SpecRefiner,
                ModelLane.CheapApi,
                new ModelProfile("missing-provider", "fake-model", ModelCapability.Text, SubscriptionMode.ApiKey))
        ]));
        return (kernel, workspace, agents, providers);
    }

    internal const string DisjointSliceBatchJson = """
        ```json
        [{"id":"g1","objective":"Implement feature A.\n\nTarget files/scopes:\nScope confidence: precise\nIncludes:\n- src/FeatureA/A.cs","dependsOn":[]},{"id":"g2","objective":"Implement feature B.\n\nTarget files/scopes:\nScope confidence: precise\nIncludes:\n- src/FeatureB/B.cs","dependsOn":[]},{"id":"g3","objective":"Implement feature C.\n\nTarget files/scopes:\nScope confidence: precise\nIncludes:\n- src/FeatureC/C.cs","dependsOn":[]}]
        ```
        """;
}
