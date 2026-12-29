using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class GoalLifecycleEventCursorAllocationTests
{
    [Fact]
    public async Task FirstSavePublishesBothSidesOfWriterAttachmentAfterSnapshotTransfer()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var kernel = new AgentOrchestratorKernel();
        var goal = kernel.CreateGoal("Transfer pending history.");
        kernel.RecordGoalPolicyDecision(goal.Id, "before attachment");
        var writer = GoalTimelineUnitWriteTestSupport.Writer(fixture);
        kernel.SetEventWriter(writer);
        kernel.RecordGoalPolicyDecision(goal.Id, "after attachment");

        var destination = new AgentOrchestratorKernel();
        destination.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(goal.Id));
        await fixture.Repository.SaveAsync(destination);
        var stored = (await fixture.Repository.LoadAsync()).GetGoal(goal.Id);
        var logged = GoalTimelineUnitWriteTestSupport.Read(writer, goal.Id);
        Assert.Equal(stored.Timeline.Select(StateLogEntry.FromProgressEvent), logged.Select(line => line.Entry));
    }

    [Fact]
    public async Task IndependentWritersShareTheDurableTail()
    {
        using var fixture = new GoalTaskHistoryTestFixture();
        var (kernel, goal) = ConductorBatchLoopTestsShared.SimpleGoal();
        var first = GoalTimelineUnitWriteTestSupport.Writer(fixture);
        var second = GoalTimelineUnitWriteTestSupport.Writer(fixture);
        first.AppendGoalCreated(goal.Id, goal.Objective);
        await fixture.Repository.SaveAsync(kernel);
        kernel.SetEventWriter(first);
        kernel.RecordGoalPolicyDecision(goal.Id, "kernel");
        second.AppendClarificationNeeded(goal.Id, "wait");
        goal.Append(new ProgressEvent(goal.Id, null, ProgressKind.TaskNote, "direct", DateTimeOffset.UtcNow));
        await fixture.Repository.SaveAsync(kernel);
        first.AppendGoalCreated(goal.Id, "tail");
        var lines = File.ReadAllLines(first.EventFilePath(goal.Id));
        var cursors = lines.Select(line => System.Text.Json.Nodes.JsonNode.Parse(line)!["cursor"]!.GetValue<int>()).ToArray();
        Assert.Equal(Enumerable.Range(0, lines.Length), cursors);
        var logged = GoalTimelineUnitWriteTestSupport.Read(first, goal.Id);
        Assert.Equal(new[] { "kernel", "direct" }, logged.TakeLast(2).Select(line => line.Entry.Message));
    }
}
