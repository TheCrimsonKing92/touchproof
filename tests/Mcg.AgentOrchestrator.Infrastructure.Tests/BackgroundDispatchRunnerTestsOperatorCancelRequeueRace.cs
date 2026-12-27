using static CancelDispatchSupport;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class BackgroundDispatchRunnerTestsOperatorCancelRequeueRace
{
    [Xunit.Theory]
    [Xunit.InlineData(OperatorIntentStatus.Pending)]
    [Xunit.InlineData(OperatorIntentStatus.Claimed)]
    [Xunit.InlineData(OperatorIntentStatus.Applied)]
    public void DeadProcessWithCancelIntentIsNotRequeued(OperatorIntentStatus status)
    {
        var (kernel, goal, task) = RunningTask();
        var store = new CancelDispatchIntentTestStore();
        store.Add(Intent(goal, task) with { Status = status });
        var refusals = new List<string>();
        var runner = new BackgroundDispatchRunner(isStillRunning: _ => false)
        {
            OperatorIntents = store,
            RequeueRefusalLog = refusals.Add
        };

        var recovered = runner.RequeueInterruptedDispatches(kernel);

        Xunit.Assert.Equal(0, recovered);
        Xunit.Assert.Equal(WorkTaskStatus.Running, task.Status);
        Xunit.Assert.DoesNotContain(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried);
        Xunit.Assert.DoesNotContain(goal.Timeline, evt => evt.Message.Contains("Auto-requeued orphaned", StringComparison.Ordinal));
        Xunit.Assert.Contains(refusals, line => line.Contains("reason=operator-cancel-intent", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void ProviderSessionRecordedAfterCancelIntentStillRefusesRequeue()
    {
        var (kernel, goal, task) = RunningTask();
        var store = new CancelDispatchIntentTestStore();
        store.Add(Intent(goal, task));
        kernel.RecordDispatchProviderSessionId(goal.Id, task.Id, "session-after-cancel");
        var runner = new BackgroundDispatchRunner(isStillRunning: _ => false)
        {
            OperatorIntents = store,
            RequeueRefusalLog = _ => { }
        };

        Xunit.Assert.Equal(0, runner.RequeueInterruptedDispatches(kernel));
        Xunit.Assert.Equal(WorkTaskStatus.Running, task.Status);
        Xunit.Assert.DoesNotContain(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried);
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, false)]
    [Xunit.InlineData(true, false)]
    [Xunit.InlineData(false, true)]
    public void NoEffectiveIntentKeepsGenuineOrphanRecovery(bool rejected, bool olderProcess)
    {
        var (kernel, goal, task) = RunningTask();
        var store = new CancelDispatchIntentTestStore();
        if (rejected || olderProcess)
        {
            var intent = Intent(goal, task);
            if (olderProcess)
            {
                var payload = JsonSerializer.Deserialize<CancelDispatchOperatorIntentPayload>(intent.PayloadJson)!;
                intent = intent with { PayloadJson = JsonSerializer.Serialize(payload with { ProcessStartedAt = payload.ProcessStartedAt.AddTicks(-1) }) };
            }
            store.Add(intent with { Status = rejected ? OperatorIntentStatus.Rejected : OperatorIntentStatus.Pending });
        }
        var runner = new BackgroundDispatchRunner(isStillRunning: _ => false) { OperatorIntents = store };

        Xunit.Assert.Equal(1, runner.RequeueInterruptedDispatches(kernel));
        Xunit.Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        Xunit.Assert.Contains(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried &&
            evt.Message.Contains("Auto-requeued orphaned", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void ConductorCancelledRoundStillRequeuesWithoutIntent()
    {
        var (kernel, goal, task) = RunningTask();
        kernel.RecordTaskProcessCancelled(goal.Id, task.Id, task.LastProcess! with
        {
            CompletedAt = DateTimeOffset.UtcNow,
            WasCancelled = true,
            WasCancelledByConductor = true
        });
        var runner = new BackgroundDispatchRunner(isStillRunning: _ => false)
        {
            OperatorIntents = new CancelDispatchIntentTestStore()
        };

        Xunit.Assert.Equal(1, runner.RequeueInterruptedDispatches(kernel));
        Xunit.Assert.Equal(WorkTaskStatus.Assigned, task.Status);
        Xunit.Assert.Contains(goal.Timeline, evt => evt.Kind == ProgressKind.TaskRetried &&
            evt.Message.Contains("after conductor loop stop", StringComparison.Ordinal));
    }

}
