using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class AttentionEvidenceTranscriptionHoldTests
{
    private const string Section = "evidenceTranscriptionHolds";
    private static readonly DateTimeOffset AnswerTime = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    [Fact]
    public void ClassifyNamesEachReleaseReasonAndHoldsAssignedTarget()
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var request = Wait(kernel, goal, developer, 4);
        Assert.False(OperatorAnswerTranscriptionHold.Classify(request, goal).Eligible);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.True(OperatorAnswerTranscriptionHold.Classify(request, goal).IsHeld);

        var obligation = Assert.Single(goal.CriterionEvidenceObligations, item => item.CriterionIndex == 3);
        goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, Ready(goal.Id).Projection.BranchRevision,
            "receipt-4", obligation.RequiredScope, true, "verified", AnswerTime);
        Assert.Equal("criterionClosed", Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([request], goal)).Reason);

        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(1));
        Assert.Equal("dispatchAfterAnswer", Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([request], goal)).Reason);

        var (reviewKernel, reviewGoal, source, _, reviewer) = SetupWithVerificationRoles(AgentRole.Reviewer);
        var review = Wait(reviewKernel, reviewGoal, source, 4, "reviewer");
        reviewKernel.SubmitHumanInput(review.Id, "operator evidence");
        reviewKernel.ReportTaskProgress(reviewGoal.Id, reviewer.Id, WorkTaskStatus.Completed, "Operator close");
        reviewKernel.RecordTaskVerification(reviewGoal.Id, reviewer.Id,
            ManualVerificationRecorder.Create(true, "Accepted evidence", @"C:\fixture", AnswerTime.AddMinutes(1)));
        Assert.Equal("operatorCloseAfterAnswer",
            Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([review], reviewGoal)).Reason);
    }

    [Fact]
    public async Task OperatorCloseAddsReleaseRowAndKeepsHeldRowShape()
    {
        var (kernel, goal, developer, _, reviewer) = SetupWithVerificationRoles(AgentRole.Reviewer);
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.Equal(new[] { "goalId", "heldRequestId", "declaredRole", "criterionNumber",
            "transcriptionRoundId", "transcriptionRoundStatus", "transcriptionRoundNumber", "nextAction" },
            SingleRow(kernel).EnumerateObject().Select(property => property.Name));
        kernel.ReportTaskProgress(goal.Id, reviewer.Id, WorkTaskStatus.Completed, "Operator close");
        kernel.RecordTaskVerification(goal.Id, reviewer.Id,
            ManualVerificationRecorder.Create(true, "Accepted evidence", @"C:\fixture", AnswerTime.AddMinutes(1)));

        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            await repository.SaveAsync(kernel);
            var full = AsyncLocalConsoleRouter.Capture(() =>
                CliAttentionJsonQueryCommand.Execute(["attention", "--json"], repository, workspace, new FixedTime()));
            var payload = Payload(full);
            Assert.False(payload.TryGetProperty(Section, out _));
            var row = Assert.Single(payload.GetProperty("evidenceTranscriptionReleases").EnumerateArray());
            Assert.Equal(new[] { "goalId", "requestId", "criterionNumber", "releaseReason" },
                row.EnumerateObject().Select(property => property.Name));
            Assert.Equal(goal.Id.Value, row.GetProperty("goalId").GetString());
            Assert.Equal(request.Id.Value, row.GetProperty("requestId").GetString());
            Assert.Equal(4, row.GetProperty("criterionNumber").GetInt32());
            Assert.Equal("operatorCloseAfterAnswer", row.GetProperty("releaseReason").GetString());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ReleaseEventAppendsOncePerRequestAndNeverWhileHeld()
    {
        var (kernel, goal, developer) = Setup();
        var fourth = Wait(kernel, goal, developer, 4);
        var fifth = Wait(kernel, goal, developer, 5);
        kernel.SubmitHumanInput(fourth.Id, "fourth");
        kernel.SubmitHumanInput(fifth.Id, "fifth");

        static void Observe(AgentOrchestratorKernel state, Goal observed) =>
            GroupedAdmissionCandidateProjection.RecordTranscriptionReleases([observed], state,
                [new(observed.Id, GroupedAdmissionCandidateProjection.Project(Ready(observed.Id), observed, state, null, new(), null))]);
        static IEnumerable<string> Events(Goal observed) => observed.Timeline
            .Where(entry => entry.Kind == ProgressKind.GoalPolicyDecision &&
                entry.Message.StartsWith("EVIDENCE_TRANSCRIPTION_RELEASED ", StringComparison.Ordinal))
            .Select(entry => entry.Message);

        Observe(kernel, goal);
        Observe(kernel, goal);
        Assert.Empty(Events(goal));
        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(1));
        Observe(kernel, goal);
        Observe(kernel, goal);
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            await repository.SaveAsync(kernel);
            var restored = await repository.LoadAsync();
            var persisted = restored.GetGoal(goal.Id);
            Assert.Collection(Events(persisted), message => Assert.Contains("reason=dispatchAfterAnswer", message),
                message => Assert.Contains("reason=dispatchAfterAnswer", message));
            Observe(restored, persisted);
            Assert.Equal(new[] { fourth, fifth }.Select(request =>
                $"EVIDENCE_TRANSCRIPTION_RELEASED request={request.Id.Value} reason=dispatchAfterAnswer").Order(),
                Events(persisted).Order());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("developer", AgentRole.Developer)]
    [InlineData("tester", AgentRole.Tester)]
    [InlineData("reviewer", AgentRole.Reviewer)]
    public void FullPayloadIdentifiesLatestRoundAndBothExits(string owner, AgentRole role)
    {
        var (kernel, goal, developer, tester, reviewer) = SetupWithVerificationRoles(role);
        var target = role switch
        {
            AgentRole.Tester => tester,
            AgentRole.Reviewer => reviewer,
            _ => developer
        };
        var request = Wait(kernel, goal, developer, 4, owner);
        kernel.SubmitHumanInput(request.Id, "operator evidence");

        var row = SingleRow(kernel);
        Assert.Equal(new[] { "goalId", "heldRequestId", "declaredRole", "criterionNumber",
            "transcriptionRoundId", "transcriptionRoundStatus", "transcriptionRoundNumber", "nextAction" },
            row.EnumerateObject().Select(property => property.Name));
        Assert.Equal(goal.Id.Value, row.GetProperty("goalId").GetString());
        Assert.Equal(request.Id.Value, row.GetProperty("heldRequestId").GetString());
        Assert.Equal(role.ToString(), row.GetProperty("declaredRole").GetString());
        Assert.Equal(4, row.GetProperty("criterionNumber").GetInt32());
        Assert.Equal(target.Id.Value, row.GetProperty("transcriptionRoundId").GetString());
        Assert.Equal("Assigned", row.GetProperty("transcriptionRoundStatus").GetString());
        Assert.Equal(TaskDisplayNumber.Resolve(goal, target.Id), row.GetProperty("transcriptionRoundNumber").GetInt32());
        Assert.Equal($"The {role} commits the evidence, or the operator closes the criterion.",
            row.GetProperty("nextAction").GetString());
    }

    [Fact]
    public void ManualCloseAfterAnswerReleasesReviewerHold()
    {
        var (kernel, goal, developer, _, reviewer) = SetupWithVerificationRoles(AgentRole.Reviewer);
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.Same(request, OperatorAnswerTranscriptionHold.SelectHeld([request], goal));
        var dispatch = reviewer.LastDispatch;

        kernel.ReportTaskProgress(goal.Id, reviewer.Id, WorkTaskStatus.Completed, "Operator close");
        kernel.RecordTaskVerification(goal.Id, reviewer.Id,
            ManualVerificationRecorder.Create(true, "Accepted evidence", @"C:\fixture", AnswerTime.AddMinutes(1)));

        Assert.Same(dispatch, reviewer.LastDispatch);
        Assert.Null(OperatorAnswerTranscriptionHold.SelectHeld([request], goal));
        Assert.IsType<GateReadyCandidateProjectionResult.Ready>(
            GroupedAdmissionCandidateProjection.Project(Ready(goal.Id), goal, kernel, null, new(), null));
    }

    [Fact]
    public void AssignedTargetOrManualCloseBeforeAnswerKeepsHold()
    {
        var (kernel, goal, developer, _, reviewer) = SetupWithVerificationRoles(AgentRole.Reviewer);
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        var close = ManualVerificationRecorder.Create(true, "Accepted evidence", @"C:\fixture", AnswerTime.AddMinutes(1));
        // Attach the evidence without the kernel completing the assigned retry.
        reviewer.RecordVerification(close);
        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.Same(request, OperatorAnswerTranscriptionHold.SelectHeld([request], goal));

        kernel.ReportTaskProgress(goal.Id, reviewer.Id, WorkTaskStatus.Completed, "Operator close");
        kernel.RecordTaskVerification(goal.Id, reviewer.Id, close with { CompletedAt = AnswerTime.AddMinutes(-1) });
        Assert.Equal(WorkTaskStatus.Completed, reviewer.Status);
        Assert.Same(request, OperatorAnswerTranscriptionHold.SelectHeld([request], goal));
        kernel.RecordTaskVerification(goal.Id, reviewer.Id, close with { CompletedAt = AnswerTime });
        Assert.Same(request, OperatorAnswerTranscriptionHold.SelectHeld([request], goal));

        kernel.RecordTaskVerification(goal.Id, reviewer.Id, close);
        Assert.Null(OperatorAnswerTranscriptionHold.SelectHeld([request], goal));
    }

    [Fact]
    public void AbsentOpenAndDismissedRequestsOmitSection()
    {
        var (kernel, goal, developer) = Setup();
        AssertAbsent(kernel);
        var request = Wait(kernel, goal, developer, 4, isDismissible: true);
        AssertAbsent(kernel);
        kernel.DismissHumanInput(request.Id);
        Assert.True(request.WasDismissed);
        AssertAbsent(kernel);
    }

    [Fact]
    public void NewBriefReleasesAnswer()
    {
        var (kernel, goal, developer) = Setup();
        var request = Wait(kernel, goal, developer, 4);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.Equal(request.Id.Value, SingleRow(kernel).GetProperty("heldRequestId").GetString());
        kernel.ReviseGoalBrief(goal.Id, "Revised evidence requirements", "Replace previous criteria.");
        AssertAbsent(kernel);
    }

    [Fact]
    public void CompletedRetryRemovesRow()
    {
        var (kernel, goal, developer) = Setup();
        var request = Wait(kernel, goal, developer, 4);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.Equal(request.Id.Value, SingleRow(kernel).GetProperty("heldRequestId").GetString());
        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(1));
        AssertAbsent(kernel);
    }

    [Fact]
    public void ClosingMatchingCriterionRemovesRow()
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var request = Wait(kernel, goal, developer, 4);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.Equal(request.Id.Value, SingleRow(kernel).GetProperty("heldRequestId").GetString());
        var obligation = Assert.Single(goal.CriterionEvidenceObligations, item => item.CriterionIndex == 3);
        goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, Ready(goal.Id).Projection.BranchRevision,
            "receipt-4", obligation.RequiredScope, true, "verified", AnswerTime);
        AssertAbsent(kernel);
    }

    [Fact]
    public void TwoHeldAnswersProduceOnlyTheAdmissionSelection()
    {
        var (kernel, goal, developer) = Setup();
        var fourth = Wait(kernel, goal, developer, 4);
        var fifth = Wait(kernel, goal, developer, 5);
        kernel.SubmitHumanInput(fourth.Id, "fourth");
        kernel.SubmitHumanInput(fifth.Id, "fifth");
        var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(
            GroupedAdmissionCandidateProjection.Project(Ready(goal.Id), goal, kernel, null, new(), null));
        Assert.Equal(GateReadyCandidateExclusionReason.EvidenceTranscriptionPending, excluded.Reason);
        Assert.Equal(excluded.HoldRequestId, SingleRow(kernel).GetProperty("heldRequestId").GetString());
    }

    [Fact]
    public async Task FullQueryFindsHoldOnlyGoalAndSummaryOmitsSection()
    {
        var (kernel, goal, developer) = Setup();
        var request = Wait(kernel, goal, developer, 4);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        var root = ConductorDriverTests.CreateTempDirectory();
        try
        {
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            StateDbMigrations.EnsureUpToDate(workspace.SqliteStatePath);
            var repository = new SqliteOrchestratorStateRepository(workspace.SqliteStatePath);
            await repository.SaveAsync(kernel);
            Assert.Empty(await repository.ListOpenHumanInputRequestsAsync());
            var full = AsyncLocalConsoleRouter.Capture(() =>
                CliAttentionJsonQueryCommand.Execute(["attention", "--json"], repository, workspace, new FixedTime()));
            var row = Assert.Single(Payload(full).GetProperty(Section).EnumerateArray());
            Assert.Equal(goal.Id.Value, row.GetProperty("goalId").GetString());
            Assert.Equal(request.Id.Value, row.GetProperty("heldRequestId").GetString());
            var summary = AsyncLocalConsoleRouter.Capture(() =>
                CliAttentionJsonQueryCommand.Execute(["attention", "list", "--summary", "--json"],
                    repository, workspace, new FixedTime()));
            Assert.DoesNotContain(Section, summary);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class FixedTime : TimeProvider, IClock
    {
        public DateTimeOffset UtcNow => AnswerTime;
        public override DateTimeOffset GetUtcNow() => AnswerTime;
    }

    private static JsonElement Payload(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("payload").Clone();
    }

    private static JsonElement Render(AgentOrchestratorKernel kernel) =>
        Payload(AttentionAgentReadView.Render([], [], goals: kernel.Goals,
            evidenceTranscriptionHolds: AttentionEvidenceTranscriptionHoldView.Rows([kernel])));

    private static JsonElement SingleRow(AgentOrchestratorKernel kernel) =>
        Assert.Single(Render(kernel).GetProperty(Section).EnumerateArray());

    private static void AssertAbsent(AgentOrchestratorKernel kernel) =>
        Assert.False(Render(kernel).TryGetProperty(Section, out _));

    private static (AgentOrchestratorKernel, Goal, TaskSpec, TaskSpec, TaskSpec) SetupWithVerificationRoles(AgentRole role)
    {
        var kernel = new AgentOrchestratorKernel(new FixedClock(AnswerTime));
        var developer = new TaskSpec(TaskId.New(), "Implement candidate", AgentRole.Developer);
        var tester = new TaskSpec(TaskId.New(), "Verify candidate", AgentRole.Tester);
        var reviewer = new TaskSpec(TaskId.New(), "Inspect diff", AgentRole.Reviewer);
        var earlierTester = new TaskSpec(TaskId.New(), "Check initial candidate", AgentRole.Tester);
        var earlierReviewer = new TaskSpec(TaskId.New(), "Inspect initial diff", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Transcribe verification evidence",
            [developer, earlierTester, earlierReviewer, tester, reviewer]);
        var criterion = role == AgentRole.Developer ? RoleReportEvidenceClosureTests.ReportCriterion : $"{role} report";
        kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
            ["One", "Two", "Three", criterion, "Reviewer report"], VerificationClass.TestVerifiable, [], []));
        kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(-5));
        CompleteVerificationRound(kernel, goal, earlierTester, AnswerTime.AddMinutes(-4));
        CompleteVerificationRound(kernel, goal, earlierReviewer, AnswerTime.AddMinutes(-4));
        CompleteVerificationRound(kernel, goal, tester, AnswerTime.AddMinutes(-3));
        CompleteVerificationRound(kernel, goal, reviewer, AnswerTime.AddMinutes(-2));
        return (kernel, goal, developer, tester, reviewer);
    }

    private static void CompleteVerificationRound(AgentOrchestratorKernel kernel, Goal goal, TaskSpec task,
        DateTimeOffset started)
    {
        kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord(
            "codex-cli", "verify", "C:\\fixture", started, BaseCommit: "B"));
        kernel.RecordTaskVerification(goal.Id, task.Id, new TaskVerificationRecord(
            "verify", "C:\\fixture", 0, RoleReportEvidenceClosureTests.RoleOutput("pass"),
            string.Empty, started.AddSeconds(1), WorkerResultPresent: true));
        kernel.ReportWorkerTaskProgress(goal.Id, task.Id, WorkTaskStatus.Completed, "Verified candidate.");
        Assert.Equal(WorkTaskStatus.Completed, task.Status);
    }

    private static (AgentOrchestratorKernel, Goal, TaskSpec) Setup(bool withObligations = false)
    {
        var kernel = new AgentOrchestratorKernel(new FixedClock(AnswerTime));
        var developer = new TaskSpec(TaskId.New(), "Implement candidate", AgentRole.Developer);
        var goal = kernel.CreateGoal("Transcribe operator evidence", [developer]);
        const string report = RoleReportEvidenceClosureTests.ReportCriterion;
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
        int number, string owner = "developer", int version = 1, bool? isDismissible = null) =>
        kernel.RequestHumanInputDeduplicated(goal.Id, null, $"Supply report {number}",
            kind: HumanWaitKind.ProspectiveAcceptanceEvidence, isDismissible: isDismissible, evidenceOwner: owner,
            plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, developer.Id.Value, version, number, $"report-{number}"),
            plannerEvidence: new PlannerEvidencePayload(number, $"report-{number}", "post-implementation", owner,
                "Deferred report", "Developer owns; Acceptance executes", null, null, null)).Request;

    [Theory]
    [InlineData("tester", AgentRole.Tester)]
    [InlineData("reviewer", AgentRole.Reviewer)]
    public void MissingTargetReleasesAnswerAndCriterionClosureTakesPrecedence(string owner, AgentRole role)
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var request = Wait(kernel, goal, developer, 4, owner);
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.DoesNotContain(goal.Tasks, task => task.RequiredRole == role);
        var classification = OperatorAnswerTranscriptionHold.Classify(request, goal);
        Assert.True(classification.Eligible);
        Assert.Equal(OperatorAnswerTranscriptionHold.ReleaseReason.NoTargetTask, classification.Reason);
        Assert.Equal("noTargetTask", Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([request], goal)).Reason);
        Assert.Null(OperatorAnswerTranscriptionHold.SelectHeld([request], goal));

        var revision = Ready(goal.Id).Projection.BranchRevision;
        var obligation = Assert.Single(goal.CriterionEvidenceObligations, item => item.CriterionIndex == 3);
        goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, revision,
            "receipt-4", obligation.RequiredScope, true, "verified", AnswerTime);
        Assert.Equal("criterionClosed", Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([request], goal, revision)).Reason);
    }

    [Fact]
    public void MissingTargetReleaseAppearsOnceInTimelineAndAttention()
    {
        var (kernel, goal, developer) = Setup();
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");

        void Observe() => GroupedAdmissionCandidateProjection.RecordTranscriptionReleases([goal], kernel,
            [new(goal.Id, GroupedAdmissionCandidateProjection.Project(Ready(goal.Id), goal, kernel, null, new(), null))]);
        Observe();
        Observe();

        var release = Assert.Single(goal.Timeline, entry => entry.Kind == ProgressKind.GoalPolicyDecision &&
            entry.Message.StartsWith("EVIDENCE_TRANSCRIPTION_RELEASED ", StringComparison.Ordinal));
        Assert.Equal($"EVIDENCE_TRANSCRIPTION_RELEASED request={request.Id.Value} reason=noTargetTask", release.Message);
        var row = Assert.Single(AttentionEvidenceTranscriptionHoldView.ReleaseRows([kernel]));
        Assert.Equal(request.Id.Value, row.RequestId);
        Assert.Equal(4, row.CriterionNumber);
        Assert.Equal("noTargetTask", row.ReleaseReason);
        AssertAbsent(kernel);
    }

    [Fact]
    public void AssignedReviewerKeepsAnswerHeld()
    {
        var (kernel, goal, developer, _, reviewer) = SetupWithVerificationRoles(AgentRole.Reviewer);
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");

        Assert.Equal(WorkTaskStatus.Assigned, reviewer.Status);
        Assert.True(OperatorAnswerTranscriptionHold.Classify(request, goal).IsHeld);
        Assert.Same(request, OperatorAnswerTranscriptionHold.SelectHeld([request], goal));
    }

    [Fact]
    public void ClosedCriterionReleasesAnswerWithoutReviewerTask()
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var request = Wait(kernel, goal, developer, 4, "reviewer");
        kernel.SubmitHumanInput(request.Id, "operator evidence");
        Assert.DoesNotContain(goal.Tasks, task => task.RequiredRole == AgentRole.Reviewer);
        Assert.False(OperatorAnswerTranscriptionHold.Classify(request, goal).IsHeld);
        var revision = Ready(goal.Id).Projection.BranchRevision;
        var obligation = Assert.Single(goal.CriterionEvidenceObligations, item => item.CriterionIndex == 3);
        goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, revision,
            "receipt-4", obligation.RequiredScope, true, "verified", AnswerTime);
        Assert.Equal("criterionClosed", Assert.Single(OperatorAnswerTranscriptionHold.SelectReleased([request], goal, revision)).Reason);
        Assert.Null(OperatorAnswerTranscriptionHold.SelectHeld([request], goal, revision));
    }

    [Theory]
    [InlineData('a', false)]
    [InlineData('b', true)]
    public void ExcludedGoalRecordsOnlyCurrentCriterionEvidence(char evidenceRevision, bool current)
    {
        var (kernel, goal, developer) = Setup(withObligations: true);
        var fourth = Wait(kernel, goal, developer, 4);
        var fifth = Wait(kernel, goal, developer, 5);
        kernel.SubmitHumanInput(fourth.Id, "fourth");
        kernel.SubmitHumanInput(fifth.Id, "fifth");
        var ready = Ready(goal.Id);
        var first = OperatorAnswerTranscriptionHold.SelectHeld([fourth, fifth], goal, ready.Projection.BranchRevision);
        var second = first == fourth ? fifth : fourth;
        var obligation = Assert.Single(goal.CriterionEvidenceObligations,
            item => item.CriterionIndex == (second == fourth ? 3 : 4));
        goal.RecordCriterionEvidence(obligation.Id, obligation.Owner, new string(evidenceRevision, 40),
            "receipt", obligation.RequiredScope, true, "verified", AnswerTime);
        var excluded = Assert.IsType<GateReadyCandidateProjectionResult.Excluded>(
            GroupedAdmissionCandidateProjection.Project(ready, goal, kernel, null, new(), null));
        Assert.Equal(first!.Id.Value, excluded.HoldRequestId);
        Assert.Equal(!current, OperatorAnswerTranscriptionHold.Classify(second, goal, ready.Projection.BranchRevision).IsHeld);

        void Observe(string? revision) => GroupedAdmissionCandidateProjection.RecordTranscriptionReleases([goal], kernel,
            [new(goal.Id, excluded)], _ => revision);
        IEnumerable<string> Events() => goal.Timeline.Select(entry => entry.Message)
            .Where(message => message.StartsWith("EVIDENCE_TRANSCRIPTION_RELEASED ", StringComparison.Ordinal));
        Observe(null);
        Assert.Empty(Events());
        Observe(ready.Projection.BranchRevision);
        if (current)
        {
            Assert.Equal($"EVIDENCE_TRANSCRIPTION_RELEASED request={second.Id.Value} reason=criterionClosed", Assert.Single(Events()));
            return;
        }

        Assert.Empty(Events());
        CompleteRound(kernel, goal, developer, AnswerTime.AddMinutes(1));
        Observe(null);
        Assert.Contains($"EVIDENCE_TRANSCRIPTION_RELEASED request={second.Id.Value} reason=dispatchAfterAnswer", Events());
    }

    private static GateReadyCandidateProjectionResult.Ready Ready(GoalId id) => new(new(
        id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior,
        ConductorTransitionDecision.Auto, [$"src/{id.Value}.cs"], [$"resource:{id.Value}"],
        new GateReadyMergeEvidence(new string('b', 40), new string('a', 40),
            GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
}
