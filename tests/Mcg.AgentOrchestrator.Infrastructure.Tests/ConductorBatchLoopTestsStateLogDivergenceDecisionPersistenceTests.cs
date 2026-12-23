using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;

public sealed class ConductorBatchLoopTestsStateLogDivergenceDecisionPersistenceTests(ITestOutputHelper output)
{
    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData("plain")]
    [Xunit.InlineData("conflict")]
    [Xunit.InlineData("idle")]
    public void Readmission_AfterCheckpointAndReload_HasNoLostDecision(string scenario)
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        fixture.RunReadmission(scenario);

        AssertDecisionComparison(fixture, ConductorDecisionPersistenceLoopFixture.ReadmissionMessage);
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData("plain")]
    [Xunit.InlineData("skipped")]
    [Xunit.InlineData("fault")]
    public void MergeEvidence_AfterCheckpointAndReload_HasNoLostDecision(string scenario)
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        fixture.RunMergeEvidence(scenario);
        Assert.True(fixture.TerminalizedListObserved);
        Assert.Equal(GoalStatus.Completed, fixture.StoredGoal().Status);

        AssertDecisionComparison(fixture, ConductorDecisionPersistenceLoopFixture.TerminalizationMessage);
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public void FirstDecisions_AfterTickCheckpointAndReload_HaveNoDivergence(bool skipCheckpoint)
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        var firstDecisions = fixture.RunFirstDecision(skipCheckpoint);
        Assert.Single(firstDecisions.Where(entry => entry.Message == GoalRefinementWorkCoordinator.PendingPolicyReceipt));
        Assert.Contains(firstDecisions, entry => entry.Message.StartsWith("Batch loop tick 1: ", StringComparison.Ordinal));
        if (skipCheckpoint)
        {
            var skipped = fixture.StoredCheckpoints[0].Snapshot;
            foreach (var decision in firstDecisions)
            {
                Assert.DoesNotContain(skipped.Timeline, entry => entry.Kind == decision.Kind &&
                    entry.TaskId is null && entry.OccurredAt == decision.OccurredAt && entry.Message == decision.Message);
            }
        }

        var stored = fixture.Kernel.GetGoal(fixture.GoalId).Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = fixture.ReadLog();
        var report = StateLogDivergenceComparer.Compare(stored, logged);
        Assert.DoesNotContain(report.Items, item => item.Entry.Kind == nameof(ProgressKind.GoalPolicyDecision) &&
            item.Class is StateLogDivergenceClass.Lost or StateLogDivergenceClass.StoredOnly);

        foreach (var decision in firstDecisions.Select(StateLogEntry.FromProgressEvent))
        {
            Assert.Single(stored.Where(entry => entry == decision));
            Assert.Single(logged.Where(line => line.Entry == decision));
        }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void FirstDecisions_RemovingStoredPendingReceipt_ReportsItLost()
    {
        using var fixture = new ConductorDecisionPersistenceLoopFixture(output);
        var firstDecisions = fixture.RunFirstDecision(skipCheckpoint: true);
        var pending = StateLogEntry.FromProgressEvent(Assert.Single(firstDecisions.Where(entry =>
            entry.Message == GoalRefinementWorkCoordinator.PendingPolicyReceipt)));
        var stored = fixture.Kernel.GetGoal(fixture.GoalId).Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = fixture.ReadLog();
        Assert.Single(stored.Where(entry => entry == pending));
        var pendingLog = Assert.Single(logged.Where(line => line.Entry == pending));

        var report = StateLogDivergenceComparer.Compare(stored.Where(entry => entry != pending), logged);
        var lost = Assert.Single(report.Items.Where(item =>
            item.Class == StateLogDivergenceClass.Lost && item.Entry.Kind == nameof(ProgressKind.GoalPolicyDecision)));
        Assert.Equal(pending, lost.Entry);
        Assert.Equal(pendingLog.Cursor, lost.Cursor);
    }

    private static void AssertDecisionComparison(
        ConductorDecisionPersistenceLoopFixture fixture, string message)
    {
        var stored = fixture.StoredGoal().Timeline.Select(StateLogEntry.FromProgressEvent).ToArray();
        var logged = fixture.ReadLog();
        var decision = Assert.Single(logged.Where(line =>
            line.Entry.Message.StartsWith(message, StringComparison.Ordinal)));
        Assert.Equal(nameof(ProgressKind.GoalPolicyDecision), decision.Entry.Kind);
        Assert.Null(decision.Entry.TaskId);
        Assert.Equal(decision.Entry, Assert.Single(stored.Where(entry =>
            entry.Message.StartsWith(message, StringComparison.Ordinal))));

        var report = StateLogDivergenceComparer.Compare(stored, logged);
        var decisionItems = report.Items.Where(item =>
            item.Entry.Message.StartsWith(message, StringComparison.Ordinal)).ToArray();
        Assert.Equal(0, decisionItems.Count(item => item.Class == StateLogDivergenceClass.Lost));
        Assert.Empty(decisionItems);

        // Removing only this stored event must expose it as Lost, rather than exempting it.
        var missing = StateLogDivergenceComparer.Compare(
            stored.Where(entry => entry != decision.Entry), logged);
        var lost = Assert.Single(missing.Items.Where(item => item.Entry == decision.Entry));
        Assert.Equal(StateLogDivergenceClass.Lost, lost.Class);
        Assert.Equal(decision.Cursor, lost.Cursor);
    }
}
