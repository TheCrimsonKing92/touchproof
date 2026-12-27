using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTimelineUnitWriteSequenceTests
{
    [Theory]
    [InlineData("background")]
    [InlineData("train")]
    [InlineData("revision")]
    [InlineData("park")]
    [InlineData("abandon")]
    [InlineData("supersede")]
    [InlineData("evidence")]
    public async Task CheckpointAndReload(string scenario)
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var repository = fixture.Repository;
        var kernel = new AgentOrchestratorKernel();
        var goal = scenario == "revision"
            ? kernel.CreateGoal("Plan the inventory import", [new TaskSpec(TaskId.New(), "Plan", AgentRole.Planner, "Validate the plan")])
            : GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, ConductorBatchLoopTestsShared.DefaultAgents(), "Import an inventory");
        if (scenario == "revision")
            kernel.ActivateGoal(goal.Id, ConductorBatchLoopTestsShared.DefaultAgents());
        var id = goal.Id;
        var task = Assert.Single(goal.Tasks);
        var writer = Writer(fixture);
        kernel.SetEventWriter(writer);
        if (scenario is "background" or "train") ConductorBatchLoopTestsShared.PassVerification(kernel, goal, task);
        if (scenario == "park") kernel.RequestHumanInput(id, task.Id, "Which feed?");
        if (scenario == "evidence")
            kernel.EscalateTaskFailure(id, task.Id, "evidence required");
        await repository.SaveAsync(kernel);
        var baseline = kernel.ExportGoalSnapshot(id);

        switch (scenario)
        {
            case "background":
                var now = DateTimeOffset.UtcNow;
                Assert.True(ConductorBatchLoop.MarkParallelAcceptanceStarted(kernel, goal,
                    new ConductorParallelAcceptanceAttempt("gate", id.Value, id.Value[..8], 0, null, null, now, now,
                        Environment.ProcessId, ConductorParallelAcceptanceAttemptOutcome.Running, "", "", "", "", "", ""), 1));
                Assert.Equal(GoalStatus.Verifying, goal.Status);
                break;
            case "train":
                AttributeRed(kernel, goal, "first");
                Assert.True(kernel.RestoreVerifiedForClassifiedAcceptanceFailure(id, "re-admit"));
                AttributeRed(kernel, goal, "second");
                Assert.Collection(goal.PendingTimeline.Where(entry => entry.Message.StartsWith("merge train RED attributed", StringComparison.Ordinal)),
                    first => Assert.Contains("first", first.Message), second => Assert.Contains("second", second.Message));
                break;
            case "revision":
                var version = goal.AuthoritativeBrief.Version;
                kernel.ReportTaskProgress(id, task.Id, WorkTaskStatus.Running, "planner API round");
                kernel.ReviseGoalBrief(id, "Plan the revised inventory import");
                Assert.True(PlannerRoundRecovery.TryRequeueObsoleteBriefCompletion(kernel, goal, task, version));
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.TaskNote);
                break;
            case "park":
                kernel.ParkGoal(id, "wait for feed");
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.GoalPolicyDecision);
                kernel.UnparkGoal(id, "feed selected");
                break;
            case "abandon":
                kernel.CancelGoal(id, "withdraw");
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.GoalCancelled);
                break;
            case "supersede":
                kernel.SupersedeGoal(id, "replacement");
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.GoalSuperseded);
                break;
            case "evidence":
                Assert.Equal(GoalStatus.Failed, goal.Status);
                var closure = new FindingEvidenceBatchClosure(
                    new FindingEvidenceBatchIdentity(task.Id, new string('a', 40), "round", "basis"), "recovery");
                Assert.True(FindingEvidenceBatchClosureAdmission.TryApply(goal, closure, () => true, () => true));
                Assert.Contains(goal.PendingTimeline, entry => entry.Kind == ProgressKind.FindingEvidenceRequestRecorded);
                break;
        }

        var expected = goal.PendingTimeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        Assert.NotEmpty(expected);
        var before = Read(writer, id);
        Assert.DoesNotContain(before, line => expected.Contains(line.Entry));
        var changed = new HashSet<GoalId>();
        GoalKernelChange.IncludePendingTimeline(kernel, changed);
        Assert.Equal(id, Assert.Single(changed));
        var requests = CliPersistentStateRunner.BuildConductLoopCheckpointRequests(kernel, changed,
            new Dictionary<string, GoalSnapshot> { [id.Value] = baseline }, repository, fixture.DatabasePath,
            true, out var holds);
        Assert.Empty(holds);
        var results = await repository.CheckpointGoalSnapshotsAsync(requests);
        var result = Assert.Single(results);
        Assert.True(result.IsDurable);
        CliPersistentStateRunner.RebaseCheckpointAfterDurableSave(kernel, result.SaveResult!);
        Assert.Empty(kernel.GetGoal(id).PendingTimeline);
        var stored = (await repository.LoadAsync()).GetGoal(id).Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = Read(writer, id);
        foreach (var entry in expected)
        {
            Assert.Contains(entry, stored);
            Assert.Single(logged, line => line.Entry == entry);
        }
        var report = StateLogDivergenceComparer.Compare(stored, logged);
        Assert.Equal((0, 0, 0), (report.Lost, report.StoredOnly, report.Repeated));
    }

    private static void AttributeRed(AgentOrchestratorKernel kernel, Goal goal, string receiptId)
    {
        var sha = new string('a', 40);
        var member = new MergeTrainMemberBinding(goal.Id, sha, sha, [], [], default, default!, "ready", "", sha);
        var identity = MergeTrainIdentity.Create([member, member with { GoalId = GoalId.New() }], sha, sha, "manifest");
        var receipt = new MergeTrainReceipt(receiptId, identity, MergeTrainGateOutcome.Failed, DateTimeOffset.UtcNow,
            1, ["check"], 1, []);
        MergeTrainAttributedFailure.Apply(receipt, member, goal, "reproduction", 3, [], _ => Assert.Fail("Unexpected ejection"),
            (candidate, checks, branch, main, attribution, attestation) =>
                kernel.RecordAcceptanceFailure(candidate.Id, checks, branch, main, attribution, attestation),
            (target, reason) => kernel.RouteRecordedAcceptanceFailure(target, reason), [new AcceptanceTrxFailure("Inventory.Import.Tests.Apply", "Failed", "red", null)]);
    }

    internal static GoalLifecycleEventWriter Writer(GoalTaskHistoryTestFixture fixture) =>
        new(Path.Combine(Path.GetDirectoryName(fixture.DatabasePath)!, "goal-events"));

    internal static StateLogLine[] Read(GoalLifecycleEventWriter writer, GoalId id) =>
        File.ReadLines(writer.EventFilePath(id)).Select(StateLogDivergenceComparer.ParseLine).OfType<StateLogLine>().ToArray();
}
