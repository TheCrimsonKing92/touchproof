using System.Runtime.ExceptionServices;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Each case owns its SQLite stores and uses synchronous semantic callbacks; no real workers.
[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsOperatorIntentBoundary(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Xunit.Fact]
    public async Task Retry_IsDurableBeforeUnrelatedSweepAndCleanup()
    {
        var root = CreateTempDirectory("mcg-intent-boundary");
        try
        {
            var (kernel, target) = SimpleGoal();
            var task = target.Tasks.Single();
            kernel.ReportTaskProgress(target.Id, task.Id, WorkTaskStatus.Failed, "repair");
            var unrelated = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Unrelated failed goal");
            kernel.ReportTaskProgress(unrelated.Id, unrelated.Tasks.Single().Id, WorkTaskStatus.Failed, "unrelated");
            var cleanup = kernel.CreateGoal("Unrelated cleanup");
            kernel.ReplaceGoalWithSnapshot(kernel.ExportGoalSnapshot(cleanup.Id) with { Status = GoalStatus.Completed });
            var statePath = Path.Combine(root, "state.db");
            StateDbMigrations.EnsureUpToDate(statePath);
            var repository = new SqliteOrchestratorStateRepository(statePath);
            await repository.SaveAsync(kernel);
            var store = Store(root);
            var intent = await store.EnqueueAsync(Retry(target, "first"));
            var events = new List<string>();
            var swept = false;

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store), sweep: current =>
            {
                // Negative control: moving ServiceOperatorIntentBoundary below this sweep must fail
                // here with Pending vs Applied, while setup and all assertions remain unchanged.
                Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
                var durable = repository.LoadGoalsAsync([target.Id]).GetAwaiter().GetResult().GetGoal(target.Id);
                Assert.Equal(WorkTaskStatus.Assigned, durable.Tasks.Single().Status);
                Assert.Single(durable.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == intent.Id));
                Assert.Equal(WorkTaskStatus.Failed, current.GetGoal(unrelated.Id).Tasks.Single().Status);
                Assert.Contains(current.Goals, goal => goal.Id == cleanup.Id);
                Assert.Equal(WorkTaskStatus.Failed, repository.LoadGoalsAsync([unrelated.Id]).GetAwaiter().GetResult().GetGoal(unrelated.Id).Tasks.Single().Status);
                events.Add("sweep");
                Assert.Equal(1, current.EvictTerminalGoalAggregates([cleanup.Id]));
                events.Add("cleanup");
                swept = true;
            }).Run(kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1,
                persistGoalTick: (current, ids) =>
                {
                    repository.SaveGoalSnapshotsAsync(ids.Select(current.ExportGoalSnapshot).ToArray()).GetAwaiter().GetResult();
                    if (!swept) events.Add("persist-target");
                });

            Assert.True(swept);
            Assert.Equal(new[] { "persist-target", "sweep", "cleanup" }, events);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task ClaimedRetry_ConsumesCapturedAnswerAfterSupersede(bool deferPreparation)
    {
        var root = CreateTempDirectory("mcg-intent-retry-answer-boundary");
        try
        {
            var (kernel, goal) = SimpleGoal();
            var task = goal.Tasks.Single();
            kernel.ReportTaskProgress(goal.Id, task.Id, WorkTaskStatus.Failed, "repair");
            var statePath = Path.Combine(root, "state.db");
            StateDbMigrations.EnsureUpToDate(statePath);
            var repository = new SqliteOrchestratorStateRepository(statePath);
            var store = Store(root);
            var workspace = OrchestratorWorkspace.ForDirectory(root);
            var coordinator = new OperatorIntentCoordinator(store,
                decisions: CollaborationItemStore.ForDirectory(workspace.OrchestratorDirectory),
                goalStateVersionResolver: _ => 0);
            var retry = await store.EnqueueAsync(Intent(goal, "retry", OperatorIntentVerbs.Retry, task.Id.Value,
                new RetryOperatorIntentPayload("repair after classification", null, RetryCause: RetryCause.Unknown)));
            var driver = MakeDriver();
            ConductorOperatorIntentBoundary.Result Apply(bool prepared = true, IReadOnlyList<OperatorIntentRecord>? captured = null) =>
                ConductorOperatorIntentBoundary.Apply(kernel, driver, goal.Id.Value,
                    new Dictionary<string, GoalSnapshotCheckpointResult>(), coordinator,
                    (_, _, supersessionOnly) => prepared && !supersessionOnly,
                    _ => new ConductorGoalReloadObservation.NotObserved(), captured);

            Assert.Contains(goal.Id, Apply().ChangedGoalIds);
            Assert.Equal(OperatorIntentStatus.Claimed, (await store.GetAsync(retry.Id))!.Status);
            var request = Assert.Single(kernel.GetPendingBlockingHumanInput(goal.Id));
            var supersede = await store.EnqueueAsync(Intent(goal, "supersede", OperatorIntentVerbs.CriterionEvidenceSupersede,
                null, new CriterionEvidenceSupersedeOperatorIntentPayload("duty", "overtaken"))
                with { CreatedAt = retry.CreatedAt.AddSeconds(1) });
            var answer = await store.EnqueueAsync(Intent(goal, "answer", OperatorIntentVerbs.Answer, request.TaskId?.Value,
                new AnswerOperatorIntentPayload(OperatorAnswerTargetKind.HumanInput, request.Id.Value, goal.Id.Value,
                    nameof(RetryCause.NewSourceFinding), OperatorActorKind.Human))
                with { CreatedAt = retry.CreatedAt.AddSeconds(2) });

            var tick = Apply(prepared: !deferPreparation);
            if (deferPreparation)
            {
                Assert.Empty(tick.ChangedGoalIds);
                tick = Apply(captured: tick.DeferredIntents);
            }
            Assert.Contains(goal.Id, tick.ChangedGoalIds);
            Assert.Equal(nameof(RetryCause.NewSourceFinding), request.Answer);
            await repository.SaveAsync(kernel);
            coordinator.CompletePersisted([goal.Id]);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(answer.Id))!.Status);
            Assert.Equal(OperatorIntentStatus.Claimed, (await store.GetAsync(retry.Id))!.Status);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(supersede.Id))!.Status);

            Assert.Contains(goal.Id, Apply().ChangedGoalIds);
            await repository.SaveAsync(kernel);
            coordinator.CompletePersisted([goal.Id]);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(retry.Id))!.Status);
            Assert.Equal(RetryCause.NewSourceFinding, task.PendingRetryCause);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(supersede.Id))!.Status);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public void NoIntent_StillRunsOrdinaryMaintenance()
    {
        var root = CreateTempDirectory("mcg-intent-no-intent");
        try
        {
            var (kernel, _) = SimpleGoal();
            var sweeps = 0;
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(Store(root)),
                sweep: _ => sweeps++).Run(kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative,
                NoStopPath(), maxIterations: 1);
            Assert.Equal(1, sweeps);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task LaterArrival_WaitsForNextBoundaryWhileMaintenanceRuns(bool duringSweep)
    {
        var root = CreateTempDirectory("mcg-intent-fairness");
        try
        {
            var (kernel, firstGoal) = SimpleGoal();
            var other = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later target");
            foreach (var goal in new[] { firstGoal, other })
                kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("mapping", ["criterion"],
                    VerificationClass.TestVerifiable, [], []));
            var store = Store(root);
            var first = await store.EnqueueAsync(Mapping(firstGoal, "first"));
            var lateSame = Mapping(firstGoal, "late-same");
            var lateOther = Mapping(other, "late-other");
            var injected = false;
            var sweeps = 0;
            Exception? sweepFailure = null;
            void Inject()
            {
                if (injected) return;
                injected = true;
                store.EnqueueAsync(lateSame).GetAwaiter().GetResult();
                store.EnqueueAsync(lateOther).GetAwaiter().GetResult();
            }

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) => { if (!duringSweep) Inject(); return true; },
                sweep: _ =>
                {
                    try
                    {
                        sweeps++;
                        Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(first.Id).GetAwaiter().GetResult()!.Status);
                        if (duringSweep) Inject();
                        var expected = sweeps == 1 ? OperatorIntentStatus.Pending : OperatorIntentStatus.Applied;
                        Assert.Equal(expected, store.GetAsync(lateSame.Id).GetAwaiter().GetResult()!.Status);
                        Assert.Equal(expected, store.GetAsync(lateOther.Id).GetAwaiter().GetResult()!.Status);
                    }
                    catch (Exception ex) { sweepFailure ??= ex; throw; }
                }).Run(kernel, MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                    getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers),
                ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 2,
                persistGoalTick: (_, _) => { }, watchInterval: TimeSpan.FromMinutes(1),
                sleepFunc: _ => false);

            // RunJanitorialPhase contains callback exceptions; preserve the original assertion.
            if (sweepFailure is not null) ExceptionDispatchInfo.Capture(sweepFailure).Throw();
            Assert.True(injected);
            Assert.Equal(2, sweeps);
            Assert.Single(firstGoal.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == lateSame.Id));
            Assert.Single(other.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == lateOther.Id));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public async Task DeferredTarget_RetriesCapturedIntentAfterOrdinaryMaintenance()
    {
        var root = CreateTempDirectory("mcg-intent-deferred");
        try
        {
            var (kernel, goal) = SimpleGoal();
            kernel.ReportTaskProgress(goal.Id, goal.Tasks.Single().Id, WorkTaskStatus.Failed, "repair");
            var store = Store(root);
            var intent = await store.EnqueueAsync(Retry(goal, "deferred"));
            var prepared = false;
            var swept = false;
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) => { prepared = true; return false; },
                goalReloadObservation: _ => new ConductorGoalReloadObservation.NotObserved(),
                sweep: _ =>
                {
                    Assert.True(prepared);
                    Assert.Equal(OperatorIntentStatus.Pending, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
                    Assert.Equal(WorkTaskStatus.Failed, goal.Tasks.Single().Status);
                    swept = true;
                }).Run(kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1);
            Assert.True(swept);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(intent.Id))!.Status);
            Assert.Single(goal.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == intent.Id));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public async Task DeferredVerifiedTarget_AppliesOnlyCapturedEvidenceAfterMaintenance()
    {
        var root = CreateTempDirectory("mcg-intent-deferred-evidence");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Landed goal awaiting criterion evidence");
            kernel.SetGoalRefinedSpec(goal.Id, new RefinedSpec("mapping", ["criterion"],
                VerificationClass.TestVerifiable, [], []));
            kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                "conductor", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: "candidate");
            Assert.Equal(GoalStatus.Verified, goal.Status);
            var statePath = Path.Combine(root, "state.db");
            StateDbMigrations.EnsureUpToDate(statePath);
            var repository = new SqliteOrchestratorStateRepository(statePath);
            await repository.SaveAsync(kernel);
            var store = Store(root);
            var captured = await store.EnqueueAsync(Mapping(goal, "captured-evidence"));
            var late = Mapping(goal, "late-evidence");
            var events = new List<string>();
            Exception? sweepFailure = null;

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) =>
                {
                    events.Add("prepare");
                    // Landing/evidence preparation keeps deferring this Verified aggregate,
                    // even after the sweep preserves it for its remaining evidence obligation.
                    return false;
                },
                goalReloadObservation: _ => new ConductorGoalReloadObservation.NotObserved(),
                sweep: _ =>
                {
                    try
                    {
                        Assert.Equal(OperatorIntentStatus.Pending, store.GetAsync(captured.Id).GetAwaiter().GetResult()!.Status);
                        Assert.Equal(GoalStatus.Verified, goal.Status);
                        Assert.Contains(goal.OutstandingCriterionEvidenceObligations,
                            item => item.Owner == CriterionEvidenceOwner.Acceptance);
                        events.Add("maintenance");
                        store.EnqueueAsync(late).GetAwaiter().GetResult();
                    }
                    catch (Exception ex) { sweepFailure = ex; throw; }
                }).Run(kernel, MakeDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1,
                persistGoalTick: (current, ids) =>
                {
                    repository.SaveGoalSnapshotsAsync(ids.Select(current.ExportGoalSnapshot).ToArray()).GetAwaiter().GetResult();
                    events.Add("persist");
                });

            if (sweepFailure is not null) ExceptionDispatchInfo.Capture(sweepFailure).Throw();
            Assert.Equal(new[] { "prepare", "maintenance" }, events.Take(2));
            Assert.Equal(1, events.Count(item => item == "prepare"));
            Assert.Contains("persist", events);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(captured.Id))!.Status);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(late.Id))!.Status);
            var durable = (await repository.LoadGoalsAsync([goal.Id])).GetGoal(goal.Id);
            Assert.Equal(GoalStatus.Verified, durable.Status);
            Assert.Single(durable.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == captured.Id));
            Assert.DoesNotContain(durable.Timeline, item => item.OperatorIntentApplied?.IntentId == late.Id);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task WakeArrival_IsAppliedBeforeWakeMaintenance()
    {
        var root = CreateTempDirectory("mcg-intent-wake-boundary");
        try
        {
            var (kernel, goal) = SimpleGoal();
            var store = Store(root);
            var intent = Retry(goal, "wake");
            var enqueued = false;
            var sweepsAfterWake = 0;
            using var wake = new TestWakeSignal(() =>
            {
                store.EnqueueAsync(intent).GetAwaiter().GetResult();
                enqueued = true;
            });
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                sweep: _ =>
                {
                    if (!enqueued) return;
                    Assert.Equal(OperatorIntentStatus.Applied, store.GetAsync(intent.Id).GetAwaiter().GetResult()!.Status);
                    sweepsAfterWake++;
                }).Run(kernel, MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                    getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers),
                ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 2,
                persistGoalTick: (_, _) => { }, watchInterval: TimeSpan.FromMinutes(1), wakeSignal: wake);
            Assert.True(enqueued);
            Assert.Equal(1, wake.SignaledWaits);
            Assert.Equal(2, sweepsAfterWake);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task CheckpointHold_PreservesClaimedEffectUntilRecoveryBeforeMaintenance()
    {
        var root = CreateTempDirectory("mcg-intent-held-boundary");
        try
        {
            var (kernel, goal) = SimpleGoal();
            var store = Store(root);
            var intent = await store.EnqueueAsync(Retry(goal, "held"));
            var sweeps = 0;
            var preparations = 0;
            var completedTicks = 0;
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) => { preparations++; return true; },
                measuredSweepWithCheckpointHolds: (_, held, _) =>
                {
                    var row = store.GetAsync(intent.Id).GetAwaiter().GetResult()!;
                    Assert.Equal(sweeps == 0 ? OperatorIntentStatus.Claimed : OperatorIntentStatus.Applied, row.Status);
                    Assert.Equal(sweeps == 0, held.Contains(goal.Id.Value));
                    // An operator retry uses authoritative feedback, not the automatic acceptance budget.
                    Assert.Equal(0, goal.AutomaticAcceptanceRetryCount);
                    Assert.Equal(WorkTaskStatus.Assigned, goal.Tasks.Single().Status);
                    Assert.Single(goal.Timeline.Where(item => item.Kind == ProgressKind.TaskRetried));
                    Assert.Single(goal.Timeline.Where(item => item.OperatorIntentApplied?.IntentId == intent.Id));
                    sweeps++;
                    return null;
                }).Run(kernel, MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                    getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers),
                ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 2,
                onTick: _ => completedTicks++,
                checkpointGoalTick: (_, ids) => ids.Select(id => new GoalSnapshotCheckpointResult(id.Value,
                    completedTicks == 0 ? GoalSnapshotCheckpointDisposition.Held : GoalSnapshotCheckpointDisposition.Durable,
                    null, "state", Path.Combine(root, "state.db"), "test-checkpoint")).ToArray());
            Assert.Equal(2, sweeps);
            Assert.Equal(1, preparations);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task WakeAndStop_ReconcilesWithoutClaimingLaterIntent()
    {
        var root = CreateTempDirectory("mcg-intent-wake-stop");
        try
        {
            var (kernel, goal) = SimpleGoal();
            var store = Store(root);
            var intent = Retry(goal, "wake-stop");
            var stop = Path.Combine(root, "stop");
            var sweeps = 0;
            var preparations = 0;
            var recoveries = 0;
            using var wake = new TestWakeSignal(() =>
            {
                store.EnqueueAsync(intent).GetAwaiter().GetResult();
                File.WriteAllText(stop, "stop");
            });

            var result = new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) => { preparations++; return true; },
                sweep: _ => sweeps++, recoverInterruptedDispatches: _ => recoveries++)
                .Run(kernel, MakeDriver(getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                        getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers),
                    ConductorAutonomyPolicy.Conservative, stop, maxIterations: 2,
                    persistGoalTick: (_, _) => { }, watchInterval: TimeSpan.FromMinutes(1), wakeSignal: wake);

            Assert.True(result.StopRequested);
            Assert.Equal(1, wake.SignaledWaits);
            Assert.Equal(2, sweeps);
            Assert.Equal(2, recoveries);
            Assert.Equal(0, preparations);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(intent.Id))!.Status);
            Assert.DoesNotContain(goal.Timeline, item => item.OperatorIntentApplied?.IntentId == intent.Id);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public async Task StopBeforeBoundary_DoesNotPrepareClaimOrMaintain()
    {
        var root = CreateTempDirectory("mcg-intent-stop");
        try
        {
            var (kernel, goal) = SimpleGoal();
            var store = Store(root);
            var intent = await store.EnqueueAsync(Retry(goal, "stopped"));
            var stop = Path.Combine(root, "stop");
            File.WriteAllText(stop, "stop");
            var calls = new List<string>();
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, _, _) => { calls.Add("prepare"); return true; },
                sweep: _ => calls.Add("sweep")).Run(kernel, MakeDriver(),
                ConductorAutonomyPolicy.Conservative, stop, maxIterations: 1);
            Assert.Empty(calls);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(intent.Id))!.Status);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public void MidWalkIntent_IsAppliedBeforeLaterGoalVisit()
    {
        var root = CreateTempDirectory("mcg-intent-walk-later");
        try
        {
            var (kernel, first) = SimpleGoal();
            var later = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk target");
            kernel.ReportTaskProgress(later.Id, later.Tasks.Single().Id, WorkTaskStatus.Failed, "repair");
            var saved = kernel.ExportGoalSnapshot(later.Id);
            var store = Store(root);
            var intent = Retry(later, "walk-later");
            var visits = new List<GoalId>();
            Goal? observedGoal = null;
            WorkTaskStatus? observedTaskStatus = null;
            OperatorIntentStatus? observedIntentStatus = null;
            var observedApplications = 0;

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (current, _, _) =>
                {
                    current.ReplaceGoalWithSnapshot(saved);
                    return true;
                },
                refreshGoalDispatchesBeforeAdvance: (current, goal) =>
                {
                    visits.Add(goal.Id);
                    if (goal.Id == first.Id)
                        store.EnqueueAsync(intent).GetAwaiter().GetResult();
                    if (goal.Id == later.Id)
                    {
                        observedGoal = goal;
                        observedTaskStatus = goal.Tasks.Single().Status;
                        observedIntentStatus = store.GetAsync(intent.Id).GetAwaiter().GetResult()?.Status;
                        observedApplications = goal.Timeline.Count(item => item.OperatorIntentApplied?.IntentId == intent.Id);
                    }
                    return null;
                }).Run(kernel, WalkBoundaryDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(),
                    maxIterations: 1, persistGoalTick: (_, _) => { });

            Assert.Equal(new[] { first.Id, later.Id }, visits);
            Assert.Equal(OperatorIntentStatus.Applied, observedIntentStatus);
            Assert.Equal(WorkTaskStatus.Assigned, observedTaskStatus);
            Assert.Same(kernel.GetGoal(later.Id), observedGoal);
            Assert.NotSame(later, observedGoal);
            Assert.Equal(1, observedApplications);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task MidWalkIntent_LeavesParallelLandingTargetForNextTick()
    {
        var root = CreateTempDirectory("mcg-intent-walk-landing");
        try
        {
            var (kernel, first) = SimpleGoal();
            var landing = CreateVerifiedSimpleGoal(kernel, "Update src/Mcg.AgentOrchestrator.App/LandingIntent.cs");
            var later = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk target");
            kernel.SetGoalPriority(first.Id, GoalPriority.High, "test", "Visit the submitting goal first");
            foreach (var target in new[] { landing, later })
                kernel.SetGoalRefinedSpec(target.Id, new RefinedSpec("mapping", ["criterion"],
                    VerificationClass.TestVerifiable, [], []));
            var store = Store(root);
            var landingIntent = Mapping(landing, "walk-landing");
            var laterIntent = Mapping(later, "walk-unrelated");
            var invalidSlots = new List<GoalId>();
            var ticks = new List<BatchTickSummary>();
            OperatorIntentStatus? landingAtFirstTickEnd = null;
            OperatorIntentStatus? landingAtSecondSweep = null;
            OperatorIntentStatus? laterAtVisit = null;

            var driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers,
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                getAcceptanceSlotCount: goal =>
                {
                    invalidSlots.Add(goal.Id);
                    return 0;
                });
            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                sweep: _ =>
                {
                    if (ticks.Count == 1)
                        landingAtSecondSweep = store.GetAsync(landingIntent.Id).GetAwaiter().GetResult()?.Status;
                },
                refreshGoalDispatchesBeforeAdvance: (_, goal) =>
                {
                    if (ticks.Count == 0 && goal.Id == first.Id)
                    {
                        Assert.Equal(landing.Id, Assert.Single(invalidSlots));
                        store.EnqueueAsync(landingIntent).GetAwaiter().GetResult();
                        store.EnqueueAsync(laterIntent).GetAwaiter().GetResult();
                    }
                    if (ticks.Count == 0 && goal.Id == later.Id)
                        laterAtVisit = store.GetAsync(laterIntent.Id).GetAwaiter().GetResult()?.Status;
                    return null;
                }).Run(kernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 2,
                    onTick: tick =>
                    {
                        ticks.Add(tick);
                        if (tick.Tick == 1)
                            landingAtFirstTickEnd = store.GetAsync(landingIntent.Id).GetAwaiter().GetResult()?.Status;
                    },
                    persistGoalTick: (_, _) => { });

            Assert.Equal(2, ticks.Count);
            Assert.Contains(ticks[0].ProgressLines!, line => line.Contains(
                $"reason=parallel-acceptance-slot-settings goal={landing.Id.Value[..8]}", StringComparison.Ordinal));
            Assert.Equal(1, ticks[0].Escalated);
            Assert.Equal(OperatorIntentStatus.Applied, laterAtVisit);
            Assert.Equal(OperatorIntentStatus.Pending, landingAtFirstTickEnd);
            Assert.Equal(OperatorIntentStatus.Applied, landingAtSecondSweep);
            Assert.Single(kernel.GetGoal(landing.Id).Timeline, item => item.OperatorIntentApplied?.IntentId == landingIntent.Id);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public async Task MidWalkIntent_RevisitsEarlierGoalOnceAfterOriginalWalk()
    {
        var root = CreateTempDirectory("mcg-intent-walk-revisit");
        try
        {
            var (kernel, first) = SimpleGoal();
            var later = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk goal");
            kernel.SetGoalRefinedSpec(first.Id, new RefinedSpec("mapping", ["criterion"],
                VerificationClass.TestVerifiable, [], []));
            var store = Store(root);
            var intent = Mapping(first, "walk-revisit");
            var visits = new List<GoalId>();
            OperatorIntentStatus? statusDuringLaterVisit = null;

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                refreshGoalDispatchesBeforeAdvance: (_, goal) =>
                {
                    visits.Add(goal.Id);
                    if (visits.Count == 1 && goal.Id == first.Id)
                        store.EnqueueAsync(intent).GetAwaiter().GetResult();
                    if (goal.Id == later.Id)
                        statusDuringLaterVisit = store.GetAsync(intent.Id).GetAwaiter().GetResult()?.Status;
                    return null;
                }).Run(kernel, WalkBoundaryDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(),
                    maxIterations: 1, persistGoalTick: (_, _) => { });

            Assert.Equal(new[] { first.Id, later.Id, first.Id }, visits);
            Assert.Equal(OperatorIntentStatus.Applied, statusDuringLaterVisit);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(intent.Id))!.Status);
            Assert.Single(kernel.GetGoal(first.Id).Timeline.Where(item => item.OperatorIntentApplied?.IntentId == intent.Id));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public async Task MidWalkIntent_ForCheckpointHeldGoalStaysPending()
    {
        var root = CreateTempDirectory("mcg-intent-walk-held");
        try
        {
            var (kernel, first) = SimpleGoal();
            GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk goal");
            var held = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Checkpoint-held goal");
            kernel.SetGoalRefinedSpec(held.Id, new RefinedSpec("mapping", ["criterion"],
                VerificationClass.TestVerifiable, [], []));
            var store = Store(root);
            var intent = Mapping(held, "walk-held");
            var completedTicks = 0;
            var heldAtSecondSweep = false;
            var secondTickVisits = new List<GoalId>();

            var output = AsyncLocalConsoleRouter.Capture(() =>
                new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                    measuredSweepWithCheckpointHolds: (current, heldIds, _) =>
                    {
                        if (completedTicks == 1)
                        {
                            heldAtSecondSweep = heldIds.Contains(held.Id.Value);
                            current.SetGoalPriority(first.Id, GoalPriority.High, "test", "Visit the submitting goal first");
                        }
                        return null;
                    },
                    refreshGoalDispatchesBeforeAdvance: (current, goal) =>
                    {
                        if (completedTicks == 0 && goal.Id == held.Id)
                            current.SetGoalPriority(held.Id, GoalPriority.High, "test", "Create a checkpoint change");
                        if (completedTicks == 1)
                        {
                            secondTickVisits.Add(goal.Id);
                            if (goal.Id == first.Id)
                                store.EnqueueAsync(intent).GetAwaiter().GetResult();
                        }
                        return null;
                    }).Run(kernel, WalkBoundaryDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(),
                        maxIterations: 2, onTick: _ => completedTicks++,
                        checkpointGoalTick: (_, ids) => ids.Select(id => new GoalSnapshotCheckpointResult(id.Value,
                            id == held.Id ? GoalSnapshotCheckpointDisposition.Held : GoalSnapshotCheckpointDisposition.Durable,
                            null, "state", Path.Combine(root, "state.db"), "test-checkpoint")).ToArray()));

            Assert.Equal(2, completedTicks);
            Assert.True(heldAtSecondSweep);
            Assert.Contains(first.Id, secondTickVisits);
            Assert.DoesNotContain(held.Id, secondTickVisits);
            Assert.Equal(OperatorIntentStatus.Pending, (await store.GetAsync(intent.Id))!.Status);
            Assert.DoesNotContain(held.Timeline, item => item.OperatorIntentApplied?.IntentId == intent.Id);
            var deferral = $"OPERATOR_INTENT goal={held.Id.Value[..8]} result=deferred reason=checkpoint-held ";
            Assert.Single(output.Split('\n'), line => line.StartsWith(deferral, StringComparison.Ordinal));
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false)]
    [Xunit.InlineData(true)]
    public async Task MidWalkIntent_CheckpointsVisitChangesBeforeReload(bool holdCheckpoint)
    {
        var root = CreateTempDirectory("mcg-intent-walk-reload");
        try
        {
            var (kernel, first) = SimpleGoal();
            GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk goal");
            kernel.SetGoalRefinedSpec(first.Id, new RefinedSpec("mapping", ["criterion"],
                VerificationClass.TestVerifiable, [], []));
            var saved = kernel.ExportGoalSnapshot(first.Id);
            var store = Store(root);
            var intent = Mapping(first, "walk-reload");
            var preparations = 0;
            var submitted = false;

            var output = AsyncLocalConsoleRouter.Capture(() =>
                new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                    prepareOperatorIntentTarget: (current, _, _) =>
                    {
                        preparations++;
                        current.ReplaceGoalWithSnapshot(saved);
                        return true;
                    },
                    refreshGoalDispatchesBeforeAdvance: (current, goal) =>
                    {
                        if (goal.Id == first.Id && !submitted)
                        {
                            current.SetGoalPriority(first.Id, GoalPriority.High, "test", "Change made during the visit");
                            store.EnqueueAsync(intent).GetAwaiter().GetResult();
                            submitted = true;
                        }
                        return null;
                    }).Run(kernel, WalkBoundaryDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(),
                        maxIterations: 1,
                        checkpointGoalTick: (current, ids) => ids.Select(id =>
                        {
                            var held = id == first.Id && holdCheckpoint;
                            if (id == first.Id && !held)
                                saved = current.ExportGoalSnapshot(id);
                            return new GoalSnapshotCheckpointResult(id.Value,
                                held ? GoalSnapshotCheckpointDisposition.Held : GoalSnapshotCheckpointDisposition.Durable,
                                null, "state", Path.Combine(root, "state.db"), "test-checkpoint");
                        }).ToArray()));

            Assert.True(submitted);
            Assert.Equal(holdCheckpoint ? 0 : 1, preparations);
            Assert.Equal(GoalPriority.High, kernel.GetGoal(first.Id).Priority);
            Assert.Equal(holdCheckpoint ? OperatorIntentStatus.Pending : OperatorIntentStatus.Applied,
                (await store.GetAsync(intent.Id))!.Status);
            if (holdCheckpoint)
            {
                var deferral = $"OPERATOR_INTENT goal={first.Id.Value[..8]} result=deferred reason=checkpoint-held ";
                Assert.Single(output.Split('\n'), line => line.StartsWith(deferral, StringComparison.Ordinal));
            }
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public async Task MidWalkIntent_EarlyCheckpointCanEvictADurablySavedGoal()
    {
        var root = CreateTempDirectory("mcg-intent-walk-eviction");
        try
        {
            var (kernel, first) = SimpleGoal();
            var later = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk target");
            kernel.SetGoalRefinedSpec(later.Id, new RefinedSpec("mapping", ["criterion"],
                VerificationClass.TestVerifiable, [], []));
            var store = Store(root);
            var intent = Mapping(later, "walk-eviction");
            var firstEvictedDuringLaterVisit = false;

            new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store),
                prepareOperatorIntentTarget: (_, id, _) => id == later.Id,
                refreshGoalDispatchesBeforeAdvance: (current, goal) =>
                {
                    if (goal.Id == first.Id)
                    {
                        current.SetGoalPriority(first.Id, GoalPriority.High, "test", "Change made during the visit");
                        store.EnqueueAsync(intent).GetAwaiter().GetResult();
                    }
                    if (goal.Id == later.Id)
                        firstEvictedDuringLaterVisit = current.Goals.All(candidate => candidate.Id != first.Id);
                    return null;
                }).Run(kernel, WalkBoundaryDriver(), ConductorAutonomyPolicy.Conservative, NoStopPath(),
                    maxIterations: 1,
                    checkpointGoalTick: (current, ids) =>
                    {
                        var outcomes = ids.Where(id => current.Goals.Any(goal => goal.Id == id))
                            .Select(id => new GoalSnapshotCheckpointResult(id.Value,
                                GoalSnapshotCheckpointDisposition.Durable, null, "state",
                                Path.Combine(root, "state.db"), "test-checkpoint")).ToArray();
                        if (outcomes.Any(result => result.GoalId == first.Id.Value))
                        {
                            current.ReplaceGoalWithSnapshot(current.ExportGoalSnapshot(first.Id) with { Status = GoalStatus.Completed });
                            current.EvictTerminalGoalAggregates([first.Id]);
                        }
                        return outcomes;
                    });

            Assert.True(firstEvictedDuringLaterVisit);
            Assert.Equal(OperatorIntentStatus.Applied, (await store.GetAsync(intent.Id))!.Status);
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact]
    public void NoMidWalkArrivals_MeasuresCheckpointForEachVisit()
    {
        var root = CreateTempDirectory("mcg-intent-walk-empty");
        try
        {
            var (kernel, _) = SimpleGoal();
            GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Later walk goal");
            var loop = new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(Store(root)));
            var tick = ConductorBatchLoopTestsStepLedger.OneTick(loop, kernel, WalkBoundaryDriver());
            var walk = ConductorBatchLoopTestsStepLedger.Phase(tick, "per-goal-walk");

            Assert.Matches(@"(?:=|,)walk-intent-checkpoint:\d+:\d+:2(?:,| )", walk);
            Assert.DoesNotContain("operator-intent-list:", walk, StringComparison.Ordinal);
            Assert.DoesNotContain(tick.ProgressLines!, line => line.StartsWith("OPERATOR_INTENT ", StringComparison.Ordinal));
        }
        finally { TryDeleteDirectory(root); }
    }

    private static ConductorDriver WalkBoundaryDriver() => MakeDriver(
        getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
        getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers);

    private static SqliteOperatorIntentStore Store(string root) =>
        new(Path.Combine(root, "intents.db"), Path.Combine(root, "logs"));

    private static OperatorIntentRecord Retry(Goal goal, string id) =>
        Intent(goal, id, OperatorIntentVerbs.Retry, goal.Tasks.Single().Id.Value,
            new RetryOperatorIntentPayload("operator repair", null, RetryCause: RetryCause.ContractClarification));

    private static OperatorIntentRecord Mapping(Goal goal, string id) =>
        Intent(goal, id, OperatorIntentVerbs.CriterionEvidenceMap, null,
            new CriterionEvidenceMappingOperatorIntentPayload(0, 1, CriterionEvidenceOwner.Operator,
                "operator:replay", id, "candidate"));

    private static OperatorIntentRecord Intent(Goal goal, string id, string verb, string? taskId, object payload) =>
        new(id, id, verb, goal.Id.Value, taskId,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            [], "operator", "test", "local-process", new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero));
}
