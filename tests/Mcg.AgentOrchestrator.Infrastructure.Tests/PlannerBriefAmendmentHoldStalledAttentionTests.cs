using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Fixture = PlannerBriefAmendmentAnswerRoutingTests.Fixture;

// Each case uses an isolated attention database under the fixture's temporary root.
public sealed class PlannerBriefAmendmentHoldStalledAttentionTests
{
    private const string PlainAnswer = "Apply the proposed criterion.";
    private const string Prefix = "planner-brief-amendment-hold-stalled:";

    [Theory]
    [InlineData("author")]
    [InlineData("operator")]
    [InlineData("frozen-fact-ruling")]
    public async Task Aged_hold_raises_one_decision_item(string answerKind)
    {
        using var f = new Fixture();
        var answer = answerKind switch
        {
            "author" => AuthorRecommendationApplication.FormatAnswer(new AuthorOwnerQuestionHold(
                "human-input", "amendment", "The proposed criterion matches the fixture.",
                "Should the criterion be revised?", PlainAnswer, OwnerQuestionReversibility.Reversible),
                TimeSpan.FromMinutes(1)),
            "operator" => PlainAnswer,
            "frozen-fact-ruling" => new FrozenFactRuling(["behavior"],
                [new("criterion 1", "brief.md", "Preserve the existing behavior.")],
                "Preserve the regression contract.", "The implementation scope.",
                "Only criterion 1 changes.", ["seed.txt:1"]).Render(),
            _ => throw new ArgumentOutOfRangeException(nameof(answerKind))
        };
        // Seed the answer at the kernel so the agent cases represent holds persisted before the intent guard.
        var origin = answerKind == "operator" ? HumanInputAnswerOrigin.Operator : HumanInputAnswerOrigin.Worker;
        var answeredAt = Answer(f, answer, origin);
        var hold = Assert.IsType<PlannerBriefAmendmentRevisionPendingHold>(
            f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => f.Kernel,
            () => answeredAt.AddMinutes(61));

        attention.Reconcile(f.Kernel, f.Goal.Id);

        var item = await AssertOpenItem(store, f.Goal.Id);
        Assert.Contains($"Goal: {f.Goal.Id.Value}", item.Body);
        Assert.Contains("Criterion: 1", item.Body);
        Assert.Contains($"Request: {f.Request.Id.Value}", item.Body);
        Assert.Contains(hold.NextCommands(), item.Body);
    }

