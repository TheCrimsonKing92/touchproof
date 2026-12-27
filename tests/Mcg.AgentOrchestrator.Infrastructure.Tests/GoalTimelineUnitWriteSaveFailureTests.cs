using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTimelineUnitWriteSaveFailureTests
{
    [Fact]
    public async Task RollbackRetainsBatchAndRetryPublishesOnce()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var (kernel, goal) = ConductorBatchLoopTestsShared.SimpleGoal();
        await fixture.Repository.SaveAsync(kernel);
        var writer = GoalTimelineUnitWriteSequenceTests.Writer(fixture);
        kernel.SetEventWriter(writer);
        var before = File.ReadAllLines(writer.EventFilePath(goal.Id));
        kernel.RecordGoalPolicyDecision(goal.Id, "pending one");
        goal.Append(new ProgressEvent(goal.Id, null, ProgressKind.TaskNote, "pending two", DateTimeOffset.UtcNow));
        var pending = goal.PendingTimeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        Assert.Equal(2, pending.Length);
        var failing = new SqliteOrchestratorStateRepository(fixture.DatabasePath, null, null,
            beforeOutboxCommit: () => throw new InvalidOperationException("injected timeline rollback"));
        AgentOrchestratorKernel? attempted = null;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.TransactWithOutboxAsync<bool>((loaded, _) =>
        {
            attempted = loaded;
            var current = loaded.GetGoal(goal.Id);
            foreach (var entry in goal.PendingTimeline)
                current.Append(entry);
            return Task.FromResult((true, true, (IReadOnlyList<OrchestratorStateOutboxMessage>)[]));
        }));
        Assert.Equal("injected timeline rollback", error.Message);
        Assert.Equal(before, File.ReadAllLines(writer.EventFilePath(goal.Id)));
        var original = (await fixture.Repository.LoadAsync()).GetGoal(goal.Id);
        Assert.DoesNotContain(original.Timeline, entry => pending.Contains(StateLogEntry.FromProgressEvent(entry)));
        var retry = Assert.IsType<AgentOrchestratorKernel>(attempted);
        var retriedGoal = retry.GetGoal(goal.Id);
        Assert.Equal(pending, retriedGoal.PendingTimeline.Select(StateLogEntry.FromProgressEvent));
        await fixture.Repository.SaveAsync(retry);
        Assert.Empty(retriedGoal.PendingTimeline);
        await fixture.Repository.SaveAsync(retry);
        var stored = (await fixture.Repository.LoadAsync()).GetGoal(goal.Id);
        var logged = GoalTimelineUnitWriteSequenceTests.Read(writer, goal.Id);
        foreach (var entry in pending)
        {
            Assert.Single(stored.Timeline, value => StateLogEntry.FromProgressEvent(value) == entry);
            Assert.Single(logged, line => line.Entry == entry);
        }
    }
}
