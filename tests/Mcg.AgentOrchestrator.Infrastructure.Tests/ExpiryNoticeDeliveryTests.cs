using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.App.OwnerConsole;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Core.NotificationDeliverySpec;
using Planner = PlannerBriefAmendmentAnswerRoutingTests.Fixture;
using StoreProxy = ConductorAttributionPendingRecoveryTests.PendingStoreProxy;

// Each case has its own kernel and directory. Reopen the database on every pass.
public sealed class ExpiryNoticeDeliveryTests
{
    [Theory]
    [InlineData("evidence")]
    [InlineData("hold")]
    [InlineData("open")]
    public async Task FailedWriteRetriesSameKey(string kind)
    {
        using var f = new Scenario(kind);
        var proxy = f.Proxy();
        ((StoreProxy)proxy).Raise = (_, _, _, _, key, _) =>
        {
            Assert.Equal(f.Key, key);
            return Task.FromException<CollaborationItem>(new IOException("write failed"));
        };
        Assert.Throws<IOException>(() => f.Tick(proxy));
        Assert.Empty(await f.Store.ListAsync());
        Assert.True(f.Current.Undelivered);
        Assert.Equal(Outcome.Failed, f.Current.Conduct);
        Assert.Equal(1, f.Current.PassCount);

        f.Now = f.Now.AddMinutes(1);
        f.Tick();
        Assert.Equal(f.Key, Assert.Single(await f.Store.ListAsync()).CorrelationKey);
        Assert.Equal(Outcome.Delivered, f.Current.Conduct);
        Assert.False(f.Current.Undelivered);
        Assert.Equal(2, f.Current.PassCount);
    }

    [Theory]
    [InlineData("evidence", false)]
    [InlineData("hold", false)]
    [InlineData("open", false)]
    [InlineData("evidence", true)]
    [InlineData("hold", true)]
    [InlineData("open", true)]
    public async Task RestartAndDuplicateKeepSingleItem(string kind, bool committed)
    {
        using var f = new Scenario(kind);
        var first = f.Now;
        var proxy = f.Proxy();
        ((StoreProxy)proxy).Raise = async (type, goal, subject, body, key, token) =>
        {
            Assert.Equal(State.Pending, f.Current.State);
            Assert.True(f.Current.Undelivered);
            if (committed) await f.Store.RaiseAsync(type, goal, subject, body, key, token);
            throw new OperationCanceledException("interrupted write");
        };
        Assert.Throws<OperationCanceledException>(() => f.Tick(proxy));
        Assert.Equal(Outcome.Outstanding, f.Current.Conduct);
        Assert.Equal(committed ? 1 : 0, (await f.Store.ListAsync()).Count);
        f.Tick();
        var item = Assert.Single(await f.Store.GetAttentionQueueAsync());
        f.Tick();
        Assert.Equal(1, f.Current.PassCount);
        f.Now = first.AddMinutes(1);
        f.Tick();
        Assert.Equal(2, f.Current.PassCount);
        Assert.Equal(first, f.Current.FirstDueAt);
        Assert.Equal(item.Id, Assert.Single(await f.Store.ListAsync()).Id);
        Assert.Equal(f.Key, Assert.Single(await f.Store.GetAttentionQueueAsync()).CorrelationKey);
        if (kind == "evidence")
        {
            var model = new OwnerQuestionReadModel(new OwnerConsoleHarness.FakeState(f.Kernel), f.Root);
            Assert.Equal(item.Id, Assert.Single(await model.ListOpenAsync(CancellationToken.None)).ItemId);
        }
    }