    [Fact]
    public async Task Hold_at_exact_threshold_raises_item()
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => f.Kernel,
            () => answeredAt.AddMinutes(60));

        attention.Reconcile(f.Kernel, f.Goal.Id);

        await AssertOpenItem(store, f.Goal.Id);
    }

    [Theory]
    [InlineData(3599)]
    [InlineData(-1)]
    public async Task Hold_below_threshold_raises_nothing(int ageSeconds)
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var now = answeredAt.AddSeconds(ageSeconds);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => f.Kernel, () => now);

        attention.Reconcile(f.Kernel, f.Goal.Id);
        Assert.Empty(await store.ListAsync(f.Goal.Id.Value));

        now = answeredAt.AddMinutes(60);
        attention.Reconcile(f.Kernel, f.Goal.Id);
        await AssertOpenItem(store, f.Goal.Id);
    }

    [Fact]
    public async Task Repeated_reconcile_keeps_one_open_item()
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => f.Kernel,
            () => answeredAt.AddHours(2));

        attention.ReconcileAll([f.Goal]);
        var first = await AssertOpenItem(store, f.Goal.Id);
        attention.Reconcile(f.Kernel, f.Goal.Id);
        attention.ReconcileAll([f.Goal]);

        Assert.Equal(first.Id, (await AssertOpenItem(store, f.Goal.Id)).Id);
        Assert.Single(await store.ListAsync(f.Goal.Id.Value));
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    [InlineData("revise")]
    [InlineData("park")]
    [InlineData("cancel")]
    public async Task Cleared_hold_resolves_item(string action)
    {
        using var f = new Fixture(objective: """
            Implement the current brief.

            ## Acceptance criteria

            1. Allow the existing behavior to change.
            """);
        var answeredAt = Answer(f);
        var goalId = f.Goal.Id;
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => f.Kernel,
            () => answeredAt.AddHours(2));
        attention.Reconcile(f.Kernel, goalId);
        var open = await AssertOpenItem(store, goalId);

        switch (action)
        {
            case "accept":
            case "decline":
                f.Kernel.SupersedeHumanInput(goalId, f.Request.Id, "Record the operator's decision.",
                    HumanInputAnswerOrigin.Operator, action == "accept"
                        ? PlannerBriefAmendmentDisposition.Accept : PlannerBriefAmendmentDisposition.Decline);
                break;
            case "revise":
                f.Revise();
                break;
            case "park":
                f.Kernel.ParkGoal(goalId, "Pause this goal.");
                break;
            case "cancel":
                f.Kernel.CancelGoal(goalId, "Stop this goal.");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }

        Assert.Null(f.Kernel.GetPlannerBriefAmendmentRevisionPending(goalId));
        attention.ReconcileAll([f.Goal]);

        await AssertResolvedItem(store, goalId, open.Id);
    }

    [Fact]
    public async Task Removed_goal_item_resolves_in_ReconcileAll()
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var goalId = f.Goal.Id;
        AgentOrchestratorKernel? currentKernel = f.Kernel;
        var store = CollaborationItemStore.ForDirectory(f.Root);
        var attention = new PlannerBriefAmendmentHoldStalledAttention(store, () => currentKernel,
            () => answeredAt.AddHours(2));
        attention.ReconcileAll([f.Goal]);
        var open = await AssertOpenItem(store, goalId);

        attention.ReconcileAll([]);
        Assert.Equal(open.Id, (await AssertOpenItem(store, goalId)).Id);
        currentKernel = null;
        attention.ReconcileAll([]);
        Assert.Equal(open.Id, (await AssertOpenItem(store, goalId)).Id);

        currentKernel = new AgentOrchestratorKernel();
        attention.ReconcileAll([]);
        await AssertResolvedItem(store, goalId, open.Id);
    }

    [Fact]
    public async Task ReconcileAll_path_reaches_new_type()
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var driver = ConfigureDriver(f, () => answeredAt.AddMinutes(60));

        ConductorGateAttention.ReconcileAll(driver, [f.Goal], (_, action) => action());

        await AssertOpenItem(CollaborationItemStore.ForDirectory(f.Root), f.Goal.Id);
    }

    [Fact]
    public async Task ReconcileOutcome_path_reaches_new_type()
    {
        using var f = new Fixture();
        var answeredAt = Answer(f);
        var driver = ConfigureDriver(f, () => answeredAt.AddMinutes(60));
        var hold = Assert.IsType<PlannerBriefAmendmentRevisionPendingHold>(
            f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));

        ConductorGateAttention.ReconcileOutcome(f.Kernel, driver, f.Goal,
            hold.ToOutcome(GoalLifecycleState.AwaitingHumanInput));

        await AssertOpenItem(CollaborationItemStore.ForDirectory(f.Root), f.Goal.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Faulting_new_type_does_not_skip_other_reconciles(bool reconcileOutcome)
    {
        using var f = new Fixture();
        Answer(f);
        var hold = Assert.IsType<PlannerBriefAmendmentRevisionPendingHold>(
            f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));
        var clockCalls = 0;
        var driver = ConfigureDriver(f, () =>
        {
            clockCalls++;
            throw new InvalidOperationException("Injected stalled amendment attention failure.");
        });
        var store = CollaborationItemStore.ForDirectory(f.Root);
        Assert.NotEqual(GoalStatus.Verified, f.Goal.Status);
        var sibling = await store.RaiseAsync(CollaborationItemType.Decision, f.Goal.Id.Value,
            "Old evidence wait", "An evidence wait that has cleared.", StalledEvidenceWaitAttention.Prefix + f.Goal.Id.Value);

        if (reconcileOutcome)
            ConductorGateAttention.ReconcileOutcome(f.Kernel, driver, f.Goal,
                hold.ToOutcome(GoalLifecycleState.AwaitingHumanInput));
        else
            ConductorGateAttention.ReconcileAll(driver, [f.Goal], (_, action) => action());

        Assert.Equal(1, clockCalls);
        var resolved = Assert.Single(await store.ListAsync(f.Goal.Id.Value));
        Assert.Equal(sibling.Id, resolved.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
    }

    private static DateTimeOffset Answer(Fixture f, string answer = PlainAnswer,
        HumanInputAnswerOrigin origin = HumanInputAnswerOrigin.Operator)
    {
        f.Kernel.SubmitHumanInput(f.Request.Id, answer, origin: origin);
        Assert.NotNull(f.Kernel.GetPlannerBriefAmendmentRevisionPending(f.Goal.Id));
        return Assert.IsType<DateTimeOffset>(f.Request.AnsweredAt);
    }

    private static async Task<CollaborationItem> AssertOpenItem(CollaborationItemStore store, GoalId goalId)
    {
        var item = Assert.Single(await store.GetAttentionQueueAsync());
        Assert.Equal(CollaborationItemType.Decision, item.Type);
        Assert.Equal(goalId.Value, item.GoalId);
        Assert.Equal(Prefix + goalId.Value, item.CorrelationKey);
        return item;
    }

    private static async Task AssertResolvedItem(CollaborationItemStore store, GoalId goalId, string itemId)
    {
        Assert.Empty(await store.GetAttentionQueueAsync());
        var item = Assert.Single(await store.ListAsync(goalId.Value));
        Assert.Equal(itemId, item.Id);
        Assert.Equal(CollaborationItemStatus.Resolved, item.Status);
        Assert.Equal("Planner brief amendment hold is no longer pending.", item.Resolution);
    }

    private static ConductorDriver ConfigureDriver(Fixture f, Func<DateTimeOffset> utcNow)
    {
        var driver = new ConductorDriver(
            getFacts: _ => GoalLifecycleFacts.None,
            getRunningPaidWorkerCount: () => 0,
            createWorkspace: _ => f.Root,
            dispatchAndStart: _ => throw new InvalidOperationException("Unexpected dispatch."),
            startRecordedDispatches: null,
            buildServerShutdown: null,
            runAcceptanceVerification: _ => throw new InvalidOperationException("Unexpected verification."),
            runAdvisorySemanticAcceptance: null,
            retryTask: null,
            recordTaskNote: null,
            recordCriterionRetryFeedback: null,
            clearCriterionRetryFeedback: null,
            rebaseOntoMain: _ => throw new InvalidOperationException("Unexpected rebase."),
            land: (_, _) => throw new InvalidOperationException("Unexpected landing."),
            afterSuccessfulLanding: null,
            record: _ => { },
            cleanup: _ => throw new InvalidOperationException("Unexpected cleanup."),
            writeEscalation: (_, _, _) => throw new InvalidOperationException("Unexpected escalation."),
            classifyChangeRisk: _ => null,
            utcNow: utcNow)
        {
            _conductorTickKernel = f.Kernel
        };
        ConductorGateAttention.Configure(driver, f.Root, _ => null);
        return driver;
    }
}
