using Mcg.AgentOrchestrator.Core;

public sealed class AnswerReopenOptionTests
{
    private const string Answer = "Check the candidate again using the revised contract.";

    [Xunit.Fact]
    public void Reviewer_answer_with_reopen_returns_to_assigned_and_does_not_dispatch_developer()
    {
        var (kernel, goal, reviewer, request, developer) = QuestionRound(AgentRole.Reviewer, AgentRole.Developer);
        var verification = Assert.IsType<TaskVerificationRecord>(reviewer.LastVerification);
        var developerStatus = developer.Status;
        var developerDispatchCount = developer.DispatchHistory.Count;
        var timelineStart = goal.Timeline.Count;

        kernel.SubmitHumanInput(request.Id, Answer, ["revised-contract"], reopen: true);

        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.Equal(Answer, request.Answer);
        Assert.Equal("revised-contract", Assert.Single(request.OperatorGates).DeliverableId);
        Assert.Equal(Answer, reviewer.AcceptedRetryFeedback?.Message);
        Assert.Equal(RetryCause.ContractClarification, reviewer.PendingRetryCause);
        Assert.Null(reviewer.LastVerification);
        Assert.Contains(verification, reviewer.VerificationHistory);
        Assert.Equal(developerStatus, developer.Status);
        Assert.Equal(developerDispatchCount, developer.DispatchHistory.Count);
        Assert.Null(developer.LastDispatch);
        Assert.DoesNotContain(goal.Timeline.Skip(timelineStart), entry => entry.TaskId == developer.Id);
    }

    [Xunit.Fact]
    public void Reviewer_predictions_match_completion_without_reopen_and_another_round_with_reopen()
    {
        var (defaultKernel, defaultGoal, defaultReviewer, defaultRequest, _) =
            QuestionRound(AgentRole.Reviewer, AgentRole.Developer);
        var (reopenKernel, reopenGoal, reopenReviewer, reopenRequest, _) =
            QuestionRound(AgentRole.Reviewer, AgentRole.Developer);
        var defaultTimelineStart = defaultGoal.Timeline.Count;
        var reopenTimelineStart = reopenGoal.Timeline.Count;

        var completion = defaultKernel.PredictHumanInputAnswerOutcome(defaultRequest.Id);
        var reopening = reopenKernel.PredictHumanInputAnswerOutcome(reopenRequest.Id, reopen: true);

        Assert.Equal(new HumanInputAnswerOutcome(HumanInputAnswerEffect.CompletesTask, WorkTaskStatus.Completed), completion);
        Assert.Equal(new HumanInputAnswerOutcome(HumanInputAnswerEffect.ReturnsTaskForAnotherRound, WorkTaskStatus.Assigned), reopening);
        Assert.Equal(completion, reopenKernel.PredictHumanInputAnswerOutcome(reopenRequest.Id));
        Assert.NotEqual(completion, reopening);
        Assert.False(defaultRequest.IsCompleted);
        Assert.False(reopenRequest.IsCompleted);
        Assert.Equal(defaultTimelineStart, defaultGoal.Timeline.Count);
        Assert.Equal(reopenTimelineStart, reopenGoal.Timeline.Count);

        defaultKernel.SubmitHumanInput(defaultRequest.Id, Answer);
        reopenKernel.SubmitHumanInput(reopenRequest.Id, Answer, reopen: true);

        var completed = Assert.Single(defaultGoal.Timeline.Skip(defaultTimelineStart), entry =>
            entry.TaskId == defaultReviewer.Id && entry.Kind == ProgressKind.TaskCompleted);
        Assert.Equal("Task completed after required human input was answered.", completed.Message);
        Assert.Equal(completion.ResultingStatus, defaultReviewer.Status);
        Assert.Contains(reopenGoal.Timeline.Skip(reopenTimelineStart), entry =>
            entry.TaskId == reopenReviewer.Id && entry.Kind == ProgressKind.TaskRetried && entry.Message == Answer);
        Assert.Equal(reopening.ResultingStatus, reopenReviewer.Status);
    }