    [Theory]
    [InlineData("evidence", 1)]
    [InlineData("hold", 1)]
    [InlineData("open", 1)]
    [InlineData("evidence", 15)]
    [InlineData("hold", 15)]
    [InlineData("open", 15)]
    public void AlarmsByPassOrElapsedTime(string kind, int minutes)
    {
        using var f = new Scenario(kind);
        f.Tick();
        Assert.Equal(State.Pending, f.Current.State);
        Assert.Equal(f.Source.UtcTicks, f.Current.Key.Generation);
        Assert.Equal("operator", f.Current.Key.Addressee);
        if (minutes == 1)
        {
            f.Now = f.Now.AddMinutes(1);
            f.Tick();
            Assert.Equal(State.Pending, f.Current.State);
        }
        Assert.Empty(f.Messages);
        f.Now = f.Now.AddMinutes(minutes);
        f.Tick();
        Assert.Equal(minutes == 1 ? 3 : 2, f.Current.PassCount);
        Assert.Equal(State.Alarmed, f.Current.State);
        Assert.True(f.Current.Undelivered);
        Assert.Contains($"correlation={f.Key}", Assert.Single(f.Messages));
        f.Now = f.Now.AddMinutes(1);
        f.Tick();
        Assert.Equal(2, f.Messages.Count);
    }

