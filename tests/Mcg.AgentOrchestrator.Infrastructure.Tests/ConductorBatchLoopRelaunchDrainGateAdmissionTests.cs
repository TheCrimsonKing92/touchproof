using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopRelaunchDrainGateAdmissionTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void RunningWorker_DurableHolderGate_RebuildsOnDetachTickWithLeaseUnchanged()
    {
        using var scenario = new RelaunchDrainV1GroupedGateScenarioTests.Scenario();
        using var homeFixture = new HomeBuildAdoptionFixture();
        using var durable = new ConductorGroupedGateAttemptRelaunchDrainCountTests.DurableHolderFixture(
            scenario.AttemptRoot, "cohort");
        var gateDriver = scenario.Driver(durable.Coordinator);
        var detector = homeFixture.Detector(() => null);
        var bindings = ConductorGroupedGateAttemptRelaunchDrainCount.ForConductor(gateDriver, detector);
        Assert.Equal(1, gateDriver.CountLiveGroupedGateAttempts());
        var leaseBefore = File.ReadAllBytes(durable.Binding.LeasePath);

        var now = DateTimeOffset.UnixEpoch;
        var kernel = new AgentOrchestratorKernel();
        CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
        var worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Existing worker");
        var task = worker.Tasks.Single();
        const string command = "worker Developer";
        var root = scenario.Repo;
        kernel.RecordTaskDispatch(worker.Id, task.Id,
            new TaskDispatchRecord("test-worker", command, root, now, BaseCommit: "abc123"));
        kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(
            111, command, root, Path.Combine(root, "out"), Path.Combine(root, "err"),
            Path.Combine(root, "exit"), now, null, null, OwnedProcessIds: [111], ProcessIdentityStartedAt: now));

        var handoffs = 0;
        var waits = 0;
        var stopPath = Path.Combine(root, "stop");
        var trace = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
            utcNow: () => now,
            readRelaunchDrainCap: () => "2",
            countLiveGroupedGates: bindings.DrainCount,
            homeBuildIdleBlockers: bindings.HomeBuildIdleBlockers,
            homeBuildAdoption: detector,
            homeBuildRelaunch: _ => throw new InvalidOperationException("No follower build was published."),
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
                return ConductorLiveGroupedGateCountTests.Handoff();
            }).Run(kernel, ConductorLiveGroupedGateCountTests.LandingDriver(), ConductorAutonomyPolicy.Conservative,
                stopPath, maxIterations: 5, watchInterval: TimeSpan.FromSeconds(1),
                keepAliveWhenIdle: true, sleepFunc: _ =>
                {
                    now += TimeSpan.FromMinutes(2);
                    if (++waits == 4) File.WriteAllText(stopPath, "Expected same-tick relaunch handoff.");
                    return false;
                }));

        var detach = Regex.Match(trace, @"LOOP_RELAUNCH_DETACH tick=(\d+) goal=\S+ detached=1 capMinutes=2 ");
        var rebuild = Regex.Match(trace, @"LOOP_RELAUNCH_REBUILD tick=(\d+) ");
        Assert.True(detach.Success, trace);
        Assert.DoesNotContain("LOOP_RELAUNCH_DRAIN", trace[detach.Index..], StringComparison.Ordinal);
        Assert.True(rebuild.Success && detach.Index < rebuild.Index, trace);
        Assert.Equal(detach.Groups[1].Value, rebuild.Groups[1].Value);
        Assert.Contains("active=1 admitting=false liveGates=0", trace[..detach.Index], StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_ROLLBACK", trace, StringComparison.Ordinal);
        Assert.Equal(1, handoffs);
        Assert.Equal(leaseBefore, File.ReadAllBytes(durable.Binding.LeasePath));
        Assert.Null(Assert.Single(durable.Coordinator.ReadAll()).ReconciledAt);
        Assert.Equal(1, gateDriver.CountLiveGroupedGateAttempts());
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void RunningWorker_AdmitsDurableGateAndRebuildsOnDetachTick()
    {
        var result = RunScenario(Scenario.DurableBelowCap);

        var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(result.Attempt);
        var scheduled = result.Output.IndexOf("LOOP_RELAUNCH_SCHEDULED", StringComparison.Ordinal);
        var admitted = result.Output.IndexOf($"result=started attempt={attempt.AttemptId}", StringComparison.Ordinal);
        var detach = Regex.Match(result.Output, @"LOOP_RELAUNCH_DETACH tick=(\d+) goal=\S+ detached=1 capMinutes=2 ");
        var rebuild = Regex.Match(result.Output, @"LOOP_RELAUNCH_REBUILD tick=(\d+) ");
        Assert.True(scheduled >= 0 && scheduled < admitted, result.Output);
        Assert.True(detach.Success && rebuild.Success && admitted < detach.Index && detach.Index < rebuild.Index, result.Output);
        Assert.Equal(detach.Groups[1].Value, rebuild.Groups[1].Value);
        Assert.DoesNotContain("LOOP_RELAUNCH_DRAIN", result.Output[detach.Index..rebuild.Index], StringComparison.Ordinal);
        Assert.Equal(1, result.Handoffs);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Equal(0, result.CandidateLandings);
        Assert.Equal(1, attempt.HolderContractVersion);
        Assert.NotEmpty(Assert.IsType<byte[]>(result.LeaseAtAdmission));
        Assert.Equal(result.LeaseAtAdmission, result.LeaseAfterHandoff);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, attempt.Outcome);
        Assert.Null(attempt.ReconciledAt);
        Assert.True(result.AttemptReservesCapacity);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void RunningWorker_NonDurableGate_AdmitsNoGateAndRebuildsOnDetachTick()
    {
        var result = RunScenario(Scenario.BelowCapThenCap);

        AssertNoAdmission(result);
        Assert.Equal(0, result.MaxHeldDuringDrain);
        var detach = Regex.Match(result.Output, @"LOOP_RELAUNCH_DETACH tick=(\d+) goal=\S+ detached=1 capMinutes=2 ");
        var rebuild = Regex.Match(result.Output, @"LOOP_RELAUNCH_REBUILD tick=(\d+) ");
        Assert.True(detach.Success, result.Output);
        Assert.True(rebuild.Success, result.Output);
        Assert.True(detach.Index < rebuild.Index, result.Output);
        Assert.Contains("active=1 admitting=false liveGates=0", result.Output[..detach.Index], StringComparison.Ordinal);
        Assert.Equal(detach.Groups[1].Value, rebuild.Groups[1].Value);
        Assert.DoesNotContain("LOOP_RELAUNCH_DRAIN", result.Output[detach.Index..rebuild.Index], StringComparison.Ordinal);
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
    public void FleetRestartHeld_BelowCap_AdmitsNoGate()
    {
        var result = RunScenario(Scenario.FleetRestartHeld);

        AssertNoAdmission(result);
        Assert.Contains("result=held reason=fleet-restart-drain", result.Output, StringComparison.Ordinal);
        Assert.Contains("LOOP_RELAUNCH_DETACH", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void DispatchHandlingChanged_KeepsHoldReasonAndDispatchesNoWorker()
    {
        var result = RunScenario(Scenario.DispatchHandlingChanged);

        AssertNoAdmission(result);
        Assert.Contains("active=1 admitting=false reason=dispatch-handling-changed liveGates=0",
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
    public void TerminalReceiptDuringDrain_LeavesOutcomeForNormalWalk()
    {
        var result = RunScenario(Scenario.TerminalReceiptDuringDrain);

        Assert.Null(result.Attempt);
        Assert.NotNull(result.ReceiptAwaitingReconciliation);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.ReceiptAwaitingReconciliation.Outcome);
        Assert.Null(result.ReceiptAwaitingReconciliation.ReconciledAt);
        Assert.Equal(0, result.CandidateLandings);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Equal(1, result.Handoffs);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public void SameTickLanding_HoldsTransientAcceptanceRetryForSuccessor()
    {
        var root = CreateTempDirectory("relaunch-defers-acceptance-retry");
        try
        {
            using var liveGateProbe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Land a conductor change");
            var retry = CreateVerifiedSimpleGoal(kernel, "Retry transient acceptance failure");
            var policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = 2 };
            const string main = "cccccccccccccccccccccccccccccccccccccccc";
            static string Branch(GoalId id) => id.Value.PadRight(40, 'a');
            IReadOnlyList<string> Paths(GoalId id) => id == landing.Id
                ? ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]
                : ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/DrainCandidate.cs"];
            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(root, "attempts"),
                TrunkBranchName.Default, executionDirectory: root, utcNow: () => DateTimeOffset.UnixEpoch,
                runInline: true, tryRunPreSlot: (candidate, candidatePolicy) => candidate.Goal.Id == retry.Id
                    ? ConductorParallelAcceptanceRunResult.Accepted(candidate, AcceptanceVerificationSummary.Failed)
                    : PassingRun(candidate, candidatePolicy));
            var passed = attempts.Evaluate(
                ConductorParallelAcceptanceCandidate.Create(landing, 0, Paths(landing.Id), Branch(landing.Id), main),
                policy, PassingRun).Attempt;
            var failed = attempts.Evaluate(
                ConductorParallelAcceptanceCandidate.Create(retry, 1, Paths(retry.Id), Branch(retry.Id), main),
                policy, PassingRun).Attempt;
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, passed.Outcome);
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Failed, failed.Outcome);
            Assert.Null(failed.ReconciledAt);

            var acceptanceStarts = 0;
            var driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) =>
                {
                    acceptanceStarts++;
                    return AcceptanceVerificationSummary.PassedWithNoUnmetCriteria;
                },
                classifyRisk: _ => ChangeRiskTier.DocsOnly,
                getLandingFileScopes: goal => Paths(goal.Id),
                isVerificationGateSatisfied: goal => kernel.BuildVerificationGate(goal.Id).IsSatisfied,
                parallelAcceptanceAttemptCoordinator: attempts,
                resolveAcceptanceHeads: goal => (Branch(goal.Id), main),
                executionDirectory: root, mergeTrainsEnabled: false);
            var output = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                utcNow: () => DateTimeOffset.UnixEpoch, selfRelaunchEnabled: true,
                selfRelaunch: _ => ConductorLiveGroupedGateCountTests.Handoff(), countLiveGroupedGates: () => 0)
                .Run(kernel, driver, policy, Path.Combine(root, "stop"), maxIterations: 1));

            Assert.Contains("LOOP_RELAUNCH_SCHEDULED tick=1", output, StringComparison.Ordinal);
            Assert.NotNull(ReadAttempt(passed.MetadataPath).ReconciledAt);
            Assert.NotNull(ReadAttempt(failed.MetadataPath).ReconciledAt);
            Assert.Equal(0, acceptanceStarts);
            Assert.Contains($"GOAL goal={retry.Id.Value[..8]} result=held state=Verified slot=slot-1 reason=Acceptance_retry_deferred_to_relaunch_successor.",
                output, StringComparison.Ordinal);
            Assert.Equal(GoalStatus.Verified, retry.Status);
            Assert.False(VerifiedAcceptanceEscalationDecision.HasPersistedVerifiedAcceptanceEscalation(retry));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Theory]
    [Xunit.InlineData(false, 0, -1, false, false)]
    [Xunit.InlineData(false, 0, 0, false, true)]
    [Xunit.InlineData(true, 0, -1, true, false)]
    [Xunit.InlineData(true, 0, 0, true, true)]
    [Xunit.InlineData(false, 1, -1, true, false)]
    [Xunit.InlineData(false, 2, 0, true, true)]
    [Xunit.InlineData(false, 0, 1, false, true)]
    public void DrainHold_WaitsOnlyForDispatchesOrGroupedGates(
        bool dispatchesPending, int liveGates, int offsetSeconds, bool shouldWait, bool timedOut)
    {
        var elapsed = DispatchRecoveryPolicy.DefaultLiveIdleTimeout + TimeSpan.FromSeconds(offsetSeconds);
        var hold = new ConductorSelfRelaunchDrainHold(dispatchesPending, liveGates, elapsed);

        Assert.Equal(shouldWait, hold.ShouldWait);
        Assert.Equal(timedOut, hold.TimedOut);
    }

    [Xunit.Fact]
    public void DrainHold_ProgressOmitsAdmittedGates()
    {
        var hold = new ConductorSelfRelaunchDrainHold(true, 2, TimeSpan.Zero);

        Assert.Equal("LOOP_RELAUNCH_DRAIN tick=7 goal=g active=1 admitting=false liveGates=2",
            hold.DescribeProgress(7, "g", 1, string.Empty));
    }

    private static void AssertNoAdmission(ScenarioResult result)
    {
        Assert.Equal(1, result.Handoffs);
        Assert.Equal(0, result.WorkerStarts);
        Assert.Null(result.Attempt);
        var drainLines = result.Output.Split('\n')
            .Where(line => line.StartsWith("LOOP_RELAUNCH_DRAIN ", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(drainLines);
        Assert.All(drainLines, line => Assert.Matches(@" liveGates=0(?: ts=\S+)?\r?$", line));
    }

    private static ScenarioResult RunScenario(Scenario scenario)
    {
        var root = CreateTempDirectory("relaunch-drain-gate-admission");
        var completion = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
        IDisposable? holderClaim = null;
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
            var durable = scenario is not (Scenario.BelowCapThenCap or Scenario.TerminalReceiptDuringDrain);
            var holder = new SpawnProcessIdentity(222, now, Path.Combine(root, "holder.exe"));
            var generation = new SpawnProcessIdentity(333, now, Path.Combine(root, "conductor.exe"));
            var holderLease = durable ? new AcceptanceHolderLease(utcNow: () => now,
                classify: _ => SpawnTrackedProcessStatus.LiveMatch, attach: _ => new EmptyContainment(),
                job: (_, identity, status, _) => new(identity == holder && status == SpawnTrackedProcessStatus.LiveMatch,
                    false, "test-holder")) : null;
            byte[]? leaseAtAdmission = null;
            ConductorParallelAcceptanceOwnedProcessLaunchResult LaunchHolder(ConductorParallelAcceptanceOwnedProcessLaunch launch)
            {
                Assert.True(kernel.GetTask(worker.Id, task.Id).LastProcess is
                    { IsRunning: true, WasGracefullyDetachedByConductor: false });
                Assert.Equal(1, launch.Attempt.HolderContractVersion);
                var binding = AcceptanceHolderBinding.For(launch.Attempt);
                Assert.True(File.Exists(binding.LeasePath));
                holderClaim = holderLease!.Claim(binding, holder);
                leaseAtAdmission = File.ReadAllBytes(binding.LeasePath);
                return new(holder.ProcessId, holder.StartedAt, holder.ImagePath);
            }

            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                executionDirectory: root, utcNow: () => now,
                isProcessAlive: pid => pid == (durable ? holder.ProcessId : Environment.ProcessId),
                classifyHolder: attempt => exited.Contains(attempt.AttemptId)
                    ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch,
                resultPublishedForTests: attempt => exited.Add(attempt.AttemptId),
                tryRunPreSlot: PassingRun, attemptCompletionGateForTests: durable ? null : completion,
                launchOwnedProcess: durable ? LaunchHolder : null, holderLease: holderLease, generationIdentity: generation);

            Goal? gate = null;
            ConductorParallelAcceptanceAttempt? receiptAwaitingReconciliation = null;
            var landed = false;
            var polls = 0;
            var handoffs = 0;
            var workerStarts = 0;
            var candidateLandings = 0;
            var maxHeldDuringDrain = 0;
            var gateWasReady = false;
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
                    return ConductorLiveGroupedGateCountTests.Handoff();
                }).Run(kernel, driver, policy, stopPath, maxIterations: 6,
                    watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true, sleepFunc: _ =>
                    {
                        maxHeldDuringDrain = Math.Max(maxHeldDuringDrain, completion.HeldCount);
                        switch (++polls)
                        {
                            case 1:
                                gate ??= CreateVerifiedSimpleGoal(kernel, "Ready acceptance");
                                gateWasReady = driver.ProjectGateReadyCandidate(gate, policy) is GateReadyCandidateProjectionResult.Ready;
                                GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Queued worker");
                                now += TimeSpan.FromMinutes(scenario switch
                                {
                                    Scenario.AtCap => 2,
                                    Scenario.DispatchHandlingChanged => 3,
                                    _ => 1
                                });
                                if (scenario == Scenario.FleetRestartHeld)
                                    FleetRestartAdmissionHold.Acquire(root, main, now.AddHours(1));
                                if (scenario == Scenario.WorkerExitArtifact)
                                {
                                    File.WriteAllText(workerExitPath, "0");
                                    Assert.True(kernel.GetTask(worker.Id, task.Id).LastProcess!.IsRunning);
                                }
                                break;
                            case 2 when scenario is Scenario.BelowCapThenCap or Scenario.DurableBelowCap or Scenario.FleetRestartHeld:
                                now += TimeSpan.FromMinutes(1);
                                break;
                            case 2 when scenario == Scenario.TerminalReceiptDuringDrain:
                                if (completion.HeldCount > 0)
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
                                CompleteDispatchedTask(kernel, worker, task, now, "def456");
                                now += TimeSpan.FromMinutes(1);
                                break;
                            case 3 when scenario == Scenario.TerminalReceiptDuringDrain:
                                CompleteDispatchedTask(kernel, worker, task, now, "def456");
                                break;
                            case 3 when completion.HeldCount > 0:
                                completion.RequiredHandleForTests(gate!.Id.Value).CompleteForTests();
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
            var attempt = attempts.TryReadLatest(gate.Id.Value);
            var leaseAfterHandoff = attempt is { HolderContractVersion: 1 }
                ? File.ReadAllBytes(AcceptanceHolderBinding.For(attempt).LeasePath)
                : null;
            return new(output, attempt, handoffs, workerStarts,
                maxHeldDuringDrain, candidateLandings,
                receiptAwaitingReconciliation is null ? null : ReadAttempt(receiptAwaitingReconciliation.MetadataPath),
                leaseAtAdmission, leaseAfterHandoff, attempt is not null && attempts.ReservesCapacityReadOnly(attempt));
        }
        finally
        {
            try
            {
                holderClaim?.Dispose();
                completion.CompleteAllForTests();
            }
            finally { TryDeleteDirectory(root); }
        }
    }

    private enum Scenario
    {
        BelowCapThenCap, DurableBelowCap, AtCap, StoreUpgrade, FleetRestartHeld,
        DispatchHandlingChanged, WorkerExitArtifact, TerminalReceiptDuringDrain
    }

    private sealed record ScenarioResult(string Output, ConductorParallelAcceptanceAttempt? Attempt, int Handoffs,
        int WorkerStarts, int MaxHeldDuringDrain, int CandidateLandings,
        ConductorParallelAcceptanceAttempt? ReceiptAwaitingReconciliation, byte[]? LeaseAtAdmission,
        byte[]? LeaseAfterHandoff, bool AttemptReservesCapacity);

    private sealed class EmptyContainment : IDisposable
    {
        public void Dispose() { }
    }
}
