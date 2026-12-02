using Mcg.AgentOrchestrator.Core;

// Parallel-safe: each scenario owns its kernel and clock.
public sealed class RevisedBriefCompletedPlannerReopeningTests
{
    private const string OriginalCriterion = "The summary is at most 40 percent of the source.";
    private const string RevisedCriterion = "The summary is at most 60 percent of the source.";

    [Fact]
    public void NumericBarRevisionReopensCompletedPlannerAndRefusesDownstreamDispatch()
    {
        var scenario = new Scenario();
        var planner = scenario.Planner;
        var originalDispatch = Assert.Single(planner.DispatchHistory);
        Assert.Equal(1, originalDispatch.BriefVersion);
        var originalVerification = Assert.IsType<TaskVerificationRecord>(planner.LastVerification);
        Assert.True(originalVerification.Succeeded);

        var revision = scenario.ReviseBrief(RevisedCriterion);

        Assert.True(revision.RefinedCriteriaReDerived);
        Assert.Equal(2, scenario.Goal.AuthoritativeRefinedSpecVersion!.BriefVersion);
        Assert.Equal(RevisedCriterion, Assert.Single(scenario.Goal.RefinedSpec!.AcceptanceCriteria));
        Assert.Equal(WorkTaskStatus.Assigned, planner.Status);
        Assert.Null(planner.LastVerification);
        Assert.Same(originalVerification, Assert.Single(planner.VerificationHistory));
        Assert.Same(originalDispatch, Assert.Single(planner.DispatchHistory));
        Assert.Contains(planner.Id, revision.NotYetStartedTaskIds);
        Assert.Contains(scenario.Goal.Timeline, entry => entry.TaskId == planner.Id &&
            entry.Kind == ProgressKind.TaskNote && entry.Message.Contains("Planner must re-plan", StringComparison.Ordinal) &&
            entry.Message.Contains("dispatch brief v1", StringComparison.Ordinal) &&
            entry.Message.Contains("current brief v2", StringComparison.Ordinal));
        AssertDownstreamDispatchRefused(scenario);

        AssertSupersededCompletionIgnored(scenario, originalVerification, WorkTaskStatus.Assigned);

        scenario.Dispatch(planner);
        Assert.Equal(2, planner.LastDispatch!.BriefVersion);
        Assert.Equal(WorkTaskStatus.Running, planner.Status);
        AssertDownstreamDispatchRefused(scenario);

        AssertSupersededCompletionIgnored(scenario, originalVerification, WorkTaskStatus.Running);
        AssertSupersededCompletionIgnored(scenario, originalVerification with { DispatchAttemptAt = null }, WorkTaskStatus.Running);

        scenario.CompletePlanner();
        foreach (var task in scenario.Downstream)
        {
            scenario.Dispatch(task);
            Assert.Equal(2, Assert.Single(task.DispatchHistory).BriefVersion);
        }
    }

    [Fact]
    public void UnchangedCriteriaRevisionKeepsCompletedPlannerAndVerification()
    {
        var scenario = new Scenario();
        var originalVerification = scenario.Planner.LastVerification;

        var revision = scenario.ReviseBrief(OriginalCriterion);

        Assert.False(revision.RefinedCriteriaReDerived);
        Assert.Equal(1, scenario.Goal.AuthoritativeRefinedSpecVersion!.BriefVersion);
        AssertCompletedPlannerPreserved(scenario, originalVerification);
    }

    [Theory]
    [InlineData(WorkTaskStatus.Running)]
    [InlineData(WorkTaskStatus.Completed)]
    public void StartedDownstreamTaskKeepsCompletedPlanner(WorkTaskStatus status)
    {
        var scenario = new Scenario();
        var originalVerification = scenario.Planner.LastVerification;
        var developer = scenario.Downstream[0];
        scenario.Dispatch(developer);
        if (status == WorkTaskStatus.Completed)
            scenario.Kernel.ReportTaskProgress(scenario.Goal.Id, developer.Id, status, "Implementation complete.");
        Assert.Equal(status, developer.Status);

        var revision = scenario.ReviseBrief(RevisedCriterion);

        Assert.True(revision.RefinedCriteriaReDerived);
        Assert.Equal(status, developer.Status);
        AssertCompletedPlannerPreserved(scenario, originalVerification);
    }

