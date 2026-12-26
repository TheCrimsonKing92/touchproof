using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;
using Input = Mcg.AgentOrchestrator.Core.PlannerEvidenceWaitInput;
using State = Mcg.AgentOrchestrator.Core.PlannerEvidenceWaitState;
using static Mcg.AgentOrchestrator.Core.PlannerEvidenceWaitSpec;

public sealed class PlannerEvidenceWaitModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly Input[] Inputs =
    [
        new Input.Answer(), new Input.BriefSuperseded(),
        new Input.GoalTerminal(GoalStatus.Completed, "post-implementation", true),
        new Input.RoleMismatchObserved(false), new Input.RoleMismatchObserved(true),
        new Input.CheckDeadline(Start, Start.AddMinutes(59)),
        new Input.CheckDeadline(Start, Start.AddMinutes(60))
    ];

    [Fact]
    public void Transition_DefinesEveryStateAndInput()
    {
        foreach (var state in Enum.GetValues<State>())
        foreach (var input in Inputs)
            Assert.True(Enum.IsDefined(Transition(state, input).Next));

        Assert.Equal(State.Answered, Transition(State.Open, new Input.Answer()).Next);
        Assert.Equal(State.Superseded, Transition(State.Open, new Input.BriefSuperseded()).Next);
        Assert.False(HoldsEarlierWork(HumanWaitKind.ProspectiveAcceptanceEvidence));
        Assert.Equal(new PlannerEvidenceWaitTransition(State.Open),
            Transition(State.Open, new Input.CheckDeadline(Start, Start.AddMinutes(59))));
        Assert.Equal(new PlannerEvidenceWaitTransition(State.Open, OperatorDecision: true, Escalation: "PlannerEvidenceOpenStalled"),
            Transition(State.Open, new Input.CheckDeadline(Start, Start.AddMinutes(60))));
    }

    [Fact]
    public void GoalTerminal_RetiresOpenNonDeferredRequestOnly()
    {
        Assert.Equal(State.Retired, Transition(State.Open, new Input.GoalTerminal(GoalStatus.Completed, "retrievable", true)).Next);
        Assert.Equal(State.Open, Transition(State.Open, new Input.GoalTerminal(GoalStatus.Completed, "post-landing", true)).Next);
        Assert.Equal(State.Open, Transition(State.Open, new Input.GoalTerminal(GoalStatus.Cancelled, "retrievable", false)).Next);
        Assert.Equal(State.Open, Transition(State.Open, new Input.GoalTerminal(GoalStatus.Failed, "retrievable", true)).Next);
    }

    [Fact]
    public void ClosedStates_RejectEveryInput()
    {
        foreach (var state in new[] { State.Answered, State.Superseded, State.Retired })
        foreach (var input in Inputs)
        {
            var result = Transition(state, input);
            Assert.NotNull(result.RejectionReason);
            Assert.Equal(new PlannerEvidenceWaitTransition(state, result.RejectionReason), result);
        }
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal) Restore(GoalStatus status, int count = 1)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Collect observations", [new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner)]);
        for (var index = 0; index < count; index++)
            PostLandingOperatorCheckTests.Request(kernel, goal, "post-implementation", $"Check behavior {index}");
        var planner = Assert.Single(goal.Tasks);
        var snapshot = kernel.ExportSnapshot();
        var saved = Assert.Single(snapshot.Goals);
        kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [saved with { Status = status }],
            HumanInputRequests = snapshot.HumanInputRequests.Select((request, index) => request with
            {
                PlannerIdentity = new(goal.Id.Value, planner.Id.Value, 1, 1, request.PlannerEvidence!.EvidenceKey)
            }).ToArray()
        });
        return (kernel, kernel.GetGoal(goal.Id));
    }

    private static void AssertRetired(Goal goal, HumanInputRequest request, GoalStatus outcome)
    {
        Assert.Equal(outcome, goal.Status);
        Assert.True(request.IsCompleted);
        Assert.True(request.WasDismissed);
        Assert.Null(request.Answer);
        var receipt = Assert.Single(goal.Timeline, item => item.Kind == ProgressKind.HumanInputReceived &&
            item.Message.Contains(request.Id.Value, StringComparison.Ordinal));
        Assert.Contains($"goal {outcome}", receipt.Message);
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    public void TerminalSweep_RetiresOpenRequestsOnCompletedCancelledAndSupersededGoals(GoalStatus status)
    {
        var (kernel, goal) = Restore(status, 2);
        var tasks = goal.Tasks.Select(task => task.Status).ToArray();
        var before = goal.Timeline.Count;
        Assert.Equal(2, kernel.SweepTerminalPlannerEvidenceWaits());
        Assert.Equal(before + 2, goal.Timeline.Count);
        Assert.All(kernel.HumanInputRequests, request => AssertRetired(goal, request, status));
        Assert.Equal(tasks, goal.Tasks.Select(task => task.Status));
        Assert.Equal(0, kernel.SweepTerminalPlannerEvidenceWaits());
        Assert.Equal(before + 2, goal.Timeline.Count);
        Assert.Equal(tasks, goal.Tasks.Select(task => task.Status));
        Assert.Equal(status, goal.Status);
    }

    [Theory]
    [InlineData(GoalStatus.Completed)]
    [InlineData(GoalStatus.Cancelled)]
    [InlineData(GoalStatus.Superseded)]
    public void TerminalTransitions_RetireOpenRequestsOnce(GoalStatus status)
    {
        var (kernel, goal) = Restore(status == GoalStatus.Completed ? GoalStatus.Verified : GoalStatus.Active);
        switch (status)
        {
            case GoalStatus.Completed: kernel.CompleteGoal(goal.Id, "Verified"); break;
            case GoalStatus.Cancelled: kernel.CancelGoal(goal.Id, "Cancelled by owner"); break;
            case GoalStatus.Superseded: kernel.SupersedeGoal(goal.Id, "Replacement goal"); break;
            default: throw new ArgumentOutOfRangeException(nameof(status));
        }
        AssertRetired(goal, Assert.Single(kernel.HumanInputRequests), status);
        Assert.Equal(0, kernel.SweepTerminalPlannerEvidenceWaits());
    }

    [Fact]
    public void TerminalSweep_LeavesDeferredCheckUnplannedRequestAndCompletedSiblingUnchanged()
    {
        var (kernel, goal) = Restore(GoalStatus.Active, 4);
        var answered = kernel.HumanInputRequests.First();
        kernel.SubmitHumanInput(answered.Id, "Observation retained", supersedeSiblings: false);
        var snapshot = kernel.ExportSnapshot();
        var requests = snapshot.HumanInputRequests.OrderByDescending(item => item.IsCompleted).ToArray();
        Assert.True(requests[0].IsCompleted);
        requests[1] = requests[1] with { PlannerEvidence = requests[1].PlannerEvidence! with { Availability = PostLandingOperatorCheck.Availability } };
        requests[2] = requests[2] with { PlannerIdentity = null };
        kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
        {
            Goals = [snapshot.Goals.Single() with { Status = GoalStatus.Completed }],
            HumanInputRequests = requests
        });
        goal = kernel.GetGoal(goal.Id);
        var before = goal.Timeline.Count;
        var excluded = kernel.ExportSnapshot().HumanInputRequests.Where(item => item.Id != requests[3].Id).ToArray();
        Assert.Equal(1, kernel.SweepTerminalPlannerEvidenceWaits());
        AssertRetired(goal, kernel.HumanInputRequests.Single(item => item.Id.Value == requests[3].Id), GoalStatus.Completed);
        Assert.Equal(before + 1, goal.Timeline.Count);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(excluded),
            System.Text.Json.JsonSerializer.Serialize(kernel.ExportSnapshot().HumanInputRequests.Where(item => item.Id != requests[3].Id)));
    }

    [Fact]
    public void LateAnswerToRetiredRequest_IsRejectedWithoutReopeningGoal()
    {
        var (kernel, goal) = Restore(GoalStatus.Completed);
        Assert.Equal(1, kernel.SweepTerminalPlannerEvidenceWaits());
        var request = Assert.Single(kernel.HumanInputRequests);
        var tasks = goal.Tasks.Select(task => task.Status).ToArray();
        var before = goal.Timeline.Count;
        var error = Assert.Throws<InvalidOperationException>(() => kernel.SubmitHumanInput(request.Id, "Late observation"));
        Assert.Contains("already been answered", error.Message);
        AssertRetired(goal, request, GoalStatus.Completed);
        Assert.Equal(before, goal.Timeline.Count);
        Assert.Equal(tasks, goal.Tasks.Select(task => task.Status));
    }

    [Fact]
    public void ReviewerCriterionMismatch_RoutesPlannerOnceThenRaisesOperatorAttention()
    {
        var fixture = new Fixture();
        fixture.PlanLegacyReviewerRequest();
        var first = fixture.RequireDiscrepancy();
        Assert.Equal("operator", Assert.Single(fixture.Pending).PlannerEvidence!.Owner);
        Assert.Null(fixture.Goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer).LastDispatch);
        fixture.Tick();
        Assert.Single(fixture.Retries);
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, fixture.Planner.PendingRetryCause);
        Assert.Equal(new PlannerEvidenceWaitTransition(State.Open, PlannerRouteCause: fixture.Planner.PendingRetryCause),
            Transition(State.Open, new Input.RoleMismatchObserved(false)));
        Assert.Empty(fixture.ManualRouteItems);

        fixture.PlanLegacyReviewerRequest();
        var second = fixture.RequireDiscrepancy();
        Assert.Equal((first.Source, first.CriterionVersion), (second.Source, second.CriterionVersion));
        fixture.Tick();
        Assert.Single(fixture.Retries);
        Assert.Contains(fixture.ManualCommand, Assert.Single(fixture.ManualRouteItems).Message);
        Assert.Equal(0, fixture.Dispatches);
        Assert.Equal(new PlannerEvidenceWaitTransition(State.Open, OperatorDecision: true),
            Transition(State.Open, new Input.RoleMismatchObserved(true)));
    }

    private const string Criterion = "Supply retained corpus observations.";
    private const string ReviewerCriterion = Criterion + " Reviewer owns; Reviewer executes.";
    private const string Result = """
        WORKER_RESULT:
        files: none
        commands: inspect
        tests: deferred - PlannerEvidenceWaitModelTests
        commit: none
        blockers: none
        model_fit: fixture/model - adequate
        skills: none
        confidence: high
        END_WORKER_RESULT
        """;

    private sealed class Fixture
    {
        private readonly GoalId goalId;
        private readonly TaskId plannerId;
        private int tick;

        internal AgentOrchestratorKernel Kernel { get; private set; } = new();
        internal Goal Goal => Kernel.GetGoal(goalId);
        internal TaskSpec Planner => Kernel.GetTask(goalId, plannerId);
        internal IReadOnlyList<HumanInputRequest> Pending => Kernel.GetPendingHumanInput(goalId);
        internal IEnumerable<ProgressEvent> Retries => Goal.Timeline.Where(item =>
            item.TaskId == plannerId && item.Kind == ProgressKind.TaskRetried);
        internal string ManualCommand =>
            $"adjudicate --goal {goalId.Value[..8]} {TaskDisplayNumber.Resolve(Goal, plannerId)} route --cause CriterionEvidenceOwnerMismatch";
        internal IEnumerable<TaskAttentionItem> ManualRouteItems => Kernel.BuildMonitor(goalId).AttentionItems.Where(item =>
            item.TaskId == plannerId && item.Message.Contains(ManualCommand, StringComparison.Ordinal));
        internal int Dispatches { get; private set; }
        internal int Escalations { get; private set; }

        internal Fixture()
        {
            var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
            plannerId = planner.Id;
            goalId = Kernel.CreateGoal("Reconcile Planner evidence ownership",
                [planner, new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id;
            Kernel.RecordGoalRefinement(goalId, new RefinedSpec(Goal.Objective, [Criterion], VerificationClass.TestVerifiable, [], []));
            Kernel.ActivateGoal(goalId, AgentCatalog.Default().Agents);
        }

        internal void PlanLegacyReviewerRequest()
        {
            // Current dispatch rejects operator evidence for a declared worker. Recreate
            // the legacy accepted request on each attempt, retaining the retry history.
            RestoreCriterion(Criterion);
            Kernel.RecordTaskDispatch(goalId, plannerId, new TaskDispatchRecord("fixture", "plan", Path.GetTempPath(), DateTimeOffset.UtcNow));
            const string request = """
                PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"corpus","availability":"post-implementation","owner":"operator","needed":"Supply corpus observations","reason":"Operator owns retained-store access"}
                """;
            Kernel.RecordDispatchExecutionResult(goalId, plannerId,
                new TaskVerificationRecord("plan", Path.GetTempPath(), 0, request + "\n" + Result, "", DateTimeOffset.UtcNow,
                    WorkerResultPresent: true, DispatchAttemptAt: Planner.LastDispatch!.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Completed, Planner.Status);
            RestoreCriterion(ReviewerCriterion);
        }

        private void RestoreCriterion(string criterion)
        {
            var snapshot = Kernel.ExportSnapshot();
            var saved = Assert.Single(snapshot.Goals);
            var version = Assert.Single(saved.RefinedSpecVersions!);
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [saved with
                {
                    RefinedSpecVersions = [version with { Spec = version.Spec with { AcceptanceCriteria = [criterion] } }]
                }]
            });
        }

        internal PlannerOperatorEvidenceDiscrepancy RequireDiscrepancy() =>
            Assert.Single(Kernel.GetPlannerOperatorEvidenceConsistencyHold(goalId)!.Discrepancies);

        internal ConductorAdvanceOutcome Tick()
        {
            var driver = MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                normalizeLifecycleState: (goal, reason) => Kernel.NormalizeGoalLifecycleState(goal.Id, reason),
                dispatchAndStart: _ => { Dispatches++; return DispatchStartOutcome.Started(); },
                writeEscalation: (_, _, _) => Escalations++);
            driver.BeginTick(Kernel, ++tick);
            var result = driver.AdvanceOnce(Goal, ConductorAutonomyPolicy.Permissive);
            ConductorBatchLoop.TrackGoalOutcome(Kernel, driver, Goal, result.Outcome,
                DateTimeOffset.UtcNow, TimeSpan.MaxValue, [], []);
            return result.Outcome;
        }

    }
}
