using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class OperatorAnswerTranscriptionRoutingTests
{
    private static readonly DateTimeOffset AnswerTime = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    [Fact]
    public void TwoAnswersShareOneDeveloperRetryAndReleaseAtInclusiveDispatchBoundary()
    {
        var (kernel, goal, developer) = Setup();
        var fourth = Wait(kernel, goal, developer, 4);
        var fifth = Wait(kernel, goal, developer, 5, "worker");
        var ready = Ready(goal.Id);
        foreach (var (wait, text) in new[] { (fourth, "fourth evidence"), (fifth, "fifth evidence") })
        {
            var prediction = kernel.PredictHumanInputAnswerOutcome(wait.Id);
            Assert.Equal(HumanInputAnswerEffect.RoutesOwningDeveloper, prediction.Effect);
            Assert.Equal(developer.Id, prediction.RoutedTaskId);
            Assert.Equal(WorkTaskStatus.Assigned, prediction.ResultingStatus);
            kernel.SubmitHumanInput(wait.Id, text);
            Assert.Equal(WorkTaskStatus.Assigned, developer.Status);
            Assert.Contains(text, Assert.Single(developer.CriterionRetryFeedback));
        }

        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.TaskRetried);
        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.TaskRetryFeedbackUpdated);
        Assert.Equal(new[] { ProgressKind.HumanInputReceived, ProgressKind.TaskRetried,
            ProgressKind.HumanInputReceived, ProgressKind.TaskRetryFeedbackUpdated },
            goal.Timeline.Where(entry => entry.Kind is ProgressKind.HumanInputReceived or
                ProgressKind.TaskRetried or ProgressKind.TaskRetryFeedbackUpdated).Select(entry => entry.Kind));
        var message = Assert.Single(developer.CriterionRetryFeedback);
        Assert.Equal("fourth evidence\n\n---\n\nfifth evidence", message);
        Assert.Equal(message, developer.AcceptedRetryFeedback?.Message);
        Assert.Throws<InvalidOperationException>(() => kernel.SubmitHumanInput(fifth.Id, "replay"));
        Assert.Equal(message, Assert.Single(developer.CriterionRetryFeedback));

        var held = GroupedAdmissionCandidateProjection.Project(ready, goal, kernel, null, new(), null);
        var first = new[] { fourth, fifth }.OrderBy(wait => wait.Id.Value, StringComparer.Ordinal).First();
        AssertHeld(held, first);
        AssertHeld(GroupedAdmissionCandidateProjection.Project(ready, goal, [fifth, fourth], null), first);
        ConductorSpeculativeAcceptanceCandidate[] candidates =
        [
            new(goal.Id, held),
            .. Enumerable.Range(0, 3).Select(_ => GoalId.New())
                .Select(id => new ConductorSpeculativeAcceptanceCandidate(id, Ready(id)))
        ];
        var receipt = ConductorSpeculativeAcceptanceCohortPlanner.Plan(candidates).FormatReceipt(1);
        Assert.Contains($"{goal.Id.Value[..8]}:EvidenceTranscriptionPending(request={first.Id.Value[..8]})", receipt);
        Assert.DoesNotContain(goal.Id.Value[..8], receipt.Split("members=")[1].Split(' ')[0].Split(','));

        CompleteRound(kernel, goal, developer, AnswerTime);
        Assert.Same(ready, GroupedAdmissionCandidateProjection.Project(ready, goal, kernel, null, new(), null));
    }

    [Fact]
    public void OnlyClosingBothObligationsReleasesBothAnswers()
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var fourth = Wait(kernel, goal, developer, 4);
        var fifth = Wait(kernel, goal, developer, 5);
        kernel.SubmitHumanInput(fourth.Id, "first");
        kernel.SubmitHumanInput(fifth.Id, "second");
        var ready = Ready(goal.Id);
        GateReadyCandidateProjectionResult Project() =>
            GroupedAdmissionCandidateProjection.Project(ready, goal, kernel, null, new(), null);
        void Close(int index)
        {
            var obligation = Assert.Single(goal.CriterionEvidenceObligations, item => item.CriterionIndex == index);
            goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, ready.Projection.BranchRevision,
                $"receipt-{index}", obligation.RequiredScope, true, "verified", AnswerTime);
        }

        Close(3);
        AssertHeld(Project(), fifth);
        Close(4);
        Assert.Same(ready, Project());
    }

    [Theory]
    [InlineData("acceptance-gate", true, 1)]
    [InlineData("operator", true, 1)]
    [InlineData("developer", false, 1)]
    [InlineData("developer", true, 2)]
    public void IneligibleWaitHasNoEffect(string owner, bool field, int version)
    {
        var (kernel, goal, developer) = Setup(field);
        var wait = Wait(kernel, goal, developer, 4, owner, version);
        Assert.Equal(HumanInputAnswerEffect.NoTaskEffect, kernel.PredictHumanInputAnswerOutcome(wait.Id).Effect);
        kernel.SubmitHumanInput(wait.Id, "negative control");
        AssertUnchanged(kernel, goal, developer);
    }

    [Fact]
    public void StructuredBuildReportRoutesWithoutRequiredField()
    {
        var (kernel, goal, developer) = Setup(field: false);
        var wait = kernel.RequestHumanInputDeduplicated(goal.Id, developer.Id, "Supply build receipt",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "developer",
            plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, developer.Id.Value, 1, 4, "build"),
            plannerEvidence: new PlannerEvidencePayload(4, "build", "post-implementation", "developer",
                "Sanctioned Infrastructure test-project build receipt and exact affected class identities",
                "Developer owns; Acceptance executes", null, null, null)).Request;
        Assert.Equal(developer.Id, kernel.PredictHumanInputAnswerOutcome(wait.Id).RoutedTaskId);
        kernel.SubmitHumanInput(wait.Id, "build receipt");
        Assert.Equal(WorkTaskStatus.Assigned, developer.Status);
        Assert.Equal("build receipt", Assert.Single(developer.CriterionRetryFeedback));
        AssertHeld(GroupedAdmissionCandidateProjection.Project(Ready(goal.Id), goal, [wait], null), wait);
    }

    [Fact]
    public void WorkerAnswerCannotRouteOrHold()
    {
        var (kernel, goal, developer) = Setup();
        var wait = Wait(kernel, goal, developer, 4);
        // Typed waits reject direct Worker submissions. Exercise the recorded answer boundary.
        wait.Complete("worker report", AnswerTime, origin: HumanInputAnswerOrigin.Worker);
        Assert.False(OperatorAnswerTranscriptionRoute.Qualifies(goal, wait));
        AssertUnchanged(kernel, goal, developer);
    }

    [Fact]
    public void CompletedRoundDispatchedBeforeAnswerCannotReleaseHold()
    {
        var (kernel, goal, developer) = Setup();
        var wait = Wait(kernel, goal, developer, 4);
        wait.Complete("operator report", AnswerTime, origin: HumanInputAnswerOrigin.Operator);

        Assert.Equal(WorkTaskStatus.Completed, developer.Status);
        Assert.True(developer.LastDispatch!.DispatchedAt < wait.AnsweredAt);
        Assert.True(developer.LastVerification!.CompletedAt > wait.AnsweredAt);
        AssertHeld(GroupedAdmissionCandidateProjection.Project(Ready(goal.Id), goal, kernel, null, new(), null), wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnsafeRetryLeavesEvidenceRequestOpen(bool running)
    {
        var (kernel, goal, developer) = Setup();
        var wait = Wait(kernel, goal, developer, 4);
        kernel.RetryTask(goal.Id, developer.Id, "existing retry", RetryCause.ContractClarification);
        if (running)
            kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord(
                "codex-cli", "implement", "C:\\fixture", AnswerTime));
        else
            kernel.RequestHumanInput(goal.Id, developer.Id, "Clarify requirements");

        var expected = running ? WorkTaskStatus.Running : WorkTaskStatus.WaitingForHuman;
        Assert.Equal(expected, developer.Status);
        var prediction = kernel.PredictHumanInputAnswerOutcome(wait.Id);
        Assert.Equal(HumanInputAnswerEffect.NoTaskEffect, prediction.Effect);
        Assert.Null(prediction.RoutedTaskId);
        var listing = AsyncLocalConsoleRouter.Capture(() => TaskTextView.PrintPendingHumanInput(kernel));
        var line = Assert.Single(listing.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            item => item.StartsWith(wait.Id.Value[..8], StringComparison.Ordinal));
        Assert.Contains("| answer: no task effect", line);
        var refusal = Assert.Throws<InvalidOperationException>(() => kernel.SubmitHumanInput(wait.Id, "operator report"));
        Assert.Contains(running ? "already running" : "waiting for human input", refusal.Message);
        Assert.False(wait.IsCompleted);
        Assert.Equal(expected, developer.Status);
        Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.TaskRetried);
    }

    [Fact]
    public void SupersedingTheBriefReleasesAnEarlierAnswer()
    {
        var (kernel, goal, developer) = Setup();
        var wait = Wait(kernel, goal, developer, 4);
        kernel.SubmitHumanInput(wait.Id, "previous version");
        var ready = Ready(goal.Id);
        AssertHeld(GroupedAdmissionCandidateProjection.Project(ready, goal, [wait], null), wait);
        kernel.ReviseGoalBrief(goal.Id, "Revised evidence requirements", "Replace previous criteria.");
        Assert.Same(ready, GroupedAdmissionCandidateProjection.Project(ready, goal, [wait], null));
    }

    private static void AssertUnchanged(AgentOrchestratorKernel kernel, Goal goal, TaskSpec developer)
    {
        Assert.Equal(WorkTaskStatus.Completed, developer.Status);
        Assert.Empty(developer.CriterionRetryFeedback);
        var ready = Ready(goal.Id);
        Assert.Same(ready, GroupedAdmissionCandidateProjection.Project(ready, goal, kernel, null, new(), null));
    }

    private static void AssertHeld(GateReadyCandidateProjectionResult projection, HumanInputRequest wait)
    {
        var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(projection);
        Assert.Equal(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending, excluded.Reason);
        Assert.Equal(wait.Id.Value, excluded.HoldRequestId);
    }

    private static (AgentOrchestratorKernel, Goal, TaskSpec) Setup(bool field = true, bool withObligations = false)
    {
        var kernel = new AgentOrchestratorKernel(new FixedClock(AnswerTime));
        var developer = new TaskSpec(TaskId.New(), "Implement candidate", AgentRole.Developer);
        var goal = kernel.CreateGoal("Transcribe operator evidence", [developer]);
        var report = field ? RoleReportEvidenceClosureTests.ReportCriterion : "Implement the feature.";
        string[] criteria = ["One", "Two", "Three", "Fourth: " + report, "Fifth: " + report];
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, criteria,
            VerificationClass.TestVerifiable, [], [])
        {
            OperatorOwnedAcceptanceCriteria = withObligations ? criteria[3..] : []
        });
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(-1));
        return (kernel, goal, developer);
    }

    private static void CompleteRound(AgentOrchestratorKernel kernel, Goal goal, TaskSpec developer, DateTimeOffset started)
    {
        kernel.RecordTaskDispatch(goal.Id, developer.Id, new TaskDispatchRecord(
            "codex-cli", "implement", "C:\\fixture", started, BaseCommit: "A"));
        kernel.RecordDispatchResultCommit(goal.Id, developer.Id, "B");
        kernel.RecordDispatchExecutionResult(goal.Id, developer.Id, new TaskVerificationRecord(
            "implement", "C:\\fixture", 0, RoleReportEvidenceClosureTests.DeveloperOutput("deferred - AlphaTests"),
            string.Empty, started.AddMinutes(2), WorkerResultPresent: true, HasCommittedChanges: true,
            DispatchStartedAt: started));
        Assert.Equal(WorkTaskStatus.Completed, developer.Status);
    }

    private static HumanInputRequest Wait(AgentOrchestratorKernel kernel, Goal goal, TaskSpec developer,
        int number, string owner = "developer", int version = 1) =>
        kernel.RequestHumanInputDeduplicated(goal.Id, null, $"Supply report {number}",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: owner,
            plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, developer.Id.Value, version, number, $"report-{number}"),
            plannerEvidence: new PlannerEvidencePayload(number, $"report-{number}", "post-implementation", owner,
                "Deferred report", "Developer owns; Acceptance executes", null, null, null)).Request;

    private static GateReadyCandidateProjectionResult.Ready Ready(GoalId id) => new(new(
        id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior,
        ConductorTransitionDecision.Auto, [$"src/{id.Value}.cs"], [$"resource:{id.Value}"],
        new GateReadyMergeEvidence(new string('b', 40), new string('a', 40),
            GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
}