    [Theory]
    [InlineData("evidence", false)]
    [InlineData("hold", false)]
    [InlineData("open", false)]
    [InlineData("evidence", true)]
    [InlineData("hold", true)]
    [InlineData("open", true)]
    public async Task ClosureSurvivesStaleOperations(string kind, bool answer)
    {
        using var f = new Scenario(kind);
        f.Tick();
        var original = f.Current;
        f.Now = f.Now.AddMinutes(1);
        if (!answer)
            f.Kernel.ParkGoal(f.Goal.Id, "Pause the wait.");
        else if (kind == "hold")
            f.Kernel.SupersedeHumanInput(f.Goal.Id, f.Request.Id, "Decline the proposal.",
                HumanInputAnswerOrigin.Operator, PlannerBriefAmendmentDisposition.Decline);
        else if (kind == "open")
            f.Kernel.SubmitHumanInput(f.Request.Id, "Decline the proposal.",
                amendmentDisposition: PlannerBriefAmendmentDisposition.Decline);
        else
            f.Kernel.SubmitHumanInput(f.Request.Id, "Evidence supplied.");

        f.Tick();
        var closed = f.Current;
        Assert.Equal(answer ? Closure.OwnerAcknowledged : Closure.SourceRecovered, closed.ClosedBy);
        Assert.False(closed.Undelivered);
        var stale = new ExpiryNoticeDelivery(f.Store, original.FirstDueAt);
        stale.Close(f.Key, "late", _ => Input.Acknowledge, expected: original.Key);
        stale.Raise(f.Key, f.Goal.Id.Value, f.Request, f.Source, "late", "late", _ => Input.Recover);
        Assert.Equal(closed, f.Current);
        Assert.Empty(await f.Store.GetAttentionQueueAsync());
        Assert.Equal(CollaborationItemStatus.Resolved, Assert.Single(await f.Store.ListAsync()).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderRequestGetsFirstPassAfterNewerRequest(bool closeNewer)
    {
        using var f = new Scenario("evidence");
        var newer = f.Kernel.RequestHumanInput(f.Goal.Id, null, "Confirm the report.");
        var delivery = new ExpiryNoticeDelivery(f.Store, f.Now);
        delivery.Raise(f.Key, f.Goal.Id.Value, newer, f.Source.AddMinutes(1),
            "Newer request", "Newer wait", _ => Input.Recover);
        Assert.Single(await f.Store.GetAttentionQueueAsync());
        if (closeNewer)
        {
            delivery.Close(f.Key, "Answered", _ => Input.Acknowledge);
            Assert.Empty(await f.Store.GetAttentionQueueAsync());
        }

        f.Now = f.Now.AddMinutes(1);
        new ExpiryNoticeDelivery(f.Store, f.Now).Raise(f.Key, f.Goal.Id.Value, f.Request, f.Source,
            "Older request", "Older wait", _ => Input.Recover);
        Assert.Equal(f.Source.UtcTicks, f.Current.Key.Generation);
        Assert.Equal(1, f.Current.PassCount);
        Assert.Equal(Outcome.Delivered, f.Current.Conduct);
        Assert.Equal("Older wait", Assert.Single(await f.Store.GetAttentionQueueAsync()).Body);
    }

    [Fact]
    public async Task OldEpisodeCannotResolveRedetectedWait()
    {
        using var f = new Scenario("evidence");
        f.Tick();
        var first = f.Current;
        var snapshot = f.Kernel.ExportSnapshot();
        f.Kernel.ReplaceWithSnapshot(snapshot with
        {
            Goals = snapshot.Goals.Select(row => row with { Status = GoalStatus.Failed }).ToArray()
        });
        f.Now = f.Now.AddMinutes(1);
        f.Tick();
        Assert.Equal(Closure.SourceRecovered, f.Current.ClosedBy);
        f.Kernel.ReplaceWithSnapshot(snapshot);
        f.Now = f.Now.AddMinutes(1);
        f.Tick();
        var next = f.Current;
        Assert.NotEqual(first.Key, next.Key);
        Assert.Equal(Closure.Open, next.ClosedBy);
        new ExpiryNoticeDelivery(f.Store, f.Now.AddMinutes(1)).Close(f.Key, "late", _ => Input.Recover, expected: first.Key);
        Assert.Equal(next, f.Current);
        Assert.Equal(f.Key, Assert.Single(await f.Store.GetAttentionQueueAsync()).CorrelationKey);
    }

    [Theory]
    [InlineData("evidence")]
    [InlineData("hold")]
    [InlineData("open")]
    public async Task AlarmedRequestRecreatesResolvedDecisionOnNextPass(string kind)
    {
        using var f = new Scenario(kind);
        f.Tick();
        f.Now = f.Now.AddMinutes(15);
        f.Tick();
        Assert.Equal(State.Alarmed, f.Current.State);
        Assert.True(await f.Store.TryResolveAsync(f.Key, "dismissed"));
        f.Now = f.Now.AddMinutes(1);
        f.Tick();
        var item = Assert.Single(await f.Store.GetAttentionQueueAsync());
        Assert.Equal(f.Key, item.CorrelationKey);
        Assert.Equal(f.Goal.Id.Value, item.GoalId);
        Assert.Equal(CollaborationItemType.Decision, item.Type);
    }

    private const string CanaryKey = AcceptanceEngineCircuitBreaker.StateUnavailableOperatorItemCorrelationKey;

    [Fact]
    public async Task CanaryHealthyReadRetriesInterruptedResolution()
    {
        using var f = new CanaryScenario();
        f.Read();
        var original = f.Current.Key;
        var proxy = f.Proxy();
        ((StoreProxy)proxy).Resolve = (_, _, _, _) => Task.FromException<bool>(new IOException("resolve failed"));
        f.Now = f.Now.AddMinutes(1);
        f.Read(proxy, healthy: true);
        Assert.Equal(Closure.SourceRecovered, f.Current.ClosedBy);
        Assert.Single(await f.Store.GetAttentionQueueAsync());

        f.Now = f.Now.AddMinutes(1);
        f.Read(healthy: true);
        Assert.Equal(original, f.Current.Key);
        Assert.Equal(CollaborationItemStatus.Resolved, Assert.Single(await f.Store.ListAsync()).Status);
        Assert.Empty(await f.Store.GetAttentionQueueAsync());
    }

    [Fact]
    public async Task CanaryHealthyReadResolvesLegacyQuestion()
    {
        using var f = new CanaryScenario();
        await f.Store.RaiseAsync(CollaborationItemType.Verify, null, "Unavailable", "Read failed", CanaryKey);
        f.Read(healthy: true);
        Assert.Equal(CollaborationItemStatus.Resolved, Assert.Single(await f.Store.ListAsync()).Status);
    }

    [Fact]
    public async Task CanaryFailedWriteRetriesSameCorrelation()
    {
        using var f = new CanaryScenario();
        string? attempted = null;
        var proxy = f.Proxy();
        ((StoreProxy)proxy).Raise = (_, _, _, _, key, _) =>
        {
            attempted = key;
            return Task.FromException<CollaborationItem>(new IOException("write failed"));
        };
        f.Read(proxy);
        Assert.Equal(CanaryKey, attempted);
        Assert.Empty(await f.Store.ListAsync());
        var failed = f.Current;
        Assert.True(failed.Undelivered);
        Assert.Equal(Outcome.Failed, failed.Conduct);
        Assert.Equal(1, failed.PassCount);

        f.Now = f.Now.AddMinutes(1);
        f.Read();
        var item = Assert.Single(await f.Store.ListAsync());
        Assert.Equal(attempted, item.CorrelationKey);
        Assert.Equal(CollaborationItemType.Verify, item.Type);
        Assert.Null(item.GoalId);
        Assert.Equal(failed.Key, f.Current.Key);
        Assert.Equal(Outcome.Delivered, f.Current.Conduct);
        Assert.False(f.Current.Undelivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanaryRestartKeepsSingleItemAndGeneration(bool committed)
    {
        using var f = new CanaryScenario();
        var proxy = f.Proxy();
        ((StoreProxy)proxy).Raise = async (type, goal, subject, body, key, token) =>
        {
            if (committed) await f.Store.RaiseAsync(type, goal, subject, body, key, token);
            throw new OperationCanceledException("interrupted write");
        };
        f.Read(proxy);
        var first = f.Current;
        Assert.Equal(Outcome.Outstanding, first.Conduct);
        Assert.True(first.Undelivered);
        Assert.Equal(committed ? 1 : 0, (await f.Store.ListAsync()).Count);
        f.Read();
        var item = Assert.Single(await f.Store.GetAttentionQueueAsync());
        Assert.Equal(CanaryKey, item.CorrelationKey);
        Assert.Equal(Outcome.Delivered, f.Current.Conduct);
        f.Read();
        Assert.Equal(1, f.Current.PassCount);
        f.Now = f.Now.AddMinutes(1);
        f.Read();
        Assert.Equal(2, f.Current.PassCount);
        Assert.Equal(first.Key.Generation, f.Current.Key.Generation);
        Assert.Equal(first.FirstDueAt, f.Current.FirstDueAt);
        Assert.Equal(item.Id, Assert.Single(await f.Store.ListAsync()).Id);
        Assert.Equal(item.Id, Assert.Single(await f.Store.GetAttentionQueueAsync()).Id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    public async Task CanaryAlarmsOnceByPassOrElapsedTime(int minutes)
    {
        using var f = new CanaryScenario();
        var first = f.Now;
        f.Read();
        if (minutes == 1)
        {
            f.Now = first.AddMinutes(1);
            f.Read();
        }
        Assert.Empty(f.Messages);
        Assert.Equal(State.Pending, f.Current.State);
        f.Now = f.Now.AddMinutes(minutes);
        f.Read();
        Assert.Equal(minutes == 1 ? 3 : 2, f.Current.PassCount);
        Assert.Equal(State.Alarmed, f.Current.State);
        Assert.True(f.Current.Undelivered);
        Assert.Contains($"correlation={CanaryKey} generation={first.UtcTicks}", Assert.Single(f.Messages));
        f.Now = f.Now.AddMinutes(1);
        f.Read();
        Assert.Single(f.Messages);
        Assert.True(f.Current.Undelivered);
        Assert.Single(await f.Store.ListAsync());
    }

    [Fact]
    public async Task CanaryRecoveryClosesGenerationAndIgnoresStaleClose()
    {
        using var f = new CanaryScenario();
        f.Read();
        var original = f.Current;
        Assert.Single(await f.Store.GetAttentionQueueAsync());
        f.Now = f.Now.AddMinutes(1);
        f.Read(healthy: true);
        Assert.Equal(Closure.SourceRecovered, f.Current.ClosedBy);
        Assert.False(f.Current.Undelivered);
        Assert.Equal(CollaborationItemStatus.Resolved, Assert.Single(await f.Store.ListAsync()).Status);
        Assert.Empty(await f.Store.GetAttentionQueueAsync());

        f.Now = f.Now.AddMinutes(1);
        f.Read();
        var next = f.Current;
        Assert.NotEqual(original.Key.Generation, next.Key.Generation);
        Assert.Equal(Closure.Open, next.ClosedBy);
        var item = Assert.Single(await f.Store.GetAttentionQueueAsync());
        new ExpiryNoticeDelivery(f.Store, f.Now.AddMinutes(1)).Close(CanaryKey, "late", _ => Input.Recover,
            expected: original.Key);
        Assert.Equal(next, f.Current);
        Assert.Equal(item.Id, Assert.Single(await f.Store.GetAttentionQueueAsync()).Id);
    }

    [Fact]
    public async Task CanaryAcknowledgementSuppressesQuestionsUntilRecovery()
    {
        using var f = new CanaryScenario();
        f.Read();
        var initial = f.Current.Key;
        f.Now = f.Now.AddMinutes(1);
        new ExpiryNoticeDelivery(f.Store, f.Now).Close(CanaryKey, "acknowledged", _ => Input.Acknowledge,
            expected: initial);
        f.Now = f.Now.AddMinutes(1);
        f.Read();
        Assert.Equal(Closure.OwnerAcknowledged, f.Current.ClosedBy);
        Assert.Equal(initial, f.Current.Key);
        Assert.Empty(await f.Store.GetAttentionQueueAsync());
        f.Read(healthy: true);
        f.Now = f.Now.AddMinutes(1);
        f.Read();
        Assert.NotEqual(initial.Generation, f.Current.Key.Generation);
        Assert.Equal(CanaryKey, Assert.Single(await f.Store.GetAttentionQueueAsync()).CorrelationKey);
    }

    private sealed class CanaryScenario : IAcceptanceEngineStateReader, IDisposable
    {
        private readonly string root = SharedTestSupport.CreateTempDirectory();
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        internal List<string> Messages { get; } = [];
        internal CollaborationItemStore Store => CollaborationItemStore.ForDirectory(root);
        internal Notice Current => Assert.IsType<ExpiryNoticeDelivery.Snapshot>(
            new ExpiryNoticeDelivery(Store, Now).Read(CanaryKey)).Notice;

        internal ICollaborationItemStore Proxy()
        {
            var proxy = DispatchProxy.Create<ICollaborationItemStore, StoreProxy>();
            ((StoreProxy)proxy).Store = Store;
            return proxy;
        }

        internal void Read(ICollaborationItemStore? store = null, bool healthy = false)
        {
            var path = OrchestratorWorkspace.ForDirectory(root).RunEventStorePath;
            var events = new PostLandingCanaryEventStore(new SqliteRunEventStore(path), path);
            var circuit = new AcceptanceEngineCircuitBreaker(events, store ?? Store, () => Now,
                stateReader: healthy ? events : this, stateReadTotalBudget: Timeout.InfiniteTimeSpan,
                operatorItemWriteBudget: Timeout.InfiniteTimeSpan) { StateUnavailableAlarm = Messages.Add };
            Assert.Equal(healthy ? AcceptanceEngineHealth.Healthy : AcceptanceEngineHealth.Unavailable, circuit.Read().Health);
        }

        public Task<IReadOnlyList<PostLandingCanaryEvent>> ReadProjectionEventsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<PostLandingCanaryEvent>>(new IOException("unreadable canary state"));

        public void Dispose() => SharedTestSupport.RemoveTempDirectory(root);
    }

    private sealed class Scenario : IDisposable
    {
        private readonly Planner? planner;
        internal string Root { get; }
        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Goal { get; }
        internal HumanInputRequest Request { get; }
        internal string Key { get; }
        internal DateTimeOffset Source { get; }
        internal DateTimeOffset Now { get; set; }
        internal List<string> Messages { get; } = [];
        internal CollaborationItemStore Store => CollaborationItemStore.ForDirectory(Root);
        internal Notice Current => Assert.IsType<ExpiryNoticeDelivery.Snapshot>(
            new ExpiryNoticeDelivery(Store, Now).Read(Key)).Notice;

        internal Scenario(string kind)
        {
            if (kind == "evidence")
            {
                Root = SharedTestSupport.CreateTempDirectory();
                Kernel = new();
                AgentRole[] roles = [AgentRole.Planner, AgentRole.Developer, AgentRole.Tester, AgentRole.Reviewer];
                var goal = Kernel.CreateGoal("Evidence", roles.Select(role => new TaskSpec(TaskId.New(), role.ToString(), role)).ToArray());
                Kernel.ActivateGoal(goal.Id, AgentCatalog.Default().Agents);
                var owner = goal.Tasks.Last();
                Kernel.RecordTaskDispatch(goal.Id, owner.Id, new TaskDispatchRecord("codex-cli", "inspect", Root, DateTimeOffset.UnixEpoch));
                Kernel.ReportWorkerTaskProgress(goal.Id, owner.Id, WorkTaskStatus.Completed, "Done.");
                var task = goal.Tasks.First();
                var wait = Kernel.RequestHumanInputDeduplicated(goal.Id, task.Id, "Provide evidence",
                    kind: HumanWaitKind.ProspectiveAcceptanceEvidence, evidenceOwner: "reviewer",
                    plannerIdentity: new PlannerEvidenceIdentity(goal.Id.Value, task.Id.Value, goal.AuthoritativeBrief.Version, 1, "evidence"),
                    plannerEvidence: new PlannerEvidencePayload(1, "evidence", "post-implementation", "reviewer",
                        "Evidence", "Review", null, null, null)).Request;
                var snapshot = Kernel.ExportSnapshot();
                Kernel.ReplaceWithSnapshot(snapshot with
                {
                    Goals = snapshot.Goals.Select(row => row with { Status = GoalStatus.Verified }).ToArray()
                });
                Goal = Kernel.GetGoal(goal.Id);
                Request = Kernel.GetHumanInputRequest(wait.Id);
                Key = StalledEvidenceWaitAttention.Prefix + goal.Id.Value;
            }
            else
            {
                planner = new Planner(objective: "Implement the current brief.\n\n## Acceptance criteria\n\n1. Allow the existing behavior to change.");
                Root = planner.Root;
                Kernel = planner.Kernel;
                Goal = planner.Goal;
                Request = planner.Request;
                if (kind == "hold") Kernel.SubmitHumanInput(Request.Id, "Apply the proposed criterion.");
                Key = (kind == "hold" ? PlannerBriefAmendmentHoldStalledAttention.Prefix :
                    PlannerBriefAmendmentHoldStalledAttention.OpenPrefix) + Goal.Id.Value;
            }
            Source = Request.AnsweredAt ?? Request.RequestedAt;
            Now = Source.AddHours(2);
        }

        internal ICollaborationItemStore Proxy()
        {
            var proxy = DispatchProxy.Create<ICollaborationItemStore, StoreProxy>();
            ((StoreProxy)proxy).Store = Store;
            return proxy;
        }

        internal void Tick(ICollaborationItemStore? store = null)
        {
            store ??= Store;
            if (planner is null)
                StalledEvidenceWaitAttention.Reconcile(store, Kernel.GetGoal(Goal.Id), Kernel.GetPendingHumanInput(Goal.Id), Now, Messages.Add);
            else
                new PlannerBriefAmendmentHoldStalledAttention(store, () => Kernel, () => Now, Messages.Add).Reconcile(Kernel, Goal.Id);
        }

        public void Dispose()
        {
            if (planner is null) SharedTestSupport.RemoveTempDirectory(Root);
            else planner.Dispose();
        }
    }
}
