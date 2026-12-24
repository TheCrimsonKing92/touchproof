using Mcg.AgentOrchestrator.Core;

// Parallel-safe: in-memory providers and kernels, no external calls or shared state.
public sealed class PlannerEvidenceApiBatchTests
{
    private const string Batch = """
        PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"history","availability":"never-recorded","needed":"Retrieve evidence","reason":"Missing receipt"}
        PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"tests","availability":"post-implementation","owner":"acceptance","tests":["CandidateTests"],"needed":"Execute candidate tests","reason":"Candidate required"}
        PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"live","availability":"post-implementation","owner":"operator","needed":"Observe live behavior","reason":"Operator check"}
        """;

    [Fact]
    public Task ApiBatch_RecordsFutureSiblingsBeforeBlockingOnHistory() => AssertCurrentBriefBatchAsync();

    private static async Task AssertCurrentBriefBatchAsync()
    {
        var (kernel, goal, planner, agents) = Create();
        var provider = new ControlledProvider();
        var runner = new AgentTaskRunner(kernel, agents, new InMemoryModelProviderRegistry([provider]));
        await runner.RunAsync(goal.Id, planner.Id, TestContext.Current.CancellationToken);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, planner.Status);
        Assert.Single(kernel.GetPendingBlockingHumanInput(goal.Id));
        Assert.Equal(2, kernel.HumanInputRequests.Count);
        Assert.Single(goal.GateTestObligations);
        Assert.All(kernel.HumanInputRequests, item => Assert.Equal(goal.AuthoritativeBrief.Version, item.PlannerIdentity!.BriefVersion));
        Assert.Equal(goal.AuthoritativeBrief.Version, Assert.Single(goal.GateTestObligations).PlannerIdentity!.BriefVersion);
    }

    [Fact]
    public async Task ApiCompletion_BriefRevisedWhileProviderWasRunning_RequeuesPlannerOnCurrentBrief()
    {
        var (kernel, goal, planner, agents) = Create();
        const string revised = "New authoritative planning brief";
        var provider = new ControlledProvider(() =>
        {
            Assert.Equal(GoalStatus.Active, goal.Status);
            kernel.ReviseGoalBrief(goal.Id, revised);
            Assert.Equal(GoalStatus.Active, goal.Status);
        });
        var runner = new AgentTaskRunner(kernel, agents, new InMemoryModelProviderRegistry([provider]));
        await runner.RunAsync(goal.Id, planner.Id, TestContext.Current.CancellationToken);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        Assert.Empty(kernel.HumanInputRequests);
        Assert.Empty(goal.GateTestObligations);
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Null(planner.LastVerification);
        Assert.Equal(GoalStatus.Active, goal.Status);
        Assert.DoesNotContain(goal.Timeline, item => item.TaskId == planner.Id && item.Kind is ProgressKind.TaskFailed or ProgressKind.TaskRetried);
        Assert.Contains(goal.Timeline, item => item.TaskId == planner.Id && item.Kind == ProgressKind.TaskNote &&
            item.Message == "Planner must re-plan: dispatch brief v1 was superseded by current brief v2.");

        kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("fixture", "plan", @"C:\fixture", DateTimeOffset.UtcNow));
        Assert.Equal(2, planner.LastDispatch!.BriefVersion);
        Assert.Equal(revised, planner.LastDispatch.BriefSnapshot);
        Assert.Equal(GoalStatus.Active, goal.Status);
    }

    [Fact]
    public async Task Revision_WithoutInFlightPlannerRound_LeavesTaskRecordsUnchanged()
    {
        await AssertCurrentBriefBatchAsync();

        var (kernel, goal, planner, _) = Create();
        var start = DateTimeOffset.UtcNow;
        kernel.RecordTaskDispatch(goal.Id, planner.Id, new TaskDispatchRecord("fixture", "plan", @"C:\fixture", start));
        const string output = """
            WORKER_RESULT:
            files: none
            commands: inspect
            tests: not-run - Planner
            commit: none
            blockers: none
            model_fit: fixture/model - adequate
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        kernel.RecordDispatchExecutionResult(goal.Id, planner.Id, new TaskVerificationRecord(
            "plan", @"C:\fixture", 0, output,
            "", start.AddTicks(1), WorkerResultPresent: true, DispatchAttemptAt: start));
        Assert.Equal(WorkTaskStatus.Completed, planner.Status);
        Assert.NotNull(planner.LastVerification);
        var before = goal.Tasks.Select(task => (task.Id, task.Status, task.LastDispatch, task.LastVerification,
            Dispatches: task.DispatchHistory.Count, Verifications: task.VerificationHistory.Count)).ToArray();

        kernel.ReviseGoalBrief(goal.Id, "Revised after planning finished");

        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        Assert.Equal(before.Length, goal.Tasks.Count);
        foreach (var prior in before)
        {
            var task = kernel.GetTask(goal.Id, prior.Id);
            Assert.Equal(prior.Status, task.Status);
            Assert.Same(prior.LastDispatch, task.LastDispatch);
            Assert.Same(prior.LastVerification, task.LastVerification);
            Assert.Equal(prior.Dispatches, task.DispatchHistory.Count);
            Assert.Equal(prior.Verifications, task.VerificationHistory.Count);
        }
    }

    [Fact]
    public async Task UnrefinedGoal_RejectsVersionedEvidenceWithActionableDiagnostic()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation", AgentRole.Planner);
        var goal = kernel.CreateGoal("Evidence requires authoritative criteria", [planner]);
        var agents = DefaultAgents();
        kernel.ActivateGoal(goal.Id, agents);
        // A single valid object still needs criteria when the API host binds a brief version.
        var provider = new ControlledProvider(output: Batch.Split('\n')[0]);
        var runner = new AgentTaskRunner(kernel, agents, new InMemoryModelProviderRegistry([provider]));

        Assert.Null(goal.RefinedSpec);
        await runner.RunAsync(goal.Id, planner.Id, TestContext.Current.CancellationToken);

        Assert.Equal(1, provider.Calls);
        Assert.NotNull(planner.LastExecution);
        Assert.Empty(kernel.HumanInputRequests);
        Assert.Empty(goal.GateTestObligations);
        Assert.Equal(WorkTaskStatus.Failed, planner.Status);
        Assert.Contains(goal.Timeline, item => item.TaskId == planner.Id && item.Message ==
            "Typed Planner evidence requires authoritative acceptance criteria for range validation; refine the brief and replan.");
    }

    private static (AgentOrchestratorKernel, Goal, TaskSpec, IReadOnlyList<AgentDefinition>) Create()
    {
        var kernel = new AgentOrchestratorKernel();
        var planner = new TaskSpec(TaskId.New(), "Plan the implementation", AgentRole.Planner);
        var goal = kernel.CreateGoal("Independent evidence requirements", [planner, new(TaskId.New(), "Implement", AgentRole.Developer)]);
        kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("Preserve the evidence requirements", ["Acceptance executes candidate checks"], VerificationClass.TestVerifiable, [], []));
        var agents = DefaultAgents();
        kernel.ActivateGoal(goal.Id, agents);
        return (kernel, goal, planner, agents);
    }

    private sealed class ControlledProvider(Action? duringCall = null, string output = Batch) : IModelProvider
    {
        public string ProviderName => "OpenAI";
        internal int Calls { get; private set; }
        public Task<ModelResponse> CompleteAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            duringCall?.Invoke();
            return Task.FromResult(new ModelResponse(output, new ModelUsage(1, 1), "stop"));
        }
    }
}
