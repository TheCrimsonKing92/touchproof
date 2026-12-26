using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: each case owns its in-memory kernel and event capture.
public sealed class FindingEvidenceRequestProjectionTests
{
    private const string Candidate = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed record Entry(ProgressKind Kind, TaskId? TaskId, string Message);
    private sealed record Difference(Entry Entry, int Expected, int Delivered);

    private static IEnumerable<Difference> CompareProjection(
        IEnumerable<ProgressEvent> added, IEnumerable<ProgressEvent> delivered)
    {
        static Entry Key(ProgressEvent item) => new(item.Kind, item.TaskId, item.Message);

        var expected = added.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
        var actual = delivered.GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
        foreach (var key in expected.Keys.Union(actual.Keys))
        {
            var count = expected.GetValueOrDefault(key);
            var received = actual.GetValueOrDefault(key);
            if (count != received)
                yield return new Difference(key, count, received);
        }
    }

    [Fact]
    public void ComparisonHelperReportsEntryDroppedByWriter()
    {
        var (kernel, goal) = SimpleGoal();
        var task = goal.Tasks.First();
        var writer = new RecordingWriter(dropRequests: true);
        kernel.SetEventWriter(writer);
        var before = goal.Timeline.Count;

        kernel.RecordFindingEvidenceRequest(goal.Id, task.Id, "Run the missing class.");

        var missing = Assert.Single(CompareProjection(goal.Timeline.Skip(before), writer.Events));
        Assert.Equal(new Difference(new Entry(ProgressKind.FindingEvidenceRequestRecorded,
            task.Id, "Run the missing class."), 1, 0), missing);
    }

    private static void AssertRequestProjection(AgentOrchestratorKernel kernel, Goal goal, Action produce)
    {
        var writer = new RecordingWriter();
        kernel.SetEventWriter(writer);
        var before = goal.Timeline.Count;

        produce();

        AssertRequestDelivery(goal.Timeline.Skip(before), writer);
    }

    private static void AssertRequestDelivery(IEnumerable<ProgressEvent> added, RecordingWriter writer)
    {
        var entries = added.ToArray();
        Assert.Contains(entries, item => item.Kind == ProgressKind.FindingEvidenceRequestRecorded);
        Assert.Empty(CompareProjection(entries, writer.Events));
    }

    [Fact]
    public void KernelMessageOverloadDeliversEachEntryOnce()
    {
        var (kernel, goal) = SimpleGoal();
        AssertRequestProjection(kernel, goal, () =>
            kernel.RecordFindingEvidenceRequest(goal.Id, goal.Tasks.First().Id, "Run the focused class."));
    }

    [Fact]
    public void KernelPreTesterEntryOverloadDeliversEachEntryOnce()
    {
        var (kernel, goal) = SimpleGoal();
        var entry = new PreTesterEvidenceEntry("started", Candidate, "pre-tester", [], [], null, []);
        AssertRequestProjection(kernel, goal, () =>
            kernel.RecordFindingEvidenceRequest(goal.Id, goal.Tasks.First().Id, entry, "Check the candidate."));
    }

    [Fact]
    public void KernelReceiptOverloadDeliversEachEntryOnce()
    {
        var (kernel, goal) = SimpleGoal();
        var task = goal.Tasks.First();
        const string guard = $"candidate_sha={Candidate}; finding_round=round; request_identity=request";
        var receipt = new FindingEvidenceRequestReceipt(guard, FindingEvidenceRequestReceipt.BuildRerunGuard(guard),
            task.Id.Value, Candidate, "round", FindingEvidenceRequestReceiptDecision.BaselineArmAbsent,
            "receipt", null, FindingEvidenceRequestReceiptHold.UnconfirmedRedRouting);
        AssertRequestProjection(kernel, goal, () =>
            kernel.RecordFindingEvidenceRequest(goal.Id, task.Id, receipt, "Missing baseline receipt."));
    }

