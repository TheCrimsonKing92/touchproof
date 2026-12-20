using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class PassingVerificationCompletionDecisionTests
{
    private const string Command = "codex exec prompt";
    private const string WorkingDirectory = @"C:\repo";
    private static readonly DateTimeOffset DispatchAt = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<AgentRole, int?, int?, bool> DispatchTimestampRows()
    {
        var rows = new TheoryData<AgentRole, int?, int?, bool>();
        foreach (var role in Enum.GetValues<AgentRole>())
        {
            rows.Add(role, -1, null, false);  // Earlier attempt
            rows.Add(role, 0, null, true);    // Matching attempt
            rows.Add(role, 0, -1, false);     // Earlier start
            rows.Add(role, 0, 0, true);       // Start at dispatch time
            rows.Add(role, null, -1, false);  // Earlier start with no attempt stamp
            rows.Add(role, null, 0, true);    // Start at dispatch time with no attempt stamp
            rows.Add(role, null, null, true); // Neither stamp present
        }
        rows.Add(AgentRole.Developer, 1, null, false); // Later attempt
        return rows;
    }

    [Theory]
    [MemberData(nameof(DispatchTimestampRows))]
    public void IsEligible_ChecksDispatchTimestampsForEveryRole(
        AgentRole role, int? attemptOffsetSeconds, int? startOffsetSeconds, bool expected)
    {
        var (goal, task) = CreateDecisionTask(role);
        // The older local dispatch lets Reviewer and Tester reach the shared guard
        // with stale evidence whose originating dispatch is still in history.
        task.RecordDispatch(NewDispatch(DispatchAt.AddSeconds(-1)));
        task.RecordDispatch(NewDispatch(DispatchAt));
        task.RecordVerification(PassingVerification(DispatchAt) with
        {
            DispatchAttemptAt = attemptOffsetSeconds is { } attempt ? DispatchAt.AddSeconds(attempt) : null,
            DispatchStartedAt = startOffsetSeconds is { } start ? DispatchAt.AddSeconds(start) : null
        });

        AssertDecision(goal, task, [], expected);
    }

    [Theory]
    [InlineData("exit code", false)]
    [InlineData("exit code", true)]
    [InlineData("completed status", false)]
    [InlineData("completed status", true)]
    [InlineData("assigned scope", false)]
    [InlineData("assigned scope", true)]
    [InlineData("blocking request", false)]
    [InlineData("blocking request", true)]
    public void IsEligible_RequiresEachDeveloperGuard(string guard, bool rejects)
    {
        var (goal, task) = CreateDecisionTask(AgentRole.Developer);
        task.RecordDispatch(NewDispatch(DispatchAt));
        task.SetStatus(guard == "completed status" && rejects ? WorkTaskStatus.Completed : WorkTaskStatus.Running);
        task.RecordVerification(PassingVerification(DispatchAt) with
        {
            ExitCode = guard == "exit code" && rejects ? 1 : 0,
            AssignedScopeComplete = !(guard == "assigned scope" && rejects)
        });
        HumanInputRequest[] requests = guard == "blocking request" && rejects
            ? [new(HumanInputRequestId.New(), goal.Id, task.Id, "Which scope applies?", DispatchAt)]
            : [];

        AssertDecision(goal, task, requests, !rejects);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void IsEligible_RequiresCurrentPlannerEvidenceRound(int dispatchBriefVersion, bool expected)
    {
        var task = new TaskSpec(TaskId.New(), "Plan the work", AgentRole.Planner);
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Original brief", [task]);
        kernel.ReviseGoalBrief(goal.Id, "Revised brief");
        Assert.Equal(2, goal.AuthoritativeBrief.Version);
        task.SetStatus(WorkTaskStatus.Running);
        task.RecordDispatch(NewDispatch(DispatchAt) with { BriefVersion = dispatchBriefVersion, BriefSnapshot = goal.Objective });
        var evidence = new HumanInputDirective("Run the completion decision tests", "completion-tests",
            Kind: HumanWaitKind.ProspectiveAcceptanceEvidence,
            PlannerEvidence: new PlannerEvidencePayload(0, "completion-tests", "post-implementation", "acceptance-gate",
                "Passing completion decision tests", "Verify the completion guards", null, null, [nameof(PassingVerificationCompletionDecisionTests)]));
        task.RecordVerification(PassingVerification(DispatchAt) with { PlannerEvidenceBatch = new(evidence, null) });

        AssertDecision(goal, task, [], expected);
    }

    [Theory]
    [InlineData(HumanWaitKind.ProspectiveAcceptanceEvidence, true)]
    [InlineData(HumanWaitKind.PlannerBriefAmendment, false)]
    public void IsEligible_RejectsPlannerBriefAmendment(HumanWaitKind kind, bool expected)
    {
        var (goal, task) = CreateDecisionTask(AgentRole.Planner);
        task.RecordDispatch(NewDispatch(DispatchAt));
        var directive = new HumanInputDirective("Review the completion criterion", "completion-criterion", Kind: kind);
        task.RecordVerification(PassingVerification(DispatchAt) with { PlannerEvidenceBatch = new(directive, null) });

        AssertDecision(goal, task, [], expected);
    }

    [Theory]
    [InlineData(VerificationEvidenceSource.Manual, true)]
    [InlineData(VerificationEvidenceSource.Manual, false)]
    [InlineData(VerificationEvidenceSource.Unspecified, true)]
    [InlineData(VerificationEvidenceSource.Unspecified, false)]
    public void IsEligible_PreservesScopeCheckForNonDispatchEvidence(VerificationEvidenceSource source, bool scopeComplete)
    {
        var (goal, task) = CreateDecisionTask(AgentRole.Developer);
        task.RecordDispatch(NewDispatch(DispatchAt));
        task.RecordVerification(PassingVerification(DispatchAt) with
        {
            EvidenceSource = source,
            DispatchAttemptAt = DispatchAt.AddSeconds(-1),
            DispatchStartedAt = DispatchAt.AddSeconds(-1),
            AssignedScopeComplete = scopeComplete
        });

        AssertDecision(goal, task, [], scopeComplete);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, -1, false)]
    [InlineData(true, 0, true)]
    [InlineData(null, -1, false)]
    [InlineData(null, 0, true)]
    public void RecordDispatchExecutionResult_RequiresCurrentDeveloperTimestamps(
        bool? currentAttempt, int? startOffsetSeconds, bool completes)
    {
        const string stdout = """
            WORKER_RESULT:
            files: src/Foo.cs
            commands: none
            tests: pass - focused verification passed
            commit: none
            blockers: none
            assigned_scope_complete: true
            findings: []
            touched_anchors: []
            criteria_verdicts: []
            verdict: pass
            model_fit: fixture/model - adequate
            skills: none
            confidence: high
            END_WORKER_RESULT
            """;
        var clock = new FakeClock();
        var kernel = new AgentOrchestratorKernel(clock);
        var task = new TaskSpec(TaskId.New(), "Implement the change", AgentRole.Developer);
        var goal = kernel.CreateGoal("Complete the current task attempt", [task]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        var previousAttempt = new TaskDispatchRecord("codex-cli", Command, WorkingDirectory, clock.UtcNow,
            WorkerProviderKind: ProviderKind.OpenAICodexCli);
        kernel.RecordTaskDispatch(goal.Id, task.Id, previousAttempt);
        clock.Advance();
        kernel.RecordTaskDispatch(goal.Id, task.Id, previousAttempt with { DispatchedAt = clock.UtcNow },
            allowPendingRecordedDispatchRefresh: true);
        kernel.RecordDispatchBaseCommit(goal.Id, task.Id, "29edee5c");
        kernel.RecordDispatchResultCommit(goal.Id, task.Id, "ce5e35c1");
        var dispatch = Assert.IsType<TaskDispatchRecord>(task.LastDispatch);
        Assert.NotEqual(previousAttempt.DispatchedAt, dispatch.DispatchedAt);
        var statusBefore = task.Status;
        Assert.Equal(WorkTaskStatus.Running, statusBefore);
        var timelineStart = goal.Timeline.Count;
        DateTimeOffset? attemptAt = currentAttempt switch
        {
            true => dispatch.DispatchedAt,
            false => previousAttempt.DispatchedAt,
            null => null
        };
        DateTimeOffset? startedAt = startOffsetSeconds is { } offset ? dispatch.DispatchedAt.AddSeconds(offset) : null;

        kernel.RecordDispatchExecutionResult(goal.Id, task.Id,
            new TaskVerificationRecord(Command, WorkingDirectory, 0, stdout, string.Empty, clock.UtcNow,
                WorkerResultPresent: true, HasCommittedChanges: true, HeartbeatStandardOutputBytes: stdout.Length,
                DispatchAttemptAt: attemptAt, DispatchStartedAt: startedAt));

        Assert.Equal(completes ? WorkTaskStatus.Completed : statusBefore, task.Status);
        var completionEntries = goal.Timeline.Skip(timelineStart)
            .Where(entry => entry.TaskId == task.Id && entry.Kind == ProgressKind.TaskCompleted);
        if (completes)
            Assert.Single(completionEntries);
        else
            Assert.Empty(completionEntries);
    }

    private static (Goal Goal, TaskSpec Task) CreateDecisionTask(AgentRole role)
    {
        var task = new TaskSpec(TaskId.New(), "Perform the assigned work", role);
        var kernel = new AgentOrchestratorKernel(new FakeClock());
        var goal = kernel.CreateGoal("Evaluate task completion", [task]);
        task.SetStatus(WorkTaskStatus.Running);
        return (goal, task);
    }

    private static TaskDispatchRecord NewDispatch(DateTimeOffset at) => new("local", Command, WorkingDirectory, at);

    private static TaskVerificationRecord PassingVerification(DateTimeOffset dispatchAt) =>
        new(Command, WorkingDirectory, 0, "passed", string.Empty, dispatchAt.AddSeconds(2),
            AssignedScopeComplete: true, EvidenceSource: VerificationEvidenceSource.Dispatch, DispatchAttemptAt: dispatchAt);

    private static void AssertDecision(Goal goal, TaskSpec task, HumanInputRequest[] requests, bool expected)
    {
        var statusBefore = task.Status;
        var eligible = PassingVerificationCompletion.IsEligible(goal, task, requests, allowPlannerArtifactPromotion: false, out _);

        Assert.Equal(expected, eligible);
        Assert.Equal(statusBefore, task.Status);
    }
}
