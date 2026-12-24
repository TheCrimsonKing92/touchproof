using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static ConductorDriverSharedHelpers;

public sealed class PlannerEvidenceOwnerMismatchRouterTests
{
    private const string Criterion = "Supply retained corpus observations.";
    private const string ReviewerCriterion = Criterion + " Reviewer owns; Reviewer executes.";
    private const string AcceptanceCriterion = Criterion + " Developer owns; Acceptance executes. TEST-VERIFIABLE.";
    private const string OperatorCriterion = Criterion + " Operator owns; Operator executes. TEST-VERIFIABLE.";
    private const string Result = """
        WORKER_RESULT:
        files: none
        commands: inspect
        tests: deferred - PlannerEvidenceOwnerMismatchRouterTests
        commit: none
        blockers: none
        model_fit: fixture/model - adequate
        skills: none
        confidence: high
        END_WORKER_RESULT
        """;

    [Fact]
    public void Tick_LegacyReviewerMismatch_RoutesPlannerOnceWithBothOwners()
    {
        using var fixture = new Fixture();
        fixture.Plan("corpus");
        var request = Assert.Single(fixture.Pending);
        fixture.RestoreLegacyReviewerCriterion();
        Assert.Equal(request.Id, fixture.RequireDiscrepancy().RequestId);
        Assert.Empty(fixture.Retries);

        fixture.Tick();

        var retry = Assert.Single(fixture.Retries);
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, fixture.Planner.PendingRetryCause);
        Assert.Contains("\"operator\"", retry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"Reviewer\"", retry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(request.Id, Assert.Single(fixture.Pending).Id);
        Assert.Equal(0, fixture.Dispatches);
        Assert.Equal(0, fixture.Escalations);
    }

