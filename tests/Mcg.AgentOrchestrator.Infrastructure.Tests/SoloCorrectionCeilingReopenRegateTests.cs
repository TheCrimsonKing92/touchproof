using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: in-memory goals and a collaboration store in each fixture's unique directory.
public sealed class SoloCorrectionCeilingReopenRegateTests
{
    [Fact]
    public async Task ReopenRegate_VerifiedSoloCeilingHold_AcceptedWithoutWorkerRound()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.ReachVerifiedCeiling();
        var goal = fixture.Goal;
        var task = Assert.Single(goal.Tasks);
        var tasksBefore = goal.Tasks.Select(item => (item.Id, item.Status, item.LastDispatch)).ToArray();
        var workerEventsBefore = goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray();
        Assert.NotNull(goal.LatestAcceptanceFailure);
        Assert.Equal(4, goal.AutomaticAcceptanceRetryCount);
        fixture.AllowRoute = false;
        var (adjudication, store, intent, payload) = CreateAdjudication(fixture, task);

        adjudication.Apply(fixture.Kernel, goal, task, intent, payload, DateTimeOffset.UnixEpoch);

        var decision = await store.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.Equal(EffectReceiptStatus.Applied, decision!.Effect!.Status);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Null(goal.LatestAcceptanceFailure);
        Assert.Null(goal.RetainedAcceptanceFailure);
        Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
        Assert.Equal(tasksBefore, goal.Tasks.Select(item => (item.Id, item.Status, item.LastDispatch)).ToArray());
        Assert.Equal(workerEventsBefore, goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray());
    }

    [Fact]
    public async Task ReopenRegate_RestoredDeferredSoloCeilingHold_AcceptedWithoutWorkerRound()
    {
        using var fixture = new SoloCorrectionTestFixture();
        var routedHold = fixture.ReachDeferredVerifiedCeiling();
        var goal = fixture.Goal;
        Assert.Equal(SoloHoldReasons.CorrectionCeiling, routedHold.Decision?.DiscriminatingEvidence);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.True(goal.AcceptanceFailureDeferredForRetry);
        Assert.Null(goal.LatestAcceptanceFailure);
        Assert.Equal("attempt", goal.RetainedAcceptanceFailure?.AttemptId);
        Assert.Equal(4, goal.AutomaticAcceptanceRetryCount);

        var hold = Assert.IsType<ConductorAdvanceOutcome.Held>(
            fixture.Handler().Hold(goal, goal.Id.Value[..8], fixture.Policy, SoloHoldReasons.CorrectionCeiling).Outcome);
        Assert.Contains(SoloHoldReasons.CorrectionCeiling, hold.Reason);
        Assert.Contains("attempt=attempt", hold.Reason);

        var task = Assert.Single(goal.Tasks);
        var tasksBefore = goal.Tasks.Select(item => (item.Id, item.Status, item.LastDispatch)).ToArray();
        var workerEventsBefore = goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray();
        fixture.AllowRoute = false;
        var (adjudication, store, intent, payload) = CreateAdjudication(fixture, task);

        fixture.Kernel.ValidateAcceptanceGateRetry(goal.Id, payload.Text);
        Assert.True(SoloAcceptanceCorrectionHold.IsHeld(goal));
        adjudication.Apply(fixture.Kernel, goal, task, intent, payload, DateTimeOffset.UnixEpoch);

        var decision = await store.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.Equal(EffectReceiptStatus.Applied, decision!.Effect!.Status);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Null(goal.LatestAcceptanceFailure);
        Assert.Null(goal.RetainedAcceptanceFailure);
        Assert.False(goal.AcceptanceFailureDeferredForRetry);
        Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
        Assert.Equal(tasksBefore, goal.Tasks.Select(item => (item.Id, item.Status, item.LastDispatch)).ToArray());
        Assert.Equal(workerEventsBefore, goal.Timeline
            .Where(entry => entry.Kind is ProgressKind.TaskRetried or ProgressKind.TaskDispatchRecorded).ToArray());
    }

    [Fact]
    public async Task VerifiedGoalWithoutSoloMarkersOrApparatus_RefusedByAcceptanceRetryAndReopenRegate()
    {
        using var fixture = new SoloCorrectionTestFixture();
        var goal = fixture.Goal;
        var task = Assert.Single(goal.Tasks);
        fixture.Kernel.RecordAcceptanceFailure(goal.Id, ["gate"]);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.False(SoloAcceptanceCorrectionHold.IsHeld(goal));
        var before = JsonSerializer.Serialize(fixture.Kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] });
        var (adjudication, store, intent, payload) = CreateAdjudication(fixture, task);

        var retry = Assert.Throws<InvalidOperationException>(() =>
            fixture.Kernel.ValidateAcceptanceGateRetry(goal.Id, payload.Text));
        Assert.Contains("Verified solo acceptance correction hold", retry.Message);
        var reopen = Assert.Throws<OperatorIntentAdjudicationRejectedException>(() =>
            adjudication.Apply(fixture.Kernel, goal, task, intent, payload, DateTimeOffset.UnixEpoch));
        Assert.StartsWith("goal-not-acceptance-failed", reopen.Reason);

        var decision = await store.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.Equal(EffectReceiptStatus.Rejected, decision!.Effect!.Status);
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }));
    }

    [Fact]
    public async Task VerifiedGoalWithDeferredFailureWithoutSoloMarkers_RefusedByAcceptanceRetryAndReopenRegate()
    {
        using var fixture = new SoloCorrectionTestFixture();
        fixture.Kernel.RecordAcceptanceFailure(fixture.Goal.Id, ["gate"]);
        fixture.Goal.DeferAcceptanceFailureForRetry();
        fixture.Restart();

        var goal = fixture.Goal;
        var task = Assert.Single(goal.Tasks);
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.True(goal.AcceptanceFailureDeferredForRetry);
        Assert.Null(goal.LatestAcceptanceFailure);
        var failure = goal.RetainedAcceptanceFailure;
        Assert.NotNull(failure);
        Assert.Null(failure.AttemptId);
        Assert.Null(failure.SoloFailureReceipt);
        Assert.False(SoloAcceptanceCorrectionHold.IsHeld(goal));
        var before = JsonSerializer.Serialize(fixture.Kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] });
        var (adjudication, store, intent, payload) = CreateAdjudication(fixture, task);

        var retry = Assert.Throws<InvalidOperationException>(() =>
            fixture.Kernel.ValidateAcceptanceGateRetry(goal.Id, payload.Text));
        Assert.Contains("Verified solo acceptance correction hold", retry.Message);
        var reopen = Assert.Throws<OperatorIntentAdjudicationRejectedException>(() =>
            adjudication.Apply(fixture.Kernel, goal, task, intent, payload, DateTimeOffset.UnixEpoch));
        Assert.StartsWith("goal-not-acceptance-failed", reopen.Reason);

        var decision = await store.GetDecisionStateAsync($"adjudicate-{intent.Id}");
        Assert.Equal(EffectReceiptStatus.Rejected, decision!.Effect!.Status);
        Assert.Equal(before, JsonSerializer.Serialize(fixture.Kernel.ExportGoalSnapshot(goal.Id) with { Timeline = [] }));
    }

    private static (OperatorIntentAdjudication Adjudication, CollaborationItemStore Store,
        OperatorIntentRecord Intent, AdjudicateOperatorIntentPayload Payload)
        CreateAdjudication(SoloCorrectionTestFixture fixture, TaskSpec task)
    {
        const long version = 7;
        var store = CollaborationItemStore.ForDirectory(fixture.Root);
        var adjudication = new OperatorIntentAdjudication(store, _ => version, new AdjudicationEvidenceResolver(),
            hasLiveAcceptanceAttempt: _ => false);
        var payload = new AdjudicateOperatorIntentPayload(
            "reopen-regate", "Operator reviewed the gate evidence", ["operator-reviewed-gate"], version, fixture.Root);
        var id = Guid.NewGuid().ToString("N");
        var intent = new OperatorIntentRecord(id, id, OperatorIntentVerbs.Adjudicate, fixture.Goal.Id.Value, task.Id.Value,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            [], "operator", "cli", "local-process", DateTimeOffset.UnixEpoch, ActorKind: OperatorActorKind.Human);
        return (adjudication, store, intent, payload);
    }
}
