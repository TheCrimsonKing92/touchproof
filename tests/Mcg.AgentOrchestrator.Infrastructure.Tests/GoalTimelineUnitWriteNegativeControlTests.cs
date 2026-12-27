using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTimelineUnitWriteNegativeControlTests
{
    [Fact]
    public async Task RemovingOppositeCopiesIdentifiesBothRecords()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var (kernel, goal) = ConductorBatchLoopTestsShared.SimpleGoal();
        kernel.RecordGoalPolicyDecision(goal.Id, "remove stored");
        kernel.RecordGoalPolicyDecision(goal.Id, "remove logged");
        await fixture.Repository.SaveAsync(kernel);
        var stored = (await fixture.Repository.LoadAsync()).GetGoal(goal.Id).Timeline.Select(StateLogEntry.FromProgressEvent).ToList();
        var logged = GoalTimelineUnitWriteSequenceTests.Read(GoalTimelineUnitWriteSequenceTests.Writer(fixture), goal.Id).ToList();
        Assert.Empty(StateLogDivergenceComparer.Compare(stored, logged).Items);
        var first = Assert.Single(logged, line => line.Entry.Message == "remove stored");
        var second = Assert.Single(logged, line => line.Entry.Message == "remove logged");
        var original = stored.ToArray();
        var secondPosition = Array.IndexOf(original, second.Entry);
        Assert.Equal(second.Cursor, (long)secondPosition);
        Assert.True(stored.Remove(first.Entry));
        var lost = new StateLogDivergence(StateLogDivergenceClass.Lost, first.Entry, first.Cursor);
        Assert.Equal(lost, Assert.Single(StateLogDivergenceComparer.Compare(stored, logged).Items));
        Assert.True(logged.Remove(second));
        var final = StateLogDivergenceComparer.Compare(stored, logged);
        Assert.Equal(2, final.Items.Count);
        Assert.Contains(lost, final.Items);
        var storedOnly = Assert.Single(final.Items, item => item.Class == StateLogDivergenceClass.StoredOnly);
        Assert.Equal(original[secondPosition], storedOnly.Entry);
    }
}