    [Fact]
    public void EvidenceOnlyRoundDeliversEachRequestEntryOnce()
    {
        var (kernel, goal) = SoftwareGoal();
        var developer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Developer);
        var reviewer = goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);
        var finding = new ReviewFinding("detach-class-execution", ReviewFindingState.Open,
            new ReviewFindingLocation("tests/Dispatch.cs", "Detach"),
            "The focused class has no execution receipt.",
            FindingSeverity.Blocking, FindingCategory.SpecCompliance);
        FailReviewerNeedsWork(kernel, goal, reviewer, finding.Description,
            findings: [finding], reviewedCommit: Candidate);
        var dispatch = new TaskDispatchRecord("codex-cli", "developer-retry", "C:\\tmp",
            DateTimeOffset.UtcNow.AddSeconds(1), BaseCommit: Candidate);
        kernel.RecordTaskDispatch(goal.Id, developer.Id, dispatch);
        var request = EvidenceFindingWithRequest("Run the missing class.", id: finding.StableId,
            category: FindingCategory.TestEvidence, project: "Core.Tests", classes: ["DispatchOutcomeClassifyTests"]);
        var stdout = string.Join(Environment.NewLine,
            "WORKER_RESULT:", "files: none", "commands: none", "tests: deferred", "blockers: none",
            $"findings: {JsonSerializer.Serialize(new[] { request })}",
            "touched_anchors: []", "commit: none", "END_WORKER_RESULT");
        var stderr = string.Join(Environment.NewLine,
            DispatchRejectionDiagnosticMarker.Format(false, 0, "none"),
            $"Developer/Tester dispatch did not produce required relevant file-change evidence. branch=goal/test; head={Candidate}; worktree=clean; commits_after_dispatch=0; changed_paths=none.",
            DispatchFailureDiagnosticMarker.Format(DispatchFailureDiagnosticMarker.RequiredFileChangeEvidenceMissing));
        var result = new TaskVerificationRecord(dispatch.Command, dispatch.WorkingDirectory,
            1, stdout, stderr, DateTimeOffset.UtcNow.AddSeconds(2), WorkerResultPresent: true);

        AssertRequestProjection(kernel, goal, () => kernel.RecordDispatchExecutionResult(goal.Id, developer.Id, result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BatchClosureAdmissionThroughConductorGateDeliversEntryOnce(bool holdDispatch)
    {
        var (kernel, goal) = SimpleGoal();
        var writer = new RecordingWriter();
        var gate = new CriticalDispatchLifecycleEventGate(writer);
        kernel.SetEventWriter(gate);
        using var hold = holdDispatch ? gate.Hold(goal.Id, kernel) : null;
        var closure = new FindingEvidenceBatchClosure(new(goal.Tasks.First().Id, Candidate, "round", "basis"), "settled");
        var before = goal.Timeline.Count;

        Assert.True(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => true, () => true,
            gate.AppendTimelineEvent));

        AssertRequestDelivery(goal.Timeline.Skip(before), writer);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StoppedGoalHumanInputReceiptsReachLifecycleOutcomeEvents(bool supersede, bool loadRequests)
    {
        var kernel = new AgentOrchestratorKernel();
        var waiting = new TaskSpec(TaskId.New(), "Clarification", AgentRole.Reviewer);
        var goal = kernel.CreateGoal("Stop with pending input",
            [new TaskSpec(TaskId.New(), "Open work", AgentRole.Developer), waiting]);
        kernel.ActivateGoal(goal.Id, DefaultAgents());
        kernel.RequestHumanInput(goal.Id, waiting.Id, "Proceed?", HumanWaitKind.SpecClarification);
        var snapshot = kernel.ExportSnapshot();
        var state = new GoalStateSnapshot(snapshot.Goals.Single() with { Status = GoalStatus.Active },
            snapshot.HumanInputRequests);
        kernel = new AgentOrchestratorKernel();
        kernel.ReplaceGoalStateWithSnapshot(state.Goal, loadRequests ? state.HumanInputRequests : []);
        var stopped = kernel.GetGoal(goal.Id);
        var before = stopped.Timeline.Count;
        var selector = goal.Id.Value;
        string[] parts = [supersede ? "supersede-goal" : "cancel-goal", selector, "Stop", "--confirm-goal-stop"];

        var outcome = supersede
            ? CliCommandHandlers.ApplyGoalSupersedeWithoutRendering(new(selector, parts), kernel, goal.Id, goal.Id)
            : CliCommandHandlers.ApplyGoalCancelWithoutRendering(new(selector, parts), kernel, goal.Id, goal.Id);
        Assert.True(outcome.ShouldSave);
        var beforeExport = stopped.Timeline.Count;
        GoalLifecycleBatch.Export(kernel, state, ref outcome);

        var receipts = stopped.Timeline.Skip(before).Where(item => item.Kind == ProgressKind.HumanInputReceived).ToArray();
        Assert.NotEmpty(receipts);
        Assert.Contains(stopped.Timeline.Skip(loadRequests ? before : beforeExport),
            item => item.Kind == ProgressKind.HumanInputReceived && item.TaskId == waiting.Id);
        var projected = LifecycleProjection.Events(outcome).Where(item => item.Kind == ProgressKind.HumanInputReceived);
        Assert.Empty(CompareProjection(receipts, projected));
    }

    private sealed class RecordingWriter(bool dropRequests = false) : IGoalLifecycleEventWriter
    {
        public List<ProgressEvent> Events { get; } = [];

        public void AppendTimelineEvent(ProgressEvent progressEvent)
        {
            if (dropRequests && progressEvent.Kind == ProgressKind.FindingEvidenceRequestRecorded)
                return;
            Events.Add(progressEvent);
        }

        public void AppendGoalCreated(GoalId goalId, string objective) { }
        public void AppendClarificationNeeded(GoalId goalId, string clarificationId) { }
        public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> keys, string command) { }
        public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) { }
        public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) { }
        public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures) { }
        public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt,
            string reason, string capturedAcceptanceCriteriaHash) { }
        public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) { }
        public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) { }
        public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha) { }
        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) { }
        public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, GoalStatus status, string reason, string source) { }
        public void AppendGoalEvictedFromConductor(GoalId goalId, GoalStatus status, string trigger) { }
        public void AppendCleanedUp(GoalId goalId) { }
        public void AppendProgressiveReviewGlanceReceipt(GoalId goalId, TaskId taskId, string trigger, string inputsHash,
            string verdict, string note, int inputTokens, int outputTokens, int totalTokens, TimeSpan wallTime,
            string? model, string? profile) { }
        public void AppendProgressiveReviewGlanceSummary(GoalId goalId, int totalGlances, int onTrack, int concern,
            int fundamentalMisdirection, int invalid, int totalTokens) { }
    }
}
