using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalBuildRootStartupReconciliationTests
{
    [Fact]
    public void Startup_records_reports_and_baselines_preexisting_roots()
    {
        using var fixture = new GoalBuildRootFixture();
        var goal = GoalBuildRootFixture.Id(1);
        var resolved = fixture.CreateRoot(goal, 1001, register: false);
        var unresolved = fixture.CreateRoot(GoalBuildRootFixture.Id(2), 1002, register: false, writeLease: false);
        fixture.StoreGoal(goal, GoalStatus.Completed);
        static TerminalBuildRootOwnerInspection Ended(int _, DateTimeOffset? __) =>
            new(TerminalBuildRootOwnerLiveness.Gone, "fixture owner exited");
        (GoalId, GoalStatus)[] goals = [(goal, GoalStatus.Completed)];

        var startup = fixture.Tick(goals, Ended);
        Assert.Equal(GoalBuildRootIndex.GoalsFolder(fixture.Storage), Assert.Single(fixture.Files.Listings));
        var rows = new GoalBuildRootIndex(fixture.Db).ReadAll(fixture.Storage);
        Assert.Contains(rows, row => row.RootPath == resolved && row.GoalId == goal.Value && row.HasOwner);
        Assert.Contains(rows, row => row.RootPath == unresolved && !row.HasOwner);
        var defects = startup.OperatorEvents.Where(IsDefect).ToArray();
        Assert.Equal(2, defects.Length);
        Assert.Contains(defects, line => line.Contains(resolved) && line.Contains("ownership=resolved"));
        Assert.Contains(defects, line => line.Contains(unresolved) && line.Contains("ownership=unresolved"));
        Assert.Equal(0, startup.GoalRootsExamined);
        Assert.True(Directory.Exists(resolved));
        Assert.True(Directory.Exists(unresolved));

        fixture.Files.Clear();
        Assert.Equal(0, fixture.Tick(goals, Ended).GoalRootsExamined);
        Assert.Empty(fixture.Files.Listings);
        Assert.True(Directory.Exists(resolved));

        var restarted = fixture.Tick(goals, Ended, state: new TerminalGoalSweep.OwnedRootSweepState());
        Assert.Single(fixture.Files.Listings);
        Assert.DoesNotContain(restarted.OperatorEvents, IsDefect);
        Assert.True(Directory.Exists(unresolved));
    }

    private static bool IsDefect(string line) => line.StartsWith("SWEEP_GOAL_ROOT_UNINDEXED ", StringComparison.Ordinal);
}
