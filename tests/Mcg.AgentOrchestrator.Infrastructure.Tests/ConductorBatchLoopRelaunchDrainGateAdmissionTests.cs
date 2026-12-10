using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopRelaunchDrainGateAdmissionTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void RunningWorker_FreeGateSlot_AdmitsGateWithoutDispatchAndRebuildWaitsForGate()
    {
        var result = RunScenario(Scenario.BelowCap);

        Assert.Equal(1, result.HeldAtFirstCompletion);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.Attempt?.Outcome);
        Assert.True(result.ReleasedAfterWorkerCompletion);
        Assert.True(result.GateReleasedAtHandoff);
        Assert.Equal(1, result.Handoffs);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Contains("active=1 admitting=false liveGates=1 admittedGates=1", result.Output, StringComparison.Ordinal);
        Assert.Contains("active=0 admitting=false liveGates=1 admittedGates=1", result.Output, StringComparison.Ordinal);
        var waitingForGate = result.Output.IndexOf("active=0 admitting=false liveGates=1 admittedGates=1", StringComparison.Ordinal);
        Assert.True(result.Output.IndexOf("LOOP_RELAUNCH_REBUILD", StringComparison.Ordinal) > waitingForGate);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void CapReached_AdmitsNoGate()
    {
        var result = RunScenario(Scenario.AtCap);

        AssertNoAdmission(result);
        Assert.Contains("LOOP_RELAUNCH_DETACH", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void StoreUpgradePending_AdmitsNoGate()
    {
        var result = RunScenario(Scenario.StoreUpgrade);

        AssertNoAdmission(result);
        Assert.Contains("state=UpgradePending", result.Output, StringComparison.Ordinal);
        Assert.Contains("state=Draining from=UpgradePending", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void DispatchHandlingChanged_KeepsHoldReasonAndDispatchesNoWorker()
    {
        var result = RunScenario(Scenario.DispatchHandlingChanged);

        AssertNoAdmission(result);
        Assert.Contains("active=1 admitting=false reason=dispatch-handling-changed liveGates=0 admittedGates=0",
            result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void WorkerExitArtifactBeforeKernelRefresh_AdmitsNoGate()
    {
        AssertNoAdmission(RunScenario(Scenario.WorkerExitArtifact));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void GateFinishesWhileWorkerRuns_LeavesTerminalOutcomesForNormalWalk()
    {
        var result = RunScenario(Scenario.GateFinishesFirst);

        Assert.Equal(1, result.HeldAtFirstCompletion);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.Attempt?.Outcome);
        Assert.Null(result.Attempt!.ReconciledAt);
        Assert.NotNull(result.ReceiptAwaitingReconciliation);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.ReceiptAwaitingReconciliation.Outcome);
        Assert.Null(result.ReceiptAwaitingReconciliation.ReconciledAt);
        Assert.Equal(0, result.CandidateLandings);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Equal(1, result.Handoffs);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true, 0, false, false, 119, true)]
    [Xunit.InlineData(true, 0, false, false, 120, false)]
    [Xunit.InlineData(true, 0, false, false, 121, false)]
    [Xunit.InlineData(false, 0, false, false, 119, false)]
    [Xunit.InlineData(true, 1, false, false, 119, false)]
    [Xunit.InlineData(true, 0, true, false, 119, false)]
    [Xunit.InlineData(true, 0, false, true, 119, false)]
    public void Decide_AllowsOnlyWorkersOnlyHoldBelowCap(
        bool workers, int liveGates, bool upgrade, bool detached, int elapsedSeconds, bool expected) =>
        Assert.Equal(expected, ConductorRelaunchDrainGateAdmission.Decide(
            workers, liveGates, upgrade, detached, TimeSpan.FromSeconds(elapsedSeconds), TimeSpan.FromMinutes(2)));

    private static void AssertNoAdmission(ScenarioResult result)
    {
        Assert.Equal(1, result.Handoffs);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Null(result.Attempt);
        Assert.Contains("liveGates=0 admittedGates=0", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("admittedGates=1", result.Output, StringComparison.Ordinal);
    }

    private static ScenarioResult RunScenario(Scenario scenario)
    {
        var root = CreateTempDirectory("relaunch-drain-gate-admission");
        var completion = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        try
        {
            using var liveGateProbe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
            var now = DateTimeOffset.UnixEpoch;
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Land a conductor change");
            var worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Running worker");
            var task = worker.Tasks.Single();
            const string command = "worker Developer";
            var workerExitPath = Path.Combine(root, "exit");
            kernel.RecordTaskDispatch(worker.Id, task.Id,
                new TaskDispatchRecord("test-worker", command, root, now, BaseCommit: "abc123"));
            kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(
                111, command, root, Path.Combine(root, "out"), Path.Combine(root, "err"),
                workerExitPath, now, null, null, OwnedProcessIds: [111], ProcessIdentityStartedAt: now));

            const string main = "cccccccccccccccccccccccccccccccccccccccc";
            static string Branch(GoalId id) => id.Value.PadRight(40, 'a');
            IReadOnlyList<string> Paths(GoalId id) => id != landing.Id
                ? ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/DrainCandidate.cs"]
                : scenario == Scenario.DispatchHandlingChanged
                    ? ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs",
                       "src/Mcg.AgentOrchestrator.Execution/Workers/WorkerResultParser.cs"]
                    : ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"];

            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 2, AcceptanceCohortGatherWindowSeconds = 0 };
            var attemptRoot = Path.Combine(root, "attempts");
            var inline = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                executionDirectory: root, utcNow: () => now, runInline: true, tryRunPreSlot: PassingRun);
            var seed = inline.Evaluate(
                ConductorParallelAcceptanceCandidate.Create(landing, 0, Paths(landing.Id), Branch(landing.Id), main),
                policy, PassingRun).Attempt;
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, seed.Outcome);
            var exited = new HashSet<string>(StringComparer.Ordinal);
            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                executionDirectory: root, utcNow: () => now, isProcessAlive: pid => pid == Environment.ProcessId,
                classifyHolder: attempt => exited.Contains(attempt.AttemptId)
                    ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch,
                resultPublishedForTests: attempt => exited.Add(attempt.AttemptId),
                tryRunPreSlot: PassingRun, attemptCompletionGateForTests: completion);

            Goal? gate = null;
            ConductorParallelAcceptanceAttempt? receiptAwaitingReconciliation = null;
            var landed = false;
            var polls = 0;
            var handoffs = 0;
            var workerStarts = 0;
            var candidateLandings = 0;
            var heldAtFirstCompletion = 0;
            var gateWasReady = false;
            var released = false;
            var releasedAtHandoff = false;
            var stopPath = Path.Combine(root, "stop");
            var eventPath = Path.Combine(root, "events.log");
            var driver = MakeDriver(
                getFacts: goal => goal.Id == landing.Id && landed
                    ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                    : new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: _ =>
                {
                    if (polls > 0) workerStarts++;
                    return DispatchStartOutcome.Started();
                },
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                land: goal =>
                {
                    if (goal.Id == landing.Id)
                    {
                        landed = true;
                        if (scenario == Scenario.StoreUpgrade)
                            gate = CreateVerifiedSimpleGoal(kernel, "Ready acceptance at upgrade scheduling");
                    }
                    else
                    {
                        candidateLandings++;
                    }
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                        new LandingDecision.Promote(), "integration", true, "Landed");
                },
                classifyRisk: _ => ChangeRiskTier.DocsOnly,
                getLandingFileScopes: goal => Paths(goal.Id),
                isVerificationGateSatisfied: goal => kernel.BuildVerificationGate(goal.Id).IsSatisfied,
                parallelAcceptanceAttemptCoordinator: attempts,
                resolveAcceptanceHeads: goal => (Branch(goal.Id), main),
                gateReadyCandidateProjector: new GateReadyCandidateProjector(
                    id => new GateReadyCandidateRevisionPair(Branch(id), main),
                    id => new GateReadyLandingScopeObservation(true, Paths(id)),
                    (_, _, _) => new GateReadyMergeTreeObservation(true)),
                utcNow: () => now, executionDirectory: root, mergeTrainsEnabled: false);

            var output = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                utcNow: () => now, readRelaunchDrainCap: () => "2",
                sweep: _ =>
                {
                    if (scenario == Scenario.WorkerExitArtifact && File.Exists(workerExitPath) &&
                        kernel.GetTask(worker.Id, task.Id).LastProcess is { IsRunning: true })
                        CompleteDispatchedTask(kernel, worker, task, now, "def456");
                },
                readPendingSchemaStepKinds: _ => scenario == Scenario.StoreUpgrade ? [StateSchemaCompatibilityKind.Breaking] : [],
                countLiveGroupedGates: () => 0,
                conductEventLogWriter: new ConductEventLogWriter(eventPath, utcNow: () => now),
                detachGoalRunningDispatches: (_, goal) =>
                {
                    if (goal.Id != worker.Id) return;
                    var process = kernel.GetTask(worker.Id, task.Id).LastProcess!;
                    kernel.RecordTaskProcessGracefullyDetached(worker.Id, task.Id,
                        process with { WasGracefullyDetachedByConductor = true });
                },
                selfRelaunchEnabled: true,
                selfRelaunch: _ =>
                {
                    handoffs++;
                    releasedAtHandoff = released;
                    return ConductorLiveGroupedGateCountTests.Handoff();
                }).Run(kernel, driver, policy, stopPath, maxIterations: 6,
                    watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true, sleepFunc: _ =>
                    {
                        switch (++polls)
                        {
                            case 1:
                                gate ??= CreateVerifiedSimpleGoal(kernel, "Ready acceptance");
                                gateWasReady = driver.ProjectGateReadyCandidate(gate, policy) is GateReadyCandidateProjectionResult.Ready;
                                GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Queued worker");
                                now += TimeSpan.FromMinutes(scenario is Scenario.AtCap or Scenario.DispatchHandlingChanged ? 2 : 1);
                                if (scenario == Scenario.WorkerExitArtifact)
                                {
                                    File.WriteAllText(workerExitPath, "0");
                                    Assert.True(kernel.GetTask(worker.Id, task.Id).LastProcess!.IsRunning);
                                }
                                break;
                            case 2 when scenario == Scenario.GateFinishesFirst:
                                heldAtFirstCompletion = completion.HeldCount;
                                completion.RequiredHandleForTests(gate!.Id.Value).CompleteForTests();
                                var newlyVerified = CreateVerifiedSimpleGoal(kernel, "Verified goal with a finished gate");
                                Assert.IsType<GateReadyCandidateProjectionResult.Ready>(driver.ProjectGateReadyCandidate(newlyVerified, policy));
                                // An inline gate can leave a terminal receipt while the goal remains Verified.
                                receiptAwaitingReconciliation = inline.Evaluate(
                                    ConductorParallelAcceptanceCandidate.Create(newlyVerified, 0, Paths(newlyVerified.Id), Branch(newlyVerified.Id), main),
                                    policy, PassingRun).Attempt;
                                Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, receiptAwaitingReconciliation.Outcome);
                                Assert.Null(receiptAwaitingReconciliation.ReconciledAt);
                                Assert.True(kernel.GetTask(worker.Id, task.Id).LastProcess!.IsRunning);
                                break;
                            case 2:
                                heldAtFirstCompletion = completion.HeldCount;
                                CompleteDispatchedTask(kernel, worker, task, now, "def456");
                                now += TimeSpan.FromMinutes(1);
                                break;
                            case 3 when scenario == Scenario.GateFinishesFirst:
                                CompleteDispatchedTask(kernel, worker, task, now, "def456");
                                break;
                            case 3 when completion.HeldCount > 0:
                                completion.RequiredHandleForTests(gate!.Id.Value).CompleteForTests();
                                released = true;
                                break;
                            case 6:
                                File.WriteAllText(stopPath, "Expected relaunch handoff did not occur.");
                                break;
                        }
                        return false;
                    }));

            Assert.True(landed);
            Assert.NotNull(ReadAttempt(seed.MetadataPath).ReconciledAt);
            Assert.NotNull(gate);
            Assert.True(gateWasReady, "The acceptance candidate must be eligible before admission is considered.");
            return new(output, attempts.TryReadLatest(gate.Id.Value), handoffs, workerStarts,
                heldAtFirstCompletion, released, releasedAtHandoff, candidateLandings,
                receiptAwaitingReconciliation is null ? null : ReadAttempt(receiptAwaitingReconciliation.MetadataPath));
        }
        finally
        {
            try { completion.CompleteAllForTests(); }
            finally { TryDeleteDirectory(root); }
        }
    }

    private enum Scenario { BelowCap, AtCap, StoreUpgrade, DispatchHandlingChanged, WorkerExitArtifact, GateFinishesFirst }

    private sealed record ScenarioResult(string Output, ConductorParallelAcceptanceAttempt? Attempt, int Handoffs,
        int WorkerStarts, int HeldAtFirstCompletion, bool ReleasedAfterWorkerCompletion, bool GateReleasedAtHandoff,
        int CandidateLandings, ConductorParallelAcceptanceAttempt? ReceiptAwaitingReconciliation);
}
