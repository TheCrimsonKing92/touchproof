using Mcg.AgentOrchestrator.Core;

public sealed class TerminalTimelineRefreshTests
{
    [Fact]
    public void CancelledRefreshHandsPendingEntriesToCheckpointAndEvictsGoal()
    {
        var live = new AgentOrchestratorKernel();
        var goal = live.CreateGoal("Refresh during cancellation");
        var seed = live.ExportGoalSnapshot(goal.Id);
        seed.AcknowledgeTimeline?.Invoke();
        var store = AgentOrchestratorKernel.FromSnapshot(live.ExportSnapshot());
        store.CancelGoal(goal.Id, "Operator cancelled");
        live.RecordGoalPolicyDecision(goal.Id, "Decision before refresh");
        var pending = goal.PendingTimeline.Select(entry => entry.Message).ToArray();
        Assert.NotEmpty(pending);

        live.RefreshTrackedGoals(store.ExportSnapshot());

        Assert.Empty(live.Goals);
        var write = live.RefreshState.TerminalWrites[goal.Id];
        Assert.Equal(GoalStatus.Cancelled, write.Current.Status);
        Assert.Equal(pending, write.Current.Timeline.Skip(write.Baseline.Timeline.Count).Select(entry => entry.Message));
    }
}