    private static void AssertSupersededCompletionIgnored(
        Scenario scenario, TaskVerificationRecord replay, WorkTaskStatus expectedStatus)
    {
        scenario.Kernel.RecordDispatchExecutionResult(scenario.Goal.Id, scenario.Planner.Id, replay);

        Assert.Equal(expectedStatus, scenario.Planner.Status);
        Assert.Null(scenario.Planner.LastVerification);
        Assert.Single(scenario.Planner.VerificationHistory);
        AssertDownstreamDispatchRefused(scenario);
    }

    private static void AssertDownstreamDispatchRefused(Scenario scenario)
    {
        foreach (var task in scenario.Downstream)
        {
            var exception = Assert.Throws<InvalidOperationException>(() => scenario.Dispatch(task));
            Assert.Contains(scenario.Planner.Id.Value, exception.Message, StringComparison.Ordinal);
            Assert.Equal(WorkTaskStatus.Assigned, task.Status);
            Assert.Null(task.LastDispatch);
            Assert.Empty(task.DispatchHistory);
        }
    }

    private static void AssertCompletedPlannerPreserved(Scenario scenario, TaskVerificationRecord? originalVerification)
    {
        Assert.NotNull(originalVerification);
        Assert.Equal(WorkTaskStatus.Completed, scenario.Planner.Status);
        Assert.Same(originalVerification, scenario.Planner.LastVerification);
        Assert.DoesNotContain(scenario.Goal.Timeline, entry => entry.TaskId == scenario.Planner.Id &&
            entry.Kind == ProgressKind.TaskNote && entry.Message.Contains("Planner must re-plan", StringComparison.Ordinal));
    }

    private sealed class Scenario
    {
        private readonly FakeClock _clock = new();

        public Scenario()
        {
            Kernel = new(_clock);
            const string objective = "Summarize the source.";
            Goal = Kernel.CreateGoal(WithCriterion(objective, OriginalCriterion), [Planner, .. Downstream]);
            Kernel.RecordGoalRefinement(Goal.Id,
                new RefinedSpec(objective, [OriginalCriterion], VerificationClass.TestVerifiable, [], []));
            Kernel.ActivateGoal(Goal.Id, DefaultAgents());
            Dispatch(Planner);
            CompletePlanner();
        }

        public AgentOrchestratorKernel Kernel { get; }
        public Goal Goal { get; }
        public TaskSpec Planner { get; } = new(TaskId.New(), "Plan the work", AgentRole.Planner);
        public TaskSpec[] Downstream { get; } =
        [
            new(TaskId.New(), "Implement the plan", AgentRole.Developer),
            new(TaskId.New(), "Test the change", AgentRole.Tester),
            new(TaskId.New(), "Review the change", AgentRole.Reviewer),
        ];

        public GoalBriefRevisionResult ReviseBrief(string criterion)
        {
            _clock.Advance();
            return Kernel.ReviseGoalBrief(Goal.Id, WithCriterion("Summarize the provided source.", criterion));
        }

        public void Dispatch(TaskSpec task)
        {
            _clock.Advance();
            Kernel.RecordTaskDispatch(Goal.Id, task.Id,
                new TaskDispatchRecord("fixture", "inspect", "C:\\fixture", _clock.UtcNow));
        }

        public void CompletePlanner()
        {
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
            var dispatch = Assert.IsType<TaskDispatchRecord>(Planner.LastDispatch);
            _clock.Advance();
            Kernel.RecordDispatchExecutionResult(Goal.Id, Planner.Id,
                new TaskVerificationRecord(dispatch.Command, dispatch.WorkingDirectory, 0, output, "", _clock.UtcNow,
                    WorkerResultPresent: true, DispatchAttemptAt: dispatch.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Completed, Planner.Status);
        }

        private static string WithCriterion(string objective, string criterion) =>
            $"{objective}\n\n## Acceptance criteria\n\n1. {criterion}";
    }
}
