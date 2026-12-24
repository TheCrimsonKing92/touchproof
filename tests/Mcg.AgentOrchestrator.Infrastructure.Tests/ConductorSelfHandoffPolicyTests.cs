using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

public sealed class ConductorSelfHandoffPolicyTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Xunit.Fact(DisplayName = "BatchLoop_explicitly_disabled_self_relaunch_does_not_schedule_or_execute")]
    public void BatchLoopExplicitlyDisabledSelfRelaunchDoesNotScheduleOrExecute()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Update conductor loop");
        var landed = false;
        var relaunchCalls = 0;
        var driver = MakeDriver(
            getFacts: _ => landed
                ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                : new GoalLifecycleFacts(WorkspaceExists: true),
            land: candidate =>
            {
                landed = true;
                return new LandingResult(candidate.Id.Value, candidate.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ =>
                ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]);

        var output = AsyncLocalConsoleRouter.Capture(() =>
            new ConductorBatchLoop(
                selfRelaunch: _ =>
                {
                    relaunchCalls++;
                    return new ConductorSelfRelaunchResult(false, "build", "must not run");
                }, selfRelaunchEnabled: false).Run(
                    kernel,
                    driver,
                    ConductorAutonomyPolicy.Conservative,
                    NoStopPath(),
                    maxIterations: 3));

        Assert.Equal(0, relaunchCalls);
        Assert.DoesNotContain("LOOP_RELAUNCH_SCHEDULED", output, StringComparison.Ordinal);
    }

    [Xunit.Theory(DisplayName = "BatchLoop_self_relaunch_failure_rolls_back_and_continues")]
    [Xunit.InlineData("self-check", "LOOP_RELAUNCH_ROLLBACK", true)]
    [Xunit.InlineData("handoff", "LOOP_HANDOFF_FAILED", true)]
    [Xunit.InlineData("handoff", "LOOP_HANDOFF_FAILED", false)]
    public void BatchLoopSelfRelaunchFailureRollsBackAndContinues(
        string failedPhase,
        string expectedEvent,
        bool incumbentCanContinue)
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Update verifier");
        var landed = false;
        var relaunchCalls = 0;
        var driver = MakeDriver(
            getFacts: _ => landed
                ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                : new GoalLifecycleFacts(WorkspaceExists: true),
            land: candidate =>
            {
                landed = true;
                return new LandingResult(candidate.Id.Value, candidate.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ =>
                ["src/Mcg.AgentOrchestrator.Infrastructure/Workspaces/GoalAcceptanceVerifier.cs"]);

        var output = AsyncLocalConsoleRouter.Capture(() =>
        {
            var loop = new ConductorBatchLoop(
                selfRelaunch: _ =>
                {
                    relaunchCalls++;
                    return new ConductorSelfRelaunchResult(
                        false,
                        failedPhase,
                        "forced failure",
                        IncumbentCanContinue: incumbentCanContinue);
                },
                selfRelaunchEnabled: true);
            if (incumbentCanContinue)
            {
                var summary = loop.Run(
                        kernel,
                        driver,
                        ConductorAutonomyPolicy.Conservative,
                        NoStopPath(),
                        maxIterations: 8);
                Assert.Null(summary.Handoff);
            }
            else
            {
                var error = Assert.Throws<InvalidOperationException>(() => loop.Run(
                    kernel,
                    driver,
                    ConductorAutonomyPolicy.Conservative,
                    NoStopPath(),
                    maxIterations: 4));
                Assert.Contains("refusing to continue", error.Message, StringComparison.OrdinalIgnoreCase);
            }
        });

        Assert.Equal(incumbentCanContinue ? 1 + PendingSelfRelaunchState.MaxSelfRelaunchRetries : 1, relaunchCalls);
        Assert.Contains(expectedEvent, output, StringComparison.Ordinal);
        Assert.Contains($"phase={failedPhase}", output, StringComparison.Ordinal);
        Assert.Contains(
            incumbentCanContinue
                ? "rolledBack=true continuing=true"
                : "rolledBack=false continuing=false",
            output,
            StringComparison.Ordinal);
    }

    [Xunit.Fact(DisplayName = "BatchLoop_non_infrastructure_landing_does_not_self_relaunch")]
    public void BatchLoopNonInfrastructureLandingDoesNotSelfRelaunch()
    {
        var kernel = new AgentOrchestratorKernel();
        var goal = CreateVerifiedSimpleGoal(kernel, "Update dashboard rendering");
        var landed = false;
        var relaunchCalls = 0;
        var driver = MakeDriver(
            getFacts: _ => landed
                ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                : new GoalLifecycleFacts(WorkspaceExists: true),
            land: candidate =>
            {
                landed = true;
                return new LandingResult(candidate.Id.Value, candidate.Id.Value[..8], new LandingDecision.Promote(), "integration", true, "Landed");
            },
            getLandingFileScopes: _ =>
                ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/RenderingChangeTests.cs"]);

        new ConductorBatchLoop(
            selfRelaunch: _ =>
            {
                relaunchCalls++;
                return new ConductorSelfRelaunchResult(false, "build", "must not run");
            },
            selfRelaunchEnabled: true).Run(
                kernel,
                driver,
                ConductorAutonomyPolicy.Conservative,
                NoStopPath(),
                maxIterations: 3);

        Assert.Equal(0, relaunchCalls);
    }

    internal static ConductLoopHandoffOptions HandoffOptions(
        string root,
        IReadOnlyList<string>? args = null,
        string? stopFilePath = null,
        string? runEventStorePath = null,
        int renewalCount = 0,
        int maxRenewals = ConductorLoopHandoff.DefaultMaxRenewalsWithoutLanding,
        Action? release = null,
        TimeSpan verificationTimeout = default,
        Func<ConductLoopHandoffOptions, long, bool>? loopStartProbe = null,
        bool useProtocolReady = false,
        Func<DateTimeOffset>? verificationClock = null,
        Action<TimeSpan>? verificationPollWait = null) =>
        new(
            Args: args ?? ["conduct", "--loop", "--watch", "--max-duration", "14400"],
            ExecutionDirectory: root,
            OrchestratorDirectory: Path.Combine(root, ".orchestrator"),
            LogDirectory: Path.Combine(root, ".orchestrator", "logs"),
            RunEventStorePath: runEventStorePath ?? Path.Combine(root, ".orchestrator", "run-events.db"),
            StopFilePath: stopFilePath ?? Path.Combine(root, ConductorBatchLoop.StopFileName),
            RenewalCount: renewalCount,
            MaxRenewals: maxRenewals,
            ReleaseCurrentLease: release ?? (() => { }),
            VerificationTimeout: verificationTimeout,
            LoopStartProbe: loopStartProbe,
            SuccessorReadyProbe: useProtocolReady ? null : (_, _) => true,
            VerificationClock: verificationClock,
            VerificationPollWait: verificationPollWait);

    private sealed class FakeVerificationClock
    {
        private readonly DateTimeOffset origin = DateTimeOffset.UnixEpoch;
        private DateTimeOffset current = DateTimeOffset.UnixEpoch;

        public TimeSpan Elapsed => current - origin;
        public List<TimeSpan> PollWaits { get; } = [];
        public DateTimeOffset Now() => current;

        public void PollWait(TimeSpan interval)
        {
            if (PollWaits.Count >= 100_000)
                throw new InvalidOperationException("Loop-start probe or hard deadline was never observed after 100000 fake polls.");
            PollWaits.Add(interval);
            current += interval;
        }
    }

    [Xunit.Fact(DisplayName = "BatchLoop_max_duration_starts_handoff")]
    public void BatchLoopMaxDurationStartsHandoff()
    {
        var (kernel, _) = SimpleGoal();
        ConductorLoopHandoffRequest? request = null;
        var summary = new ConductorBatchLoop(
            handoffOnMaxDuration: handoffRequest =>
            {
                request = handoffRequest;
                return ConductorLoopHandoffResult.StartedProcess(1234, "out.log", "err.log");
            }).Run(
            kernel,
            MakeDriver(),
            ConductorAutonomyPolicy.Conservative,
            NoStopPath(),
            maxDuration: TimeSpan.Zero);

        Assert.NotNull(request);
        Assert.True(summary.Handoff?.Started);
        Assert.Equal(1234, summary.Handoff.ProcessId);
    }

    [Xunit.Fact(DisplayName = "BatchLoop_stop_file_does_not_handoff")]
    public void BatchLoopStopFileDoesNotHandoff()
    {
        var (kernel, _) = SimpleGoal();
        var called = false;

        var summary = new ConductorBatchLoop(
            handoffOnMaxDuration: _ =>
            {
                called = true;
                return ConductorLoopHandoffResult.StartedProcess(1234, "out.log", "err.log");
            }).Run(
            kernel,
            MakeDriver(),
            ConductorAutonomyPolicy.Conservative,
            ExistingStopPath(),
            maxDuration: TimeSpan.FromSeconds(1));

        Assert.True(summary.StopRequested);
        Assert.False(called);
        Assert.Null(summary.Handoff);
    }

    // All process/job observations and time are injected; the stop file is fixture-owned.
    [Xunit.Fact]
    public void StopFile_DetachesHolderBeforeExitAndSuccessorAdmitsNoSecondTree()
    {
        var root = CreateTempDirectory("mcg-stop-holder-transfer");
        try
        {
            using var liveGates = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
            var now = DateTimeOffset.Parse("2026-10-14T09:00:00Z");
            var (kernel, goal) = SimpleGoal("Transfer acceptance holder on deliberate stop");
            var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, [], "branch", "main");
            var predecessor = new SpawnProcessIdentity(7110, now.AddDays(-1), "conductor.exe");
            var successor = new SpawnProcessIdentity(7111, now, "conductor.exe");
            var holder = new SpawnProcessIdentity(7112, now.AddDays(-1), "dotnet.exe");
            var predecessorAlive = true;
            var runningTrees = 0;
            var maximumRunningTrees = 0;
            var eventLog = Path.Combine(root, "conduct-events.log");
            var events = new ConductEventLogWriter(eventLog);
            var lease = new AcceptanceHolderLease(utcNow: () => now,
                classify: identity => identity == predecessor && !predecessorAlive
                    ? SpawnTrackedProcessStatus.DeadOrRecycled : SpawnTrackedProcessStatus.LiveMatch,
                attach: _ => new HolderTransferContainment(),
                job: (_, identity, _, cancel) =>
                {
                    Assert.Equal(holder, identity);
                    Assert.False(cancel); // A transferable live holder must survive the stop.
                    return new(true, false, "fixture-two-active-shards");
                },
                eventSink: line => events.Append("acceptance-holder", null, line));
            var first = Coordinator(predecessor);
            var started = first.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, PassingRun);
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
            var attempt = Assert.IsType<ConductorParallelAcceptanceAttempt>(started.Attempt);
            var binding = AcceptanceHolderBinding.For(attempt);
            Assert.Equal(1, attempt.HolderContractVersion);
            Assert.Equal("Claimed", lease.Read(binding).Phase);
            var stopFile = Path.Combine(root, ConductorBatchLoop.StopFileName);
            File.WriteAllText(stopFile, "stop");
            var driver = MakeDriver(parallelAcceptanceAttemptCoordinator: first,
                runAcceptanceWithSlot: (_, _) => throw new InvalidOperationException("Use the owned child."),
                utcNow: () => now);
            Assert.True(driver.ParallelAcceptanceEnabled);

            var summary = new ConductorBatchLoop(utcNow: () => now).Run(
                kernel, driver, ConductorAutonomyPolicy.Conservative, stopFile);

            Assert.True(summary.StopRequested);
            var transfer = lease.Read(binding);
            Assert.Equal("Detached", transfer.Phase);
            Assert.Equal(binding, transfer.Binding);
            Assert.Equal(holder, transfer.Holder);
            Assert.Equal(predecessor, transfer.Generation);
            Assert.Equal("detach", Assert.Single(transfer.Receipts,
                receipt => receipt.Transition == "detach").Transition);
            var detachLog = File.ReadAllText(eventLog);
            Assert.Contains("ACCEPTANCE_HOLDER_DETACH", detachLog, StringComparison.Ordinal);
            Assert.Contains($"attempt={attempt.AttemptId} slot=slot-0", detachLog, StringComparison.Ordinal);

            predecessorAlive = false; // Deterministic conductor bounce; the holder stays live.
            var next = Coordinator(successor);
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Running,
                next.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, PassingRun).Kind);
            Assert.Equal(attempt.AttemptId, Assert.Single(next.GetAllCapacityReservingAttempts()).AttemptId);
            var adopted = lease.Read(binding);
            Assert.Equal("Adopted", adopted.Phase);
            Assert.Equal(successor, adopted.Generation);
            Assert.Equal(holder, adopted.Holder);
            Assert.Single(adopted.Receipts, receipt => receipt.Transition == "adopt");
            Assert.Contains("ACCEPTANCE_HOLDER_ADOPT", File.ReadAllText(eventLog), StringComparison.Ordinal);
            Assert.Equal(1, runningTrees);
            Assert.Equal(1, maximumRunningTrees);
            Assert.False(File.Exists(attempt.ExitCodePath));

            ConductorParallelAcceptanceAttemptCoordinator Coordinator(SpawnProcessIdentity generation) => new(
                Path.Combine(root, "attempts"), TrunkBranchName.Default, utcNow: () => now,
                classifyHolder: current => SpawnProcessIdentityReader.EvaluateRecordedIdentity(
                    new(current.OwnerProcessId, current.OwnerProcessStartedAt!.Value,
                        current.OwnerExecutablePath!), holder, out _),
                holderLease: lease, generationIdentity: generation, conductEventLogWriter: events,
                acquireStableSlotLease: (_, _) => null,
                launchOwnedProcess: launch =>
                {
                    using var claim = lease.Claim(AcceptanceHolderBinding.For(launch.Attempt), holder);
                    runningTrees++;
                    maximumRunningTrees = Math.Max(maximumRunningTrees, runningTrees);
                    return new(holder.ProcessId, holder.StartedAt, holder.ImagePath);
                });
        }
        finally { TryDeleteDirectory(root); }
    }

    private sealed class HolderTransferContainment : IDisposable
    {
        public void Dispose() { }
    }

    [Xunit.Fact(DisplayName = "BatchLoop_no_progress_exit_does_not_handoff")]
    public void BatchLoopNoProgressExitDoesNotHandoff()
    {
        var (kernel, _) = SimpleGoal();
        var called = false;

        new ConductorBatchLoop(
            handoffOnMaxDuration: _ =>
            {
                called = true;
                return ConductorLoopHandoffResult.StartedProcess(1234, "out.log", "err.log");
            }).Run(
            kernel,
            MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningCount: () => ConductorAutonomyPolicy.Conservative.MaxConcurrentPaidWorkers),
            ConductorAutonomyPolicy.Conservative,
            NoStopPath());

        Assert.False(called);
    }

    [Xunit.Fact(DisplayName = "BatchLoop_max_duration_detaches_running_dispatches_before_handoff")]
    public void BatchLoopMaxDurationDetachesRunningDispatchesBeforeHandoff()
    {
        var (kernel, goal) = SimpleGoal();
        var task = goal.Tasks.Single();
        StartProcess(kernel, goal, task, DateTimeOffset.UtcNow, "base");
        var detached = 0;
        var cancelled = 0;

        var summary = new ConductorBatchLoop(
            reapGoalRunningDispatches: (_, _) => cancelled++,
            detachGoalRunningDispatches: (_, _) => detached++,
            handoffOnMaxDuration: _ => ConductorLoopHandoffResult.StartedProcess(1234, "out.log", "err.log")).Run(
            kernel,
            MakeDriver(),
            ConductorAutonomyPolicy.Conservative,
            NoStopPath(),
            maxDuration: TimeSpan.Zero);

        Assert.True(summary.Handoff?.Started);
        Assert.Equal(1, detached);
        Assert.Equal(0, cancelled);
    }

    [Xunit.Fact(DisplayName = "ConductorLoopLease_refuses_second_loop")]
    public void ConductorLoopLeaseRefusesSecondLoop()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-lease");
        try
        {
            var orchestrator = Path.Combine(root, ".orchestrator");
            using var lease = ConductorLoopLease.Acquire(orchestrator);

            Assert.Throws<InvalidOperationException>(() => ConductorLoopLease.Acquire(orchestrator));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_stop_file_suppresses_successor")]
    public void ConductorLoopHandoffStopFileSuppressesSuccessor()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-stop-handoff");
        try
        {
            var stopFile = Path.Combine(root, ConductorBatchLoop.StopFileName);
            File.WriteAllText(stopFile, "stop");
            var result = ConductorLoopHandoff.TryStartSuccessor(
                HandoffOptions(root, stopFilePath: stopFile),
                new ConductorLoopHandoffRequest(0, TimeSpan.Zero, 0),
                _ => throw new InvalidOperationException("launch should not run"));

            Assert.False(result.Started);
            Assert.Equal("stop-file", result.Reason);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_stops_at_renewal_cap_without_landing")]
    public void ConductorLoopHandoffStopsAtRenewalCapWithoutLanding()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-renewal-cap");
        try
        {
            var result = ConductorLoopHandoff.TryStartSuccessor(
                HandoffOptions(root, renewalCount: 6, maxRenewals: 6),
                new ConductorLoopHandoffRequest(0, TimeSpan.Zero, 0),
                _ => throw new InvalidOperationException("launch should not run"));

            Assert.False(result.Started);
            Assert.Contains("renewal-cap", result.Reason, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "BatchLoop_handoff_renewal_cap_resets_for_landing_adopted_by_reconcile")]
    public void BatchLoopHandoffRenewalCapResetsForLandingAdoptedByReconcile()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-adopted-landing");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var goal = CreateVerifiedSimpleGoal(kernel, "Adopted landing");
            var start = DateTimeOffset.Parse("2026-07-11T00:00:00Z");
            var nowCalls = 0;
            DateTimeOffset UtcNow() => nowCalls++ switch
            {
                0 => start,
                1 => start,
                _ => start.AddSeconds(2)
            };

            var reconciled = false;
            ConductLoopLaunchRequest? launchRequest = null;
            ConductorLoopHandoffRequest? handoffRequest = null;
            var summary = new ConductorBatchLoop(
                measuredSweep: loopKernel =>
                {
                    if (!reconciled)
                    {
                        reconciled = true;
                        loopKernel.CompleteGoal(goal.Id, "Test fixture: landing adopted during first reconcile.");
                    }

                    return null;
                },
                handoffOnMaxDuration: request =>
                {
                    handoffRequest = request;
                    return ConductorLoopHandoff.TryStartSuccessor(
                        HandoffOptions(root, renewalCount: 6, maxRenewals: 6),
                        request,
                        launch =>
                        {
                            launchRequest = launch;
                            return new ConductLoopLaunchResult(4567, launch.StdoutPath, launch.StderrPath);
                        },
                        (_, _) =>
                        {
                            File.WriteAllText(launchRequest!.StdoutPath, "LOOP_START");
                            return new ConductLoopHandoffVerification(true, true, true, "processAlive=true stdoutLogExists=true loopStartJournaled=true");
                        });
                },
                utcNow: UtcNow).Run(
                kernel,
                MakeDriver(),
                ConductorAutonomyPolicy.Conservative,
                Path.Combine(root, ConductorBatchLoop.StopFileName),
                watchInterval: TimeSpan.FromSeconds(1),
                sleepFunc: _ => false,
                maxDuration: TimeSpan.FromSeconds(1),
                keepAliveWhenIdle: true);

            Assert.True(summary.Handoff?.Started);
            Assert.NotNull(handoffRequest);
            Assert.Equal(0, handoffRequest!.Done);
            Assert.Equal(1, handoffRequest.LandedGoalDelta);
            Assert.DoesNotContain(ConductorLoopHandoff.RenewalCountFlag, launchRequest!.Args);
            Assert.Equal(0, launchRequest.RenewalCount);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_journal_failure_is_loud_and_still_launches_successor")]
    public void ConductorLoopHandoffJournalFailureIsLoudAndStillLaunchesSuccessor()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-journal-failure");
        try
        {
            string outText = "";
            var errorText = CaptureConsoleError(() =>
            {
                outText = CaptureConsole(() =>
                {
                    var launched = false;

                    var result = ConductorLoopHandoff.TryStartSuccessor(
                        HandoffOptions(root, runEventStorePath: root),
                        new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                        request =>
                        {
                            launched = true;
                            return new ConductLoopLaunchResult(4567, request.StdoutPath, request.StderrPath);
                        },
                        (_, _) =>
                        {
                            return new ConductLoopHandoffVerification(true, true, true, "processAlive=true stdoutLogExists=true loopStartJournaled=true");
                        });

                    Assert.True(result.Started);
                    Assert.True(launched);
                });
            });

            Assert.Contains("LOOP_HANDOFF_JOURNAL_FAILED", outText, StringComparison.Ordinal);
            Assert.Contains("LOOP_HANDOFF_JOURNAL_FAILED", errorText, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_does_not_retry_while_successor_is_alive")]
    public void ConductorLoopHandoffDoesNotRetryWhileSuccessorIsAlive()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-slow-handoff");
        try
        {
            string outText = "";
            var errorText = CaptureConsoleError(() =>
            {
                outText = CaptureConsole(() =>
                {
                    var scaledOldTimeout = TimeSpan.FromMilliseconds(500);
                    var scaledLoopStartDelay = TimeSpan.FromMilliseconds(750);
                    var clock = new FakeVerificationClock();
                    var attempts = 0;
                    var result = ConductorLoopHandoff.TryStartSuccessor(
                        HandoffOptions(
                            root,
                            verificationTimeout: scaledOldTimeout,
                            loopStartProbe: (_, _) => clock.Elapsed >= scaledLoopStartDelay,
                            verificationClock: clock.Now,
                            verificationPollWait: clock.PollWait),
                        new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                        request =>
                        {
                            attempts++;
                            File.WriteAllText(request.StdoutPath, "successor booting");
                            return new ConductLoopLaunchResult(Environment.ProcessId, request.StdoutPath, request.StderrPath);
                        });

                    Assert.True(result.Started);
                    Assert.Equal(1, attempts);
                    Assert.Contains("processAlive=true", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("loopStartJournaled=true", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("terminalReason=loop-start", result.VerificationOutcome, StringComparison.Ordinal);
                });
            });

            Assert.Contains("LOOP_HANDOFF_PENDING", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("LOOP_HANDOFF_FAILED", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("LOOP_HANDOFF_FAILED", errorText, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_slow_boot_successor_succeeds_without_retry")]
    public void ConductorLoopHandoffSlowBootSuccessorSucceedsWithoutRetry()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-delayed-handoff");
        try
        {
            var oldFixedStartupWindow = TimeSpan.FromSeconds(10);
            var loopStartDelay = TimeSpan.FromMilliseconds(10250);
            var clock = new FakeVerificationClock();
            var attempts = 0;
            var result = ConductorLoopHandoff.TryStartSuccessor(
                HandoffOptions(
                    root,
                    verificationTimeout: TimeSpan.FromSeconds(12),
                    loopStartProbe: (_, _) => clock.Elapsed >= loopStartDelay,
                    verificationClock: clock.Now,
                    verificationPollWait: clock.PollWait),
                new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                request =>
                {
                    attempts++;
                    File.WriteAllText(request.StdoutPath, "successor booting");
                    return new ConductLoopLaunchResult(Environment.ProcessId, request.StdoutPath, request.StderrPath);
                });

            Assert.True(result.Started);
            Assert.Equal(1, attempts);
            Assert.Equal(Environment.ProcessId, result.ProcessId);
            Assert.True(clock.Elapsed > oldFixedStartupWindow);
            Assert.Contains("loopStartJournaled=true", result.VerificationOutcome, StringComparison.Ordinal);
            Assert.Contains("terminalReason=loop-start", result.VerificationOutcome, StringComparison.Ordinal);
            Assert.Equal(41, clock.PollWaits.Count);
            Assert.All(clock.PollWaits, interval => Assert.Equal(TimeSpan.FromMilliseconds(250), interval));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_fake_clock_slow_boot_pends_at_timeout_then_starts")]
    public void ConductorLoopHandoffFakeClockSlowBootPendsAtTimeoutThenStarts()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-fake-slow-handoff");
        try
        {
            var clock = new FakeVerificationClock();
            var attempts = 0;
            string outText = "";
            var errorText = CaptureConsoleError(() =>
            {
                outText = CaptureConsole(() =>
                {
                    var result = ConductorLoopHandoff.TryStartSuccessor(
                        HandoffOptions(
                            root,
                            verificationTimeout: TimeSpan.FromSeconds(10),
                            loopStartProbe: (_, _) => clock.Elapsed >= TimeSpan.FromMilliseconds(10250),
                            verificationClock: clock.Now,
                            verificationPollWait: clock.PollWait),
                        new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                        request =>
                        {
                            attempts++;
                            File.WriteAllText(request.StdoutPath, "successor booting");
                            return new ConductLoopLaunchResult(Environment.ProcessId, request.StdoutPath, request.StderrPath);
                        });

                    Assert.True(result.Started);
                    Assert.Equal(1, attempts);
                    Assert.Equal(Environment.ProcessId, result.ProcessId);
                    Assert.Contains("processAlive=true", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("loopStartJournaled=true", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("terminalReason=loop-start", result.VerificationOutcome, StringComparison.Ordinal);
                });
            });

            Assert.Contains("LOOP_HANDOFF_PENDING", outText, StringComparison.Ordinal);
            Assert.Contains("elapsedSeconds=10", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("LOOP_HANDOFF_FAILED", outText, StringComparison.Ordinal);
            Assert.DoesNotContain("LOOP_HANDOFF_FAILED", errorText, StringComparison.Ordinal);
            Assert.Equal(41, clock.PollWaits.Count);
            Assert.All(clock.PollWaits, interval => Assert.Equal(TimeSpan.FromMilliseconds(250), interval));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_dead_successor_fails_with_own_evidence")]
    public void ConductorLoopHandoffDeadSuccessorFailsWithOwnEvidence()
    {
        var root = CreateTempDirectory("mcg-conduct-loop-failed-handoff");
        try
        {
            string outText = "";
            var errorText = CaptureConsoleError(() =>
            {
                outText = CaptureConsole(() =>
                {
                    var attempts = 0;
                    var result = ConductorLoopHandoff.TryStartSuccessor(
                        HandoffOptions(root),
                        new ConductorLoopHandoffRequest(12, TimeSpan.FromHours(4), 0),
                        request =>
                        {
                            attempts++;
                            return new ConductLoopLaunchResult(int.MaxValue, request.StdoutPath, request.StderrPath);
                        });

                    Assert.False(result.Started);
                    Assert.True(result.Failed);
                    Assert.Equal(1, attempts);
                    Assert.Equal("successor-child-dead", result.Reason);
                    Assert.Contains("attempt=1", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains($"pid={int.MaxValue}", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("guard=incumbent-held-until-successor-ready", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("spawnPath=injected", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("loopStartJournaled=false", result.VerificationOutcome, StringComparison.Ordinal);
                    Assert.Contains("terminalReason=child-dead", result.VerificationOutcome, StringComparison.Ordinal);
                });
            });

            Assert.Contains("LOOP_HANDOFF_FAILED", outText, StringComparison.Ordinal);
            Assert.Contains("LOOP_HANDOFF_FAILED", errorText, StringComparison.Ordinal);

            var records = new SqliteRunEventStore(Path.Combine(root, ".orchestrator", "run-events.db"))
                .ReadSinceAsync()
                .GetAwaiter()
                .GetResult();
            Assert.Equal(1, records.Count(record => record.Operation == "LOOP_HANDOFF" && record.Status == "Failed"));
            Assert.Contains(records, record =>
                record.Operation == "LOOP_HANDOFF" &&
                record.Status == "Failed" &&
                record.Detail is not null &&
                record.Detail.Contains($"pid={int.MaxValue}", StringComparison.Ordinal) &&
                record.Detail.Contains("terminalReason=child-dead", StringComparison.Ordinal));
            Assert.Contains(records, record =>
                record.Operation == "LOOP_HANDOFF" &&
                record.Status == "Escalated" &&
                record.Detail is not null &&
                record.Detail.Contains("successor-child-dead", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "BatchLoop_handoff_failure_emits_failed_event_not_skipped")]
    public void BatchLoopHandoffFailureEmitsFailedEventNotSkipped()
    {
        var (kernel, _) = SimpleGoal();
        var root = CreateTempDirectory("mcg-conduct-loop-failed-event");
        var logPath = Path.Combine(root, ".orchestrator", "logs", ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(logPath);
        try
        {
            var summary = new ConductorBatchLoop(
                handoffOnMaxDuration: _ => ConductorLoopHandoffResult.FailedStart(
                    "successor-verification-failed",
                    Path.Combine(root, "successor.out.log"),
                    Path.Combine(root, "successor.err.log"),
                    "processAlive=false stdoutLogExists=false loopStartJournaled=false"),
                conductEventLogWriter: writer)
                .Run(
                    kernel,
                    MakeDriver(),
                    ConductorAutonomyPolicy.Conservative,
                    NoStopPath(),
                    maxDuration: TimeSpan.Zero);

            Assert.True(summary.Handoff?.Failed);
            var log = File.ReadAllText(logPath);
            Assert.Contains("LOOP_HANDOFF_FAILED", log, StringComparison.Ordinal);
            Assert.Contains("successor.out.log", log, StringComparison.Ordinal);
            Assert.Contains("loopStartJournaled=false", log, StringComparison.Ordinal);
            Assert.DoesNotContain("LOOP_HANDOFF_SKIPPED", log, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    [Xunit.Fact(DisplayName = "ConductorLoopHandoff_windows_launcher_uses_direct_process_with_explicit_log_handles")]
    public void ConductorLoopHandoffWindowsLauncherUsesDirectProcessWithExplicitLogHandles()
    {
        var commandLine = ConductorLoopHandoff.BuildWindowsProcessCommandLine(
            ["dotnet", @"C:\repo\src\Mcg.AgentOrchestrator.App.dll", "conduct", "--loop", "--watch"]);

        Assert.Contains(@"""dotnet"" ""C:\repo\src\Mcg.AgentOrchestrator.App.dll"" ""conduct"" ""--loop"" ""--watch""", commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("Start-Process", commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd.exe", commandLine, StringComparison.OrdinalIgnoreCase);

        var source = File.ReadAllText(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "src", "Mcg.AgentOrchestrator.App", "Orchestration", "ConductorLoopHandoff.cs"));
        var sharedSource = File.ReadAllText(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "src", "Mcg.AgentOrchestrator.Execution", "Processes", "HandleListProcessLauncher.cs"));
        Assert.Contains("CreateBreakawayFromJob", source, StringComparison.Ordinal);
        Assert.Contains("CreateInheritedOutputFile", source, StringComparison.Ordinal);
        Assert.Contains("UseStdHandles", sharedSource, StringComparison.Ordinal);
        Assert.Contains("bInheritHandles: true", sharedSource, StringComparison.Ordinal);
        Assert.Contains("ProcThreadAttributeHandleList", sharedSource, StringComparison.Ordinal);
        Assert.Contains("ExtendedStartupInfoPresent", source, StringComparison.Ordinal);
        Assert.Equal(0x01080600u, ConductorLoopHandoff.WindowsSuccessorCreationFlags);
        Assert.Contains("suppressionScope?.ChildCreationFlags", source, StringComparison.Ordinal);
        Assert.Contains("CreateNoWindow = 0x08000000", sharedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("WindowsCreationFlags.DetachedProcess", source, StringComparison.Ordinal);

        var jobSource = File.ReadAllText(Path.Combine(InfrastructureTestSupport.FindRepositoryRoot(), "src", "Mcg.AgentOrchestrator.Execution", "Processes", "OwnedProcessGroup.cs"));
        Assert.Contains("JobObjectLimitBreakawayOk", jobSource, StringComparison.Ordinal);
    }
}
