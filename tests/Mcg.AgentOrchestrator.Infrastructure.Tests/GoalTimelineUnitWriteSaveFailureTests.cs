using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalTimelineUnitWriteSaveFailureTests
{
    [Fact]
    public async Task FailedVerificationOnlyCheckpointsProgressPendingBeforeCompletion()
    {
        using var fixture = new OperatorProgressCompletionFixture();
        await fixture.Save();
        var writer = new GoalLifecycleEventWriter(fixture.Workspace.GoalLifecycleEventsDirectory);
        var intent = await fixture.Enqueue(fixture.Completion());
        fixture.Kernel.RecordGoalPolicyDecision(fixture.GoalId, "before completion");
        var pending = StateLogEntry.FromProgressEvent(Assert.Single(fixture.Goal.PendingTimeline));

        var error = Assert.Throws<InvalidOperationException>(() => OperatorProgressCompletion.Apply(
            fixture.Kernel, fixture.Goal, fixture.Task, intent, fixture.Completion(), null, _ =>
            {
                Assert.Equal(WorkTaskStatus.Completed, fixture.Task.Status);
                throw new InvalidOperationException("verification failed");
            }));
        Assert.Equal("verification failed", error.Message);
        Assert.Equal(pending, StateLogEntry.FromProgressEvent(Assert.Single(fixture.Goal.PendingTimeline)));
        await fixture.Save();
        await fixture.Reload();
        var stored = fixture.Goal.Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = GoalTimelineUnitWriteTestSupport.Read(writer, fixture.GoalId);
        Assert.Single(stored, entry => entry == pending);
        Assert.Single(logged, line => line.Entry == pending);
        Assert.DoesNotContain(stored, entry => entry.Kind == nameof(ProgressKind.TaskCompleted));
        Assert.DoesNotContain(logged, line => line.Entry.Kind == nameof(ProgressKind.TaskCompleted));
    }

    [Fact]
    public async Task RollbackRetainsBatchAndRetryPublishesOnce()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var (kernel, goal) = ConductorBatchLoopTestsShared.SimpleGoal();
        await fixture.Repository.SaveAsync(kernel);
        var writer = GoalTimelineUnitWriteTestSupport.Writer(fixture);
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
        var logged = GoalTimelineUnitWriteTestSupport.Read(writer, goal.Id);
        foreach (var entry in pending)
        {
            Assert.Single(stored.Timeline, value => StateLogEntry.FromProgressEvent(value) == entry);
            Assert.Single(logged, line => line.Entry == entry);
        }
    }
}
