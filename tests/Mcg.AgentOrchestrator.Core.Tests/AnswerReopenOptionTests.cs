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

    [Xunit.Fact]
    public void Reviewer_answer_routes_only_the_last_earlier_developer_and_records_one_retry()
    {
        var (kernel, goal, developer, reviewer, request, tester) = DeveloperRouteRound();
        var earlierDeveloper = goal.Tasks[0];
        kernel.ReportTaskProgress(goal.Id, tester.Id, WorkTaskStatus.Completed, "Candidate verified.");
        var timelineStart = goal.Timeline.Count;

        var prediction = kernel.PredictHumanInputAnswerOutcome(request.Id, routeDeveloper: true);
        Assert.Equal(HumanInputAnswerEffect.RoutesOwningDeveloper, prediction.Effect);
        Assert.Equal(developer.Id, prediction.RoutedTaskId);
        Assert.Equal(WorkTaskStatus.Assigned, prediction.ResultingStatus);
        Assert.False(request.IsCompleted);
        Assert.Equal(WorkTaskStatus.Completed, developer.Status);

        kernel.SubmitHumanInputCore(request.Id, Answer, null, HumanInputAnswerOrigin.Operator,
            supersedeSiblings: true, isAutoDefaulted: false, routeDeveloper: true);
        var duplicate = Assert.Throws<InvalidOperationException>(() =>
            kernel.SubmitHumanInputCore(request.Id, "A different answer.", null, HumanInputAnswerOrigin.Operator,
                supersedeSiblings: true, isAutoDefaulted: false, routeDeveloper: true));

        Assert.Contains("has already been answered", duplicate.Message);
        Assert.True(request.IsCompleted);
        Assert.Equal(Answer, request.Answer);
        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.Equal(WorkTaskStatus.Assigned, tester.Status);
        Assert.Equal(WorkTaskStatus.Assigned, developer.Status);
        Assert.Equal(WorkTaskStatus.Completed, earlierDeveloper.Status);
        Assert.Equal(Answer, developer.AcceptedRetryFeedback?.Message);
        Assert.Equal(RetryCause.NewSourceFinding, developer.PendingRetryCause);
        var entries = goal.Timeline.Skip(timelineStart).ToArray();
        Assert.Equal(Answer, Assert.Single(entries,
            entry => entry.TaskId == developer.Id && entry.Kind == ProgressKind.TaskRetried).Message);
        Assert.DoesNotContain(entries, entry => entry.TaskId == reviewer.Id && entry.Kind == ProgressKind.TaskCompleted);
    }

    [Xunit.Fact]
    public async Task Routed_answer_and_developer_retry_exclude_a_concurrent_reader_under_the_request_lock()
    {
        var (kernel, _, developer, reviewer, request, _) = DeveloperRouteRound();
        var requestLock = kernel.PlannerEvidenceRequestLock;
        using var readerTriedLock = new ManualResetEventSlim();
        var enteredDuringAnswer = false;
        Task<(bool Answered, WorkTaskStatus DeveloperStatus)>? reader = null;
        var recorder = new SubmissionEvents(reviewer, developer, entry =>
        {
            Assert.True(Monitor.IsEntered(requestLock));
            if (entry?.Kind != ProgressKind.HumanInputReceived)
                return;

            Assert.True(request.IsCompleted);
            Assert.Equal(WorkTaskStatus.Completed, developer.Status);
            reader = Task.Run(() =>
            {
                enteredDuringAnswer = Monitor.TryEnter(requestLock);
                if (enteredDuringAnswer)
                    Monitor.Exit(requestLock);
                readerTriedLock.Set();
                lock (requestLock)
                    return (request.IsCompleted, developer.Status);
            });
            Assert.True(readerTriedLock.Wait(TimeSpan.FromSeconds(10)),
                "The concurrent reader did not attempt to acquire the human-input lock.");
        });
        kernel.SetEventWriter(recorder);

        kernel.SubmitHumanInputCore(request.Id, Answer, null, HumanInputAnswerOrigin.Operator,
            supersedeSiblings: true, isAutoDefaulted: false, routeDeveloper: true);

        Assert.False(enteredDuringAnswer);
        Assert.NotNull(reader);
        Assert.Equal((true, WorkTaskStatus.Assigned), await reader.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains((developer.Id, WorkTaskStatus.Completed, WorkTaskStatus.Assigned), recorder.Transitions);
        Assert.DoesNotContain(recorder.States, state => state.Asking == WorkTaskStatus.Completed);
    }

    [Xunit.Theory]
    [Xunit.InlineData(AgentRole.Tester, "must be from a Reviewer")]
    [Xunit.InlineData(AgentRole.Reviewer, "has no earlier Developer")]
    public void Routing_requires_a_reviewer_with_an_earlier_developer(AgentRole askingRole, string reason)
    {
        var (kernel, goal, asking, request, _) = QuestionRound(askingRole, AgentRole.Developer);

        AssertRouteRefused(kernel, goal, asking, request, reason);
    }

    [Xunit.Fact]
    public void Routing_refuses_a_running_task_downstream_of_the_developer()
    {
        var (kernel, goal, _, reviewer, request, tester) = DeveloperRouteRound();
        kernel.RecordTaskDispatch(goal.Id, tester.Id, new TaskDispatchRecord("tester", "worker.exe", "repo", request.RequestedAt));
        kernel.RecordTaskProcessStarted(goal.Id, tester.Id,
            new TaskProcessRecord(12345, "worker.exe", "repo", "out.log", "err.log", "exit.txt", request.RequestedAt, null, null));
        Assert.True(tester.LastProcess!.IsRunning);

        AssertRouteRefused(kernel, goal, reviewer, request, "downstream Tester task");
    }

    [Xunit.Fact]
    public void Routing_and_reopen_are_mutually_exclusive()
    {
        var (kernel, goal, _, reviewer, request, _) = DeveloperRouteRound();

        AssertRouteRefused(kernel, goal, reviewer, request, "Cannot combine --reopen and --route-developer", reopen: true);
    }

    private static void AssertRouteRefused(AgentOrchestratorKernel kernel, Goal goal, TaskSpec asking,
        HumanInputRequest request, string reason, bool reopen = false)
    {
        var timelineStart = goal.Timeline.Count;
        var prediction = Assert.Throws<InvalidOperationException>(() =>
            kernel.PredictHumanInputAnswerOutcome(request.Id, reopen: reopen, routeDeveloper: true));
        var submission = Assert.Throws<InvalidOperationException>(() =>
            kernel.SubmitHumanInputCore(request.Id, Answer, null, HumanInputAnswerOrigin.Operator,
                supersedeSiblings: true, isAutoDefaulted: false, reopen: reopen, routeDeveloper: true));

        Assert.Contains(reason, submission.Message);
        Assert.Equal(prediction.Message, submission.Message);
        Assert.False(request.IsCompleted);
        Assert.Null(request.Answer);
        Assert.Equal(WorkTaskStatus.WaitingForHuman, asking.Status);
        Assert.Equal(timelineStart, goal.Timeline.Count);
    }

    private static (AgentOrchestratorKernel Kernel, Goal Goal, TaskSpec Developer, TaskSpec Reviewer,
        HumanInputRequest Request, TaskSpec Tester) DeveloperRouteRound()
    {
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var earlierDeveloper = new TaskSpec(TaskId.New(), "Prepare the original candidate.", AgentRole.Developer);
        var developer = new TaskSpec(TaskId.New(), "Prepare the current candidate.", AgentRole.Developer);
        var reviewer = new TaskSpec(TaskId.New(), "Review the candidate.", AgentRole.Reviewer);
        var tester = new TaskSpec(TaskId.New(), "Test the candidate.", AgentRole.Tester);
        var goal = kernel.CreateGoal("Clarify the candidate contract.", [earlierDeveloper, developer, reviewer, tester]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.ReportTaskProgress(goal.Id, earlierDeveloper.Id, WorkTaskStatus.Completed, "Original candidate ready.");
        kernel.ReportTaskProgress(goal.Id, developer.Id, WorkTaskStatus.Completed, "Current candidate ready.");
        kernel.RecordTaskDispatch(goal.Id, reviewer.Id, new TaskDispatchRecord("reviewer", "worker.exe", "repo", clock.UtcNow));
        var request = kernel.RequestHumanInput(goal.Id, reviewer.Id, "Which contract applies?", HumanWaitKind.SpecClarification);
        kernel.RecordTaskVerification(goal.Id, reviewer.Id, PassedVerification(clock.UtcNow));
        Assert.Equal(WorkTaskStatus.WaitingForHuman, reviewer.Status);
        Assert.True(Assert.IsType<TaskVerificationRecord>(reviewer.LastVerification).Succeeded);
        return (kernel, goal, developer, reviewer, request, tester);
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

    private sealed class SubmissionEvents(TaskSpec asking, TaskSpec downstream, Action<ProgressEvent?>? observe = null)
        : IGoalLifecycleEventWriter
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
            observe?.Invoke(entry);
        }

        public void AppendTaskStatusTransition(GoalId goalId, TaskId taskId, WorkTaskStatus from, WorkTaskStatus to, string site)
        {
            Transitions.Add((taskId, from, to));
            States.Add((asking.Status, downstream.Status));
            observe?.Invoke(null);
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
