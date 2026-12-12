using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Xunit;

public sealed class SoloRepairAttentionListingTests : CliCommandTestBase
{
    private const string WaitQuestion = "Can the other goal proceed with this risk?";
    private const string FirstFinding = "[finding-alpha-0001]";
    private const string SecondFinding = "[finding-beta-0002]";

    private protected override bool UsesGit => false;

    [Fact]
    public void UnscopedShowListsEscalationWithBothFindingsWhileAnotherGoalWaits()
    {
        var (workspace, kernel, item) = CreateWorkspaceWithEscalation(withWait: true);

        var output = ExecuteCliAndCapture(["attention", "show"], kernel, workspace);

        Assert.Contains(WaitQuestion, output, StringComparison.Ordinal);
        Assert.Contains($"[Decision] {item.Id[..8]} status={item.Status} goal={item.GoalId![..8]}",
            output, StringComparison.Ordinal);
        AssertEscalationPrintedOnce(output, item);
    }

    [Fact]
    public void PlainAttentionListsEscalationOnceAlongsideHumanWait()
    {
        var (workspace, kernel, item) = CreateWorkspaceWithEscalation(withWait: true);

        var output = ExecuteCliAndCapture(["attention"], kernel, workspace);

        Assert.Contains(WaitQuestion, output, StringComparison.Ordinal);
        AssertEscalationPrintedOnce(output, item);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EscalationWithoutHumanWaitPrintsOnceInBothListings(bool show)
    {
        var (workspace, kernel, item) = CreateWorkspaceWithEscalation(withWait: false);

        var output = ExecuteCliAndCapture(show ? ["attention", "show"] : ["attention"], kernel, workspace);

        AssertEscalationPrintedOnce(output, item);
    }

    [Theory]
    [InlineData(GoalStatus.Completed, true, true)]
    [InlineData(GoalStatus.Completed, true, false)]
    [InlineData(GoalStatus.Completed, false, true)]
    [InlineData(GoalStatus.Completed, false, false)]
    [InlineData(GoalStatus.Cancelled, true, true)]
    [InlineData(GoalStatus.Cancelled, true, false)]
    [InlineData(GoalStatus.Cancelled, false, true)]
    [InlineData(GoalStatus.Cancelled, false, false)]
    [InlineData(GoalStatus.Failed, true, true)]
    [InlineData(GoalStatus.Failed, true, false)]
    [InlineData(GoalStatus.Failed, false, true)]
    [InlineData(GoalStatus.Failed, false, false)]
    [InlineData(GoalStatus.Superseded, true, true)]
    [InlineData(GoalStatus.Superseded, true, false)]
    [InlineData(GoalStatus.Superseded, false, true)]
    [InlineData(GoalStatus.Superseded, false, false)]
    [InlineData(GoalStatus.Parked, true, true)]
    [InlineData(GoalStatus.Parked, true, false)]
    [InlineData(GoalStatus.Parked, false, true)]
    [InlineData(GoalStatus.Parked, false, false)]
    public void InactiveGoalEscalationIsAbsentFromBothListings(GoalStatus status, bool show, bool withWait)
    {
        var (workspace, kernel, item) = CreateWorkspaceWithEscalation(withWait);
        var goalId = new GoalId(item.GoalId!);
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goalId) with { Status = status });

        var liveGoal = kernel.CreateGoal("Review another landing escalation");
        var liveItem = RecordEscalation(workspace, liveGoal, "An independent landing escalation.");

        var output = ExecuteCliAndCapture(show ? ["attention", "show"] : ["attention"], kernel, workspace);

        if (withWait)
            Assert.Contains(WaitQuestion, output, StringComparison.Ordinal);
        AssertAppearsOnce($"dismiss: attention dismiss --item {liveItem.Id}", output);
        Assert.DoesNotContain(item.Id, output, StringComparison.Ordinal);
        Assert.DoesNotContain(item.Id[..8], output, StringComparison.Ordinal);
        Assert.DoesNotContain(FirstFinding, output, StringComparison.Ordinal);
        Assert.DoesNotContain(SecondFinding, output, StringComparison.Ordinal);
    }

    private (OrchestratorWorkspace Workspace, AgentOrchestratorKernel Kernel, CollaborationItem Item)
        CreateWorkspaceWithEscalation(bool withWait)
    {
        var workspace = CreateRefinedWorkspace(CreateTempDirectory());
        var kernel = new AgentOrchestratorKernel();
        if (withWait)
        {
            var waitingGoal = kernel.CreateGoal("Review delivery risk");
            kernel.RequestHumanInput(waitingGoal.Id, null, WaitQuestion, HumanWaitKind.RiskReview);
        }

        var repairGoal = kernel.CreateGoal("Resolve attribution findings");
        kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(repairGoal.Id) with { Status = GoalStatus.Verified });
        var detail = $"Open escalated attribution findings:\n- {FirstFinding} First finding\n- {SecondFinding} Second finding.";
        var hold = SoloBaselineRepairCoordinator.CreateSoloRepairHold(GoalLifecycleState.Verified,
            SoloHoldReasons.RepairEvidenceRequired, detail, escalatedAttribution: true);
        var item = RecordEscalation(workspace, kernel.GetGoal(repairGoal.Id), hold.Reason);
        return (workspace, kernel, item);
    }

    private static CollaborationItem RecordEscalation(OrchestratorWorkspace workspace, Goal goal, string reason)
    {
        var store = CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory);
        var write = OperatorInbox.RecordLandingEscalation(workspace, goal, reason, "conductor:Verified", collaborationStore: store);
        Assert.Equal("ok", write.CollaborationOutcome);
        var item = Assert.Single(store.ListAsync(goal.Id.Value).GetAwaiter().GetResult());
        Assert.Equal(CollaborationItemStatus.Raised, item.Status);
        return item;
    }

    private static void AssertEscalationPrintedOnce(string output, CollaborationItem item)
    {
        AssertAppearsOnce($"dismiss: attention dismiss --item {item.Id}", output);
        Assert.Contains($"    body: {item.Body}", output, StringComparison.Ordinal);
        AssertAppearsOnce(FirstFinding, output);
        AssertAppearsOnce(SecondFinding, output);
    }

    private static void AssertAppearsOnce(string expected, string output) =>
        Assert.Equal(2, output.Split(expected, StringSplitOptions.None).Length);
}