    [Xunit.Fact]
    public void One_reopen_submission_records_asking_and_downstream_transitions_without_completing_the_asker()
    {
        var (kernel, goal, tester, request, reviewer) = QuestionRound(AgentRole.Tester, AgentRole.Reviewer);
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord("reviewer", "worker.exe", "repo", request.RequestedAt));
        kernel.RecordTaskVerification(goal.Id, reviewer.Id, PassedVerification(request.RequestedAt));
        Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);
        Assert.NotNull(reviewer.LastDispatch);
        Assert.NotNull(reviewer.LastVerification);
        Assert.Equal(HumanInputAnswerEffect.CompletesTask, kernel.PredictHumanInputAnswerOutcome(request.Id).Effect);
        var recorder = new SubmissionEvents(tester, reviewer);
        kernel.SetEventWriter(recorder);

        kernel.SubmitHumanInput(request.Id, Answer, reopen: true);

        Assert.Collection(recorder.Transitions,
            change => Assert.Equal((tester.Id, WorkTaskStatus.WaitingForHuman, WorkTaskStatus.Assigned), change),
            change => Assert.Equal((reviewer.Id, WorkTaskStatus.Completed, WorkTaskStatus.Assigned), change));
        Assert.DoesNotContain(recorder.States, state => state.Asking == WorkTaskStatus.Completed);
        Assert.Equal(WorkTaskStatus.Assigned, tester.Status);
        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.True(request.IsCompleted);
        Assert.Null(reviewer.LastDispatch);
        Assert.Null(reviewer.LastVerification);
        Assert.Collection(recorder.SubmissionEventsFor(tester.Id, reviewer.Id),
            entry => Assert.Equal((tester.Id, ProgressKind.HumanInputReceived, Answer), (entry.TaskId, entry.Kind, entry.Message)),
            entry => Assert.Equal((tester.Id, ProgressKind.TaskRetried, Answer), (entry.TaskId, entry.Kind, entry.Message)),
            entry =>
            {
                Assert.Equal(reviewer.Id, entry.TaskId);
                Assert.Equal(ProgressKind.TaskRetried, entry.Kind);
            });
    }

    [Xunit.Fact]
    public void Running_downstream_refuses_reopen_before_resolving_the_request()
    {
        var (kernel, goal, tester, request, reviewer) = QuestionRound(AgentRole.Tester, AgentRole.Reviewer);
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord("reviewer", "worker.exe", "repo", request.RequestedAt));
        kernel.RecordTaskProcessStarted(goal.Id, reviewer.Id,
            new TaskProcessRecord(12345, "worker.exe", "repo", "out.log", "err.log", "exit.txt", request.RequestedAt, null, null));
        var timelineStart = goal.Timeline.Count;

        var previewError = Assert.Throws<InvalidOperationException>(() => kernel.PredictHumanInputAnswerOutcome(request.Id, reopen: true));
        var answerError = Assert.Throws<InvalidOperationException>(() => kernel.SubmitHumanInput(request.Id, Answer, reopen: true));

        Assert.Contains("has a running process", answerError.Message);
        Assert.Equal(answerError.Message, previewError.Message);
        Assert.False(request.IsCompleted);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, tester.Status);
        Assert.Equal(timelineStart, goal.Timeline.Count);
    }

    [Xunit.Fact]
    public void Retry_still_requires_an_answer_before_retrying_a_waiting_task()
    {
        var (kernel, goal, reviewer, request, _) = QuestionRound(AgentRole.Reviewer, AgentRole.Developer);
        var retry = Assert.Throws<InvalidOperationException>(() =>
            kernel.RetryTask(goal.Id, reviewer.Id, Answer, RetryCause.ContractClarification));
        var interrupted = Assert.Throws<InvalidOperationException>(() =>
            kernel.RequeueInterruptedDispatch(goal.Id, reviewer.Id, Answer, RetryCause.ProviderInterruption));

        Assert.Equal($"Task '{reviewer.Id}' is waiting for human input; answer it before retrying.", retry.Message);
        Assert.Equal(retry.Message, interrupted.Message);
        Assert.False(request.IsCompleted);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, reviewer.Status);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Asking, HumanInputRequest Request, TaskSpec Other)
        QuestionRound(AgentRole askingRole, AgentRole otherRole)
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var asking = new TaskSpec(TaskId.New(), "Evaluate the candidate.", askingRole);
        var other = new TaskSpec(TaskId.New(), "Work on the candidate.", otherRole);
        var goal = kernel.CreateGoal("Clarify the candidate contract.", [asking, other]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        if (otherRole == AgentRole.Developer)
            kernel.ReportTaskProgress(goal.Id, other.Id, WorkTaskStatus.Completed, "Candidate ready.");
        kernel.RecordTaskDispatch(goal.Id, asking.Id, new TaskDispatchRecord("worker", "worker.exe", "repo", clock.UtcNow));
        var request = kernel.RequestHumanInput(goal.Id, asking.Id, "Which contract should the candidate use?", HumanWaitKind.SpecClarification);
        kernel.RecordTaskVerification(goal.Id, asking.Id, PassedVerification(clock.UtcNow));
        Assert.Equal(WorkTaskStatus.WaitingForHuman, asking.Status);
        Assert.True(Assert.IsType<TaskVerificationRecord>(asking.LastVerification).Succeeded);
        return (kernel, goal, asking, request, other);
    }

    private static TaskVerificationRecord PassedVerification(DateTimeOffset at) =>
        new("verify", "repo", 0, "passed", "", at);

    private sealed class SubmissionEvents(TaskSpec asking, TaskSpec downstream) : IGoalLifecycleEventWriter
    {
        private readonly List<ProgressEvent> _timeline = [];
        public List<(TaskId Task, WorkTaskStatus From, WorkTaskStatus To)> Transitions { get; } = [];
        public List<(WorkTaskStatus Asking, WorkTaskStatus Downstream)> States { get; } = [];

        public IEnumerable<ProgressEvent> SubmissionEventsFor(TaskId asker, TaskId later) => _timeline.Where(entry =>
            (entry.TaskId == asker || entry.TaskId == later) &&
            entry.Kind is ProgressKind.HumanInputReceived or ProgressKind.TaskRetried or ProgressKind.TaskCompleted or ProgressKind.TaskDispatchRecorded);

        public void AppendTimelineEvent(ProgressEvent entry)
        {
            _timeline.Add(entry);
            States.Add((asking.Status, downstream.Status));
        }

        public void AppendTaskStatusTransition(GoalId goalId, TaskId taskId, WorkTaskStatus from, WorkTaskStatus to, string site)
        {
            Transitions.Add((taskId, from, to));
            States.Add((asking.Status, downstream.Status));
        }

        public void AppendGoalCreated(GoalId goalId, string objective) { }
        public void AppendClarificationNeeded(GoalId goalId, string clarificationId) { }
        public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> staleTopicKeys, string recoveryCommand) { }
        public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) { }
        public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) { }
        public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures) { }
        public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt, string reason, string capturedAcceptanceCriteriaHash) { }
        public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) { }
        public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) { }
        public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string integrateSha, string goalBranch, string mainSha) { }
        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) { }
        public void AppendCleanedUp(GoalId goalId) { }
        public void AppendProgressiveReviewGlanceReceipt(GoalId goalId, TaskId taskId, string trigger, string inputsHash,
            string verdict, string note, int inputTokens, int outputTokens, int totalTokens, TimeSpan wallTime, string? model, string? profile) { }
        public void AppendProgressiveReviewGlanceSummary(GoalId goalId, int totalGlances, int onTrack, int concern,
            int fundamentalMisdirection, int invalid, int totalTokens) { }
    }
}
