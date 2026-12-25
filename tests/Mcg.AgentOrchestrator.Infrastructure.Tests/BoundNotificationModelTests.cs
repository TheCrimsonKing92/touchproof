using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Core.NotificationDeliverySpec;

// Parallel-safe: every fixture owns its store, writers, goal and pass timestamps.
public sealed class BoundNotificationModelTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    private static readonly DateTimeOffset Start = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly Key Identity = new("stall", "operator", 1);
    private static readonly Notice Due = new(Identity, Start);

    private static Notice Step(Notice notice, Input input, int seconds = 0)
    {
        var result = Transition(notice, notice.Key, input, Start.AddSeconds(seconds));
        Assert.Null(result.RejectionReason);
        Assert.Equal(input == Input.Pass && notice.State == State.Due, result.RaiseQuestion);
        return result.Next;
    }

    private static void Reject(Notice notice, Key key, Input input, int seconds = 0)
    {
        var result = Transition(notice, key, input, Start.AddSeconds(seconds));
        Assert.NotNull(result.RejectionReason);
        Assert.Same(notice, result.Next);
        Assert.False(result.RaiseQuestion);
    }

    [Xunit.Fact]
    public void Transition_EveryLegalPair_ReachesExpectedState()
    {
        var pending = Step(Due, Input.Pass);
        Assert.Equal(State.Pending, pending.State);
        Assert.Equal(1, pending.PassCount);
        Assert.True(pending.Undelivered);
        var failed = Step(pending, Input.ConductFailed);
        Assert.Equal(Outcome.Failed, failed.Conduct);
        Assert.Equal(Outcome.Failed, Step(failed, Input.TimelineFailed).Timeline);
        var retry = Step(failed, Input.Pass, 1);
        Assert.Equal(2, retry.PassCount);
        Assert.Equal(State.Pending, retry.State);
        var sent = Step(Step(retry, Input.ConductWritten, 1), Input.TimelineWritten, 1);
        Assert.False(sent.Undelivered);
        Assert.Equal(State.Pending, sent.State);
        var alarm = Step(sent, Input.Pass, 2);
        Assert.True(alarm.Undelivered);
        Assert.Same(alarm, Step(alarm, Input.Pass, 3));
        foreach (var active in new[] { Due, pending, alarm })
        {
            var acknowledged = Step(active, Input.Acknowledge);
            Assert.Equal(State.Acknowledged, acknowledged.State);
            Assert.Equal(Closure.OwnerAcknowledged, acknowledged.ClosedBy);
            Assert.Same(acknowledged, Step(acknowledged, Input.Acknowledge));
            var recovered = Step(active, Input.Recover);
            Assert.Equal(Closure.SourceRecovered, recovered.ClosedBy);
            Assert.False(recovered.Undelivered);
            Assert.Same(recovered, Step(recovered, Input.Recover));
        }
    }

    [Xunit.Fact]
    public void Transition_RejectedPairs_LeaveRecordUnchangedWithReason()
    {
        var pending = Step(Due, Input.Pass);
        var alarm = Step(pending, Input.Pass, 900);
        foreach (var input in Enum.GetValues<Input>())
        {
            Reject(pending, Identity with { Generation = 0 }, input);
            if (input != Input.Acknowledge)
                Reject(Step(pending, Input.Acknowledge), Identity, input);
            if (input != Input.Recover)
                Reject(Step(alarm, Input.Recover), Identity, input);
            if (input is Input.Pass or Input.Recover or Input.Acknowledge) continue;
            Reject(Due, Identity, input);
            Reject(alarm, Identity, input);
            Reject(pending, Identity, input, 1);
        }
        Reject(pending, Identity, Input.Pass, -1);
        Reject(Step(pending, Input.ConductWritten), Identity, Input.ConductFailed);
        Reject(Step(pending, Input.TimelineWritten), Identity, Input.TimelineFailed);
        Reject(pending, Identity, (Input)999);
    }

    [Xunit.Fact]
    public void ThirdUnacknowledgedPass_MovesToAlarmedWithUndeliveredMarker()
    {
        var failed = Step(Step(Due, Input.Pass), Input.ConductFailed);
        Assert.True(failed.Undelivered);
        Assert.Equal(State.Pending, failed.State);
        Assert.Equal(Identity.CorrelationKey, failed.Key.CorrelationKey);
        var second = Step(failed, Input.Pass, 1);
        var third = Step(second, Input.Pass, 2);
        Assert.Equal(3, third.PassCount);
        Assert.Equal(State.Alarmed, third.State);
        Assert.True(third.Undelivered);
    }

    [Xunit.Fact]
    public void FifteenMinuteExpiry_MovesToAlarmedWithUndeliveredMarker()
    {
        var first = Step(Due, Input.Pass);
        Assert.Equal(State.Pending, Step(first, Input.Pass, 899).State);
        var expired = Step(first, Input.Pass, 900);
        Assert.Equal(2, expired.PassCount);
        Assert.Equal(State.Alarmed, expired.State);
        Assert.True(expired.Undelivered);
    }

    [Xunit.Fact]
    public void RestartBetweenRaiseAndDelivery_DuplicatePassAndStaleClose_DoNotRaiseAgain()
    {
        var pending = Step(Due, Input.Pass);
        var restored = JsonSerializer.Deserialize<Notice>(JsonSerializer.Serialize(pending))!;
        Assert.Equal(pending, restored);
        Assert.Same(restored, Step(restored, Input.Pass));
        var retry = Step(restored, Input.Pass, 1);
        Assert.Equal(Identity, retry.Key);
        var recovered = Step(retry, Input.Recover);
        Reject(recovered, Identity, Input.Pass, 2);
        var next = Step(new Notice(Identity with { Generation = 2 }, Start), Input.Pass);
        Reject(next, recovered.Key, Input.Recover);
        Reject(next, recovered.Key, Input.Acknowledge);
    }

    [Xunit.Fact]
    public async Task OwnerlessStall_ThrowingConductWriter_LeavesUndeliveredMarkerAndRetriesNextPass()
    {
        using var fixture = new StallFixture();
        fixture.FailConduct = true;
        fixture.Observe(0);
        fixture.Observe(11);
        var item = Assert.Single(await fixture.Store.ListAsync());
        var failed = Read(item);
        Assert.Equal(CollaborationItemStatus.Raised, item.Status);
        Assert.Equal(State.Pending, failed.State);
        Assert.True(failed.Undelivered);
        Assert.Equal(Outcome.Failed, failed.Conduct);
        Assert.Equal(Outcome.Delivered, failed.Timeline);
        Assert.Equal("operator", failed.Key.Addressee);
        Assert.Equal(failed.Key.CorrelationKey, item.CorrelationKey);
        Assert.True(fixture.IntentSeenBeforeAppend);
        fixture.FailConduct = false;
        fixture.Observe(12);
        var delivered = Assert.Single(await fixture.Store.ListAsync());
        Assert.Equal(item.Id, delivered.Id);
        Assert.Equal(CollaborationItemStatus.Delivered, delivered.Status);
        Assert.False(Read(delivered).Undelivered);
        Assert.Equal(2, fixture.Attempts);
        Assert.Single(File.ReadAllLines(fixture.TimelinePath));
        Assert.Single(File.ReadAllLines(fixture.ConductPath));
        fixture.Observe(13);
        var alarm = Read(Assert.Single(await fixture.Store.ListAsync()));
        Assert.Equal(State.Alarmed, alarm.State);
        Assert.True(alarm.Undelivered);
        Assert.Equal(2, fixture.Attempts);
    }

    [Xunit.Fact]
    public async Task FailedStoreWrite_RestartResumesPendingWithoutAnotherQuestion()
    {
        using var fixture = new StallFixture();
        fixture.Observe(0);
        var proxy = DispatchProxy.Create<ICollaborationItemStore, FailAfterIntent>();
        ((FailAfterIntent)proxy).Inner = fixture.Store;
        fixture.Observe(11, proxy);
        var intent = Assert.Single(await fixture.Store.ListAsync());
        Assert.True(Read(intent).Undelivered);
        Assert.Equal(0, fixture.Attempts);
        fixture.Observe(12);
        fixture.Observe(12);
        var sent = Assert.Single(await fixture.Store.ListAsync());
        Assert.Equal(intent.Id, sent.Id);
        Assert.Equal(2, Read(sent).PassCount);
        Assert.Equal(1, fixture.Attempts);
        Assert.Equal(CollaborationItemStatus.Delivered, sent.Status);
        Assert.True(await fixture.Store.TryResolveAsync(sent.CorrelationKey!, "acknowledged"));
        fixture.Observe(13);
        Assert.Equal(CollaborationItemStatus.Resolved, Assert.Single(await fixture.Store.ListAsync()).Status);
    }

    public class FailAfterIntent : DispatchProxy
    {
        internal ICollaborationItemStore Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var operation = targetMethod!.Invoke(Inner, args);
            if (targetMethod.Name == nameof(ICollaborationItemStore.RaiseAsync))
            {
                ((Task<CollaborationItem>)operation!).GetAwaiter().GetResult();
                throw new IOException("Lost store response after durable raise");
            }
            return operation;
        }
    }

    [Xunit.Fact]
    public async Task Recovery_ClosesOldGenerationAndPermitsOneNewNotice()
    {
        using var fixture = new StallFixture();
        fixture.Observe(0);
        fixture.Observe(11);
        var first = Assert.Single(await fixture.Store.ListAsync());
        fixture.Observe(12, recovered: true);
        var resolved = Assert.Single(await fixture.Store.ListAsync());
        Assert.Equal(CollaborationItemStatus.Resolved, resolved.Status);
        Assert.Equal("source-recovered", resolved.Resolution);
        fixture.Observe(13);
        fixture.Observe(24);
        Assert.True(fixture.IntentSeenBeforeAppend);
        var items = await fixture.Store.ListAsync();
        Assert.Equal(2, items.Count);
        var second = Assert.Single(items, item => item.Id != first.Id);
        Assert.NotEqual(first.CorrelationKey, second.CorrelationKey);
        Assert.False(await fixture.Store.TryResolveAsync(first.CorrelationKey!, "late"));
        Assert.Equal(CollaborationItemStatus.Delivered,
            Assert.Single(await fixture.Store.ListAsync(), item => item.Id == second.Id).Status);
    }

    [Xunit.Fact]
    public void OwnerlessStall_EscalationEvent_PassesOperatorOnlyFilter()
    {
        using var fixture = new StallFixture();
        fixture.Observe(0);
        fixture.Observe(11);
        using var document = JsonDocument.Parse(Assert.Single(File.ReadAllLines(fixture.ConductPath)));
        var kind = document.RootElement.GetProperty("eventKind").GetString();
        var detail = document.RootElement.GetProperty("detail").GetString()!;
        Assert.Equal("goal-escalation", kind);
        Assert.StartsWith("ownerless-hold-stalled ", detail, StringComparison.Ordinal);
        Assert.Equal(ConductEventOperatorClassifier.Decision, ConductEventOperatorClassifier.Classify(kind!, detail));
    }

    private static Notice Read(CollaborationItem item) => JsonSerializer.Deserialize<Notice>(item.Body)!;

    private sealed class StallFixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory().FullName;
        private readonly (AgentOrchestratorKernel Kernel, Goal Goal) _source = SimpleGoal();
        internal CollaborationItemStore Store => CollaborationItemStore.ForDirectory(_root);
        internal string ConductPath => Path.Combine(_root, "conduct.log");
        internal string TimelinePath => Timeline().EventFilePath(_source.Goal.Id);
        internal bool FailConduct { get; set; }
        internal int Attempts { get; private set; }
        internal bool IntentSeenBeforeAppend { get; private set; }

        private GoalLifecycleEventWriter Timeline() => new(Path.Combine(_root, "timeline"), new StallClock(),
            sessionRetentionOptions: new DispatchProviderSessionRetentionOptions(TimeSpan.Zero));

        internal void Observe(int minutes, ICollaborationItemStore? store = null, bool recovered = false)
        {
            IntentSeenBeforeAppend = false;
            var driver = MakeDriver();
            driver.HoldEscalationEventWriter = Timeline();
            var writer = new ConductEventLogWriter(ConductPath, utcNow: () => Start, beforeAppendCommit: () =>
            {
                Attempts++;
                var item = Store.ListAsync().GetAwaiter().GetResult()
                    .Single(item => item.Status == CollaborationItemStatus.Raised);
                IntentSeenBeforeAppend = Read(item) is { State: State.Pending, Undelivered: true };
                if (FailConduct) throw new IOException("Conduct unavailable");
            });
            var previous = ConductorBatchLoop.CurrentStallStore.Value;
            try
            {
                ConductorBatchLoop.CurrentStallStore.Value = store ?? Store;
                ConductorBatchLoop.TrackGoalOutcome(_source.Kernel, driver, _source.Goal,
                    recovered ? new ConductorAdvanceOutcome.Executed(GoalLifecycleState.WorkspaceReady, "recovered")
                        : new ConductorAdvanceOutcome.Held(GoalLifecycleState.WorkspaceReady, "awaiting repair"),
                    Start.AddMinutes(minutes), TimeSpan.FromMinutes(10), [], [], writer);
            }
            finally
            {
                ConductorBatchLoop.CurrentStallStore.Value = previous;
            }
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);

        private sealed class StallClock : IClock
        {
            public DateTimeOffset UtcNow => Start;
        }
    }
}