    [Fact]
    public void Tick_RepeatedMismatch_KeepsRetryCountAndRaisesOneManualRouteItem()
    {
        using var fixture = new Fixture(AcceptanceCriterion);
        fixture.Plan("corpus");
        var first = fixture.RequireDiscrepancy();
        fixture.Tick();
        Assert.Single(fixture.Retries);
        Assert.Empty(fixture.ManualRouteItems);

        fixture.Plan("corpus");
        var second = fixture.RequireDiscrepancy();
        Assert.Equal((first.Source, first.CriterionVersion), (second.Source, second.CriterionVersion));
        fixture.Tick();

        Assert.Single(fixture.Retries);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Planner.Status);
        Assert.Contains(fixture.ManualCommand, Assert.Single(fixture.ManualRouteItems).Message);
        fixture.Tick();
        Assert.Single(fixture.ManualRouteItems);
        Assert.Single(fixture.Retries);
    }

    [Fact]
    public void Tick_OperatorDeclaration_PreservesOpenRequestAndExistingHold()
    {
        using var fixture = new Fixture(OperatorCriterion, conflictingGateDeclaration: true);
        fixture.Plan("corpus");
        var request = Assert.Single(fixture.Pending);
        var discrepancy = fixture.RequireDiscrepancy();
        Assert.Equal(request.Id, discrepancy.RequestId);
        Assert.Equal(PlannerOperatorEvidenceProblem.ConflictingOwnership, discrepancy.Problem);

        var outcome = Assert.IsType<ConductorAdvanceOutcome.Held>(fixture.Tick());

        Assert.Equal(discrepancy, Assert.Single(outcome.OperatorEvidenceConsistency!.Discrepancies));
        Assert.Equal(PlannerOperatorEvidenceConsistencyHold.State, fixture.Goal.CurrentHold!.State);
        Assert.Equal(request.Id, Assert.Single(fixture.Pending).Id);
        Assert.Null(request.BriefSupersession);
        Assert.Empty(fixture.Retries);
        Assert.Empty(fixture.ManualRouteItems);
        Assert.Equal(0, fixture.Dispatches);

        using var eligible = new Fixture(AcceptanceCriterion);
        eligible.Plan("corpus");
        eligible.RequireDiscrepancy();
        eligible.Tick();
        Assert.Single(eligible.Retries);
    }

    [Fact]
    public async Task Tick_AcceptedReplan_WithdrawsOnlyTheOmittedWait()
    {
        using var fixture = new Fixture();
        fixture.Plan("dropped", "kept");
        var dropped = fixture.Pending.Single(request => request.PlannerIdentity!.EvidenceKey == "dropped");
        var kept = fixture.Pending.Single(request => request.PlannerIdentity!.EvidenceKey == "kept");
        var unrelated = fixture.Kernel.RequestHumanInputDeduplicated(fixture.Goal.Id, null,
            "Supply unrelated evidence.", kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "operator").Request;
        fixture.Kernel.RetryTaskAutomatically(fixture.Goal.Id, fixture.Planner.Id, "Revise the evidence plan.", RetryCause.NewSourceFinding);
        fixture.Plan("kept");
        Assert.Contains(fixture.Pending, request => request.Id == dropped.Id);

        fixture.Tick();
        await fixture.Reload();

        var withdrawn = Assert.Single(fixture.Kernel.HumanInputRequests, request => request.Id == dropped.Id);
        Assert.True(withdrawn.IsCompleted);
        Assert.Null(withdrawn.Answer);
        Assert.Contains("accepted Planner re-plan", withdrawn.BriefSupersession!.Reason);
        Assert.Contains(fixture.Planner.Id.Value, withdrawn.BriefSupersession.Reason);
        Assert.Contains(fixture.Goal.Timeline, item =>
            item.Kind == ProgressKind.HumanInputSuperseded && item.Message.Contains(dropped.Id.Value, StringComparison.Ordinal));
        Assert.Equal(new[] { kept.Id.Value, unrelated.Id.Value }.Order(),
            fixture.Pending.Select(request => request.Id.Value).Order());
    }

    [Fact]
    public async Task Tick_RestoredKernel_UsesDurableRouteHistory()
    {
        using var fixture = new Fixture(AcceptanceCriterion);
        fixture.Plan("corpus");
        var first = fixture.RequireDiscrepancy();
        fixture.Tick();
        Assert.Single(fixture.Retries);
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, fixture.Planner.PendingRetryCause);

        await fixture.Reload();
        fixture.Plan("corpus");
        var restored = fixture.RequireDiscrepancy();
        Assert.Equal((first.Source, first.CriterionVersion), (restored.Source, restored.CriterionVersion));
        fixture.Tick();

        Assert.Single(fixture.Retries);
        Assert.Equal(WorkTaskStatus.Completed, fixture.Planner.Status);
        Assert.Contains(fixture.ManualCommand, Assert.Single(fixture.ManualRouteItems).Message);
    }

    [Fact]
    public void Tick_ReplanAtNewCriterionVersion_ReplacesWaitAndRoutesNewIdentity()
    {
        using var fixture = new Fixture(AcceptanceCriterion);
        fixture.Plan("corpus");
        var original = Assert.Single(fixture.Pending);
        var first = fixture.RequireDiscrepancy();
        fixture.Tick();

        fixture.Kernel.RecordGoalRefinement(fixture.Goal.Id,
            fixture.Goal.RefinedSpec! with { AcceptanceCriteria = ["Supply reproducible corpus observations. " + AcceptanceCriterion] });
        fixture.Plan("corpus");
        var second = fixture.RequireDiscrepancy();
        Assert.Equal(first.Source, second.Source);
        Assert.NotEqual(first.CriterionVersion, second.CriterionVersion);
        fixture.Tick();

        Assert.NotNull(original.BriefSupersession);
        Assert.NotEqual(original.Id, Assert.Single(fixture.Pending).Id);
        Assert.Equal(2, fixture.Retries.Count());
        Assert.Equal(RetryCause.CriterionEvidenceOwnerMismatch, fixture.Planner.PendingRetryCause);
        Assert.Empty(fixture.ManualRouteItems);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), nameof(PlannerEvidenceOwnerMismatchRouterTests), Guid.NewGuid().ToString("N"));
        private readonly SqliteOrchestratorStateRepository repository;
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

        internal Fixture(string criterion = Criterion, bool conflictingGateDeclaration = false)
        {
            Directory.CreateDirectory(root);
            var database = Path.Combine(root, "state.db");
            _ = StateDbMigrations.EnsureUpToDate(database);
            repository = new SqliteOrchestratorStateRepository(database);
            var planner = new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner);
            plannerId = planner.Id;
            goalId = Kernel.CreateGoal("Reconcile Planner evidence ownership",
                [planner, new TaskSpec(TaskId.New(), "Implement", AgentRole.Developer)]).Id;
            Kernel.RecordGoalRefinement(goalId, new RefinedSpec(Goal.Objective, [criterion], VerificationClass.TestVerifiable, [], [])
            {
                AcceptanceGateOwnedAcceptanceCriteria = conflictingGateDeclaration ? [criterion] : []
            });
            Kernel.ActivateGoal(goalId, AgentCatalog.Default().Agents);
        }

        internal void Plan(params string[] keys)
        {
            Kernel.RecordTaskDispatch(goalId, plannerId, new TaskDispatchRecord("fixture", "plan", root, DateTimeOffset.UtcNow));
            var lines = keys.Select(key => $$"""
                PLANNER_EVIDENCE_REQUEST: {"criterion_index":1,"evidence_key":"{{key}}","availability":"post-implementation","owner":"operator","needed":"Supply {{key}} observations","reason":"Operator owns retained-store access"}
                """);
            Kernel.RecordDispatchExecutionResult(goalId, plannerId,
                new TaskVerificationRecord("plan", root, 0, string.Join("\n", lines.Append(Result)), "", DateTimeOffset.UtcNow,
                    WorkerResultPresent: true, DispatchAttemptAt: Planner.LastDispatch!.DispatchedAt));
            Assert.Equal(WorkTaskStatus.Completed, Planner.Status);
        }

        internal void RestoreLegacyReviewerCriterion()
        {
            var snapshot = Kernel.ExportSnapshot();
            var saved = Assert.Single(snapshot.Goals);
            var version = Assert.Single(saved.RefinedSpecVersions!);
            Kernel = AgentOrchestratorKernel.FromSnapshot(snapshot with
            {
                Goals = [saved with
                {
                    RefinedSpecVersions = [version with { Spec = version.Spec with { AcceptanceCriteria = [ReviewerCriterion] } }]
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

        internal async Task Reload()
        {
            await repository.SaveAsync(Kernel);
            Kernel = await repository.LoadAsync();
        }

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
