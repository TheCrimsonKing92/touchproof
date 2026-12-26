using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe: all time/process probes are injected and every artifact/lease is test-owned.
public sealed class ConductorBatchLoopSelfRelaunchDrainLiveGateTests : ConductorBatchLoopTests
{
    public ConductorBatchLoopSelfRelaunchDrainLiveGateTests(ITestOutputHelper output) : base(output) { }

    [Xunit.Theory]
    [Xunit.InlineData("train", false, false)]
    [Xunit.InlineData("train", true, false)]
    [Xunit.InlineData("cohort", false, false)]
    [Xunit.InlineData("train", false, true)]
    public void LiveGate_Publication_RelaunchesOnNextPoll(
        string kind, bool publishExit, bool runningDispatch)
    {
        var result = RunScenario(kind, publishExit, runningDispatch);

        Assert.Equal(1, result.Handoffs);
        Assert.Equal(5, result.HandoffAtSleep);
        Assert.Equal(6, result.Polls);
        Assert.Equal(0, result.Admissions);
        Assert.All(result.DrainWaits, interval =>
            Assert.Equal(TimeSpan.FromSeconds(ConductorBatchLoop.WatchStopPollIntervalSeconds), interval));
        var drains = result.Output.Split(Environment.NewLine)
            .Where(line => line.Contains("LOOP_RELAUNCH_DRAIN", StringComparison.Ordinal)).ToArray();
        Assert.Equal(5, drains.Length);
        Assert.All(drains, line => Assert.Contains(
            $"active={(runningDispatch ? 1 : 0)} admitting=false liveGates=1", line, StringComparison.Ordinal));
        Assert.True(result.Output.LastIndexOf("LOOP_RELAUNCH_DRAIN", StringComparison.Ordinal) <
                    result.Output.IndexOf("LOOP_RELAUNCH_REBUILD", StringComparison.Ordinal));
        Assert.DoesNotContain("LOOP_RELAUNCH_ROLLBACK", result.Output, StringComparison.Ordinal);
        Assert.Equal(runningDispatch ? 1 : 0, result.Detached);
        if (runningDispatch)
        {
            Assert.True(result.Output.IndexOf("LOOP_RELAUNCH_DETACH", StringComparison.Ordinal) <
                        result.Output.LastIndexOf("LOOP_RELAUNCH_DRAIN", StringComparison.Ordinal));
        }
    }

    [Xunit.Fact]
    public void NeverPublishingGate_LiveIdleBound_RollsBackAndDefersRelaunch()
    {
        var result = RunScenario("train", publishExit: false, runningDispatch: false, neverPublish: true);

        Assert.Equal(0, result.Handoffs);
        var rollback = result.Output.IndexOf("LOOP_RELAUNCH_ROLLBACK", StringComparison.Ordinal);
        Assert.True(rollback >= 0, "The live-idle bound must emit the drain rollback.");
        Assert.Equal(1, CountOccurrences(result.Output, "LOOP_RELAUNCH_ROLLBACK"));
        Assert.Contains("phase=drain", result.Output, StringComparison.Ordinal);
        Assert.Contains($"within_{(int)DispatchRecoveryPolicy.DefaultLiveIdleTimeout.TotalMinutes}_minutes", result.Output, StringComparison.Ordinal);
        Assert.Equal(DispatchRecoveryPolicy.DefaultLiveIdleTimeout, result.RollbackAt);
        Assert.True(result.Admissions > 0, "The deferred relaunch must permit a tick before re-arming.");
        Assert.Contains("LOOP_RELAUNCH_DRAIN", result.Output[(rollback + 1)..], StringComparison.Ordinal);
        Assert.Contains("active=0 admitting=false liveGates=1", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_REBUILD", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void IdleGoal_FinishedPreReviewEvidence_DispatchesFollowUpBeforeHandoff()
    {
        var result = RunIdleScenario();
        var dispatch = Assert.Single(result.FollowUps);
        Assert.Equal(result.IdleGoalId, dispatch.GoalId);
        Assert.Equal(AgentRole.Reviewer, dispatch.Role);
        Assert.Equal(0, dispatch.Handoffs);
        Assert.True(dispatch.GateWasLive);
        Assert.True(result.IdleWorkerCheckpointedBeforeWait);
        Assert.Equal(1, result.Handoffs);
        var idleProgress = Assert.Single(result.Output.Split(Environment.NewLine)
            .Where(line => line.Contains("LOOP_RELAUNCH_IDLE_DISPATCH ", StringComparison.Ordinal)));
        Assert.Contains($"dispatched={result.IdleGoalId.Value[..8]}:reviewer", idleProgress, StringComparison.Ordinal);
        Assert.Contains("active=1 admitting=false liveGates=1", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void IdleGoal_PendingOperatorIntent_DefersFollowUpDuringGateOnlyDrain()
    {
        var result = RunIdleScenario(queueIdleGoalIntent: true);

        Assert.Empty(result.FollowUps);
        Assert.Equal(OperatorIntentStatus.Pending, result.IdleGoalIntentStatus);
        Assert.Equal(1, result.Handoffs);
    }

    [Xunit.Fact]
    public void IdleGoalSelection_SkipsLiveDispatchAndOwnGateGoals_AdmitsNoGate()
    {
        var result = RunIdleScenario(includeExcludedGoals: true);

        Assert.Equal(result.IdleGoalId, Assert.Single(result.GoalsWalked));
        Assert.Equal(result.IdleGoalId, Assert.Single(result.FollowUps).GoalId);
        Assert.Same(result.OriginalBusyDispatch, result.FinalBusyDispatch);
        Assert.Null(result.BusyGoalReviewerDispatch);
        Assert.Null(result.GatedGoalDispatch);
        Assert.Equal(0, result.GateAdmissions);
        Assert.Equal(2, result.StaleEvidenceAttempts.Count);
        Assert.All(result.StaleEvidenceAttempts, attempts => Assert.Equal(attempts.Finished, attempts.Latest));
        Assert.Equal(0, result.PendingFocusedEvidenceAttempts);
        Assert.Equal(1, result.Handoffs);
    }

    [Xunit.Fact]
    public void IdleGoalDispatch_DetachedAtCap_RelaunchProceeds()
    {
        var result = RunIdleScenario(detachAtCap: true);

        Assert.Equal(result.IdleGoalId, Assert.Single(result.FollowUps).GoalId);
        Assert.Equal(1, result.Handoffs);
        Assert.True(result.DetachedAtHandoff);
        Assert.Equal(TimeSpan.FromMinutes(3), result.DetachedAfter);
        Assert.Contains("detached=1 capMinutes=3 admitting=false", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("LOOP_RELAUNCH_ROLLBACK", result.Output, StringComparison.Ordinal);
    }

    [Xunit.Fact]
    public void NoIdleGoals_DrainProgressAndTimeoutUnchanged()
    {
        var result = RunScenario("train", publishExit: false, runningDispatch: false, neverPublish: true);

        Assert.DoesNotContain("LOOP_RELAUNCH_IDLE_DISPATCH", result.Output, StringComparison.Ordinal);
        var rollback = result.Output.IndexOf("LOOP_RELAUNCH_ROLLBACK", StringComparison.Ordinal);
        Assert.True(rollback >= 0);
        var drainLines = result.Output[..rollback].Split(Environment.NewLine)
            .Where(line => line.StartsWith("LOOP_RELAUNCH_DRAIN ", StringComparison.Ordinal)).ToArray();
        Assert.Equal((int)DispatchRecoveryPolicy.DefaultLiveIdleTimeout.TotalMinutes / 5, drainLines.Length);
        Assert.All(drainLines, line => Assert.Matches(
            @"^LOOP_RELAUNCH_DRAIN tick=\d+ goal=\S+ active=0 admitting=false liveGates=1 ts=\S+$", line));
        Assert.Equal(DispatchRecoveryPolicy.DefaultLiveIdleTimeout, result.RollbackAt);
        Assert.Equal(0, result.Handoffs);
    }

    private static IdleScenarioResult RunIdleScenario(
        bool includeExcludedGoals = false, bool detachAtCap = false, bool queueIdleGoalIntent = false)
    {
        var root = CreateTempDirectory("relaunch-idle-evidence");
        try
        {
            var now = DateTimeOffset.UnixEpoch;
            var stopPath = Path.Combine(root, "stop");
            const string idleGoalIntentId = "idle-goal-isolation";
            var intentStore = queueIdleGoalIntent
                ? new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), Path.Combine(root, "wake"), utcNow: () => now)
                : null;
            var holders = new AcceptanceHolderExitFixture();
            var grouped = new ConductorGroupedGateAttemptCoordinator(
                Path.Combine(root, "gates"), generationId: 111, isProcessAlive: pid => pid == 222,
                utcNow: () => now, classifyHolder: holders.Classify);
            ConductorGroupedGateAttempt? gate = null;
            var completion = new ConductorParallelAcceptanceAttemptCompletionGateForTests();
            var focused = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(root, "evidence"), TrunkBranchName.Default, utcNow: () => now, isProcessAlive: _ => true,
                attemptCompletionGateForTests: completion, acquireStableSlotLease: (_, _) => null);
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
            var landed = false;
            var drainPolls = 0;
            var waits = 0;
            var handoffs = 0;
            var gateAdmissions = 0;
            var checkpointed = false;
            var checkpointedBeforeWait = false;
            var detachedAtHandoff = false;
            TimeSpan? detachedAfter = null;
            Goal? idle = null;
            Goal? busy = null;
            Goal? gated = null;
            TaskDispatchRecord? originalBusyDispatch = null;
            var walked = new List<GoalId>();
            var followUps = new List<FollowUp>();
            var initialEvidenceContext = ConductorDriverTests.FocusedPreReviewContext("idle-drain-sha");
            var evidenceContexts = new Dictionary<GoalId, PreReviewEvidenceContext>();
            var staleEvidenceAttempts = new Dictionary<GoalId, string>();

            var driver = ConductorDriverTests.MakeDriver(
                getFacts: goal => new GoalLifecycleFacts(WorkspaceExists: true,
                    IsMerged: landed && goal.Id == landing.Id, IsRecorded: landed && goal.Id == landing.Id,
                    IsCleanedUp: landed && goal.Id == landing.Id),
                runAcceptance: _ => { if (waits > 0) gateAdmissions++; return true; },
                land: goal =>
                {
                    landed = true;
                    if (waits > 0) gateAdmissions++;
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                        new LandingDecision.Promote(), "integration", true, "Landed");
                },
                getLandingFileScopes: _ => ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"],
                focusedEvidenceAttemptCoordinator: focused,
                getPreReviewEvidenceContext: goal => evidenceContexts.GetValueOrDefault(goal.Id, initialEvidenceContext),
                runFocusedEvidence: (_, request) => ConductorDriverTests.PassingPreReviewEvidence(request),
                recordPreReviewEvidence: (goalId, taskId, receipt) => kernel.RecordPreReviewEvidence(goalId, taskId, receipt),
                dispatchAndStart: goal =>
                {
                    var reviewer = Reviewer(goal);
                    var process = ProcessFor(goal, 333);
                    kernel.RecordTaskDispatch(goal.Id, reviewer.Id,
                        new TaskDispatchRecord("test-worker", process.Command, process.WorkingDirectory, now, BaseCommit: "abc123"));
                    kernel.RecordTaskProcessStarted(goal.Id, reviewer.Id, process);
                    followUps.Add(new(goal.Id, reviewer.RequiredRole, handoffs,
                        gate is not null && grouped.ReservesCapacity(gate)));
                    return DispatchStartOutcome.Started([reviewer]);
                });
            driver._groupedGateAttempts = grouped;

            var output = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                utcNow: () => now,
                operatorIntents: intentStore is null ? null : new OperatorIntentCoordinator(intentStore, utcNow: () => now),
                readRelaunchDrainCap: () => null,
                countLiveGroupedGates: () =>
                {
                    // A fault can retry the drain before it reaches the sleep callback.
                    if (++drainPolls == 7) File.WriteAllText(stopPath, "relaunch did not hand off");
                    gate ??= OpenTrainGate();
                    return ConductorLiveGroupedGateCount.Count(grouped);
                },
                refreshGoalDispatchesBeforeAdvance: (_, goal) =>
                {
                    if (waits > 0) walked.Add(goal.Id);
                    return null;
                },
                detachGoalRunningDispatches: (_, goal) =>
                {
                    foreach (var task in goal.Tasks)
                    {
                        if (task.LastProcess is not { IsRunning: true, WasGracefullyDetachedByConductor: false } process)
                            continue;

                        kernel.RecordTaskProcessGracefullyDetached(goal.Id, task.Id,
                            process with { WasGracefullyDetachedByConductor = true });
                        detachedAfter = now - DateTimeOffset.UnixEpoch;
                    }
                },
                selfRelaunchEnabled: true,
                selfRelaunch: _ =>
                {
                    handoffs++;
                    detachedAtHandoff = idle is not null &&
                        Reviewer(idle).LastProcess is { IsRunning: true, WasGracefullyDetachedByConductor: true };
                    return ConductorLiveGroupedGateCountTests.Handoff();
                }).Run(kernel, driver, ConductorAutonomyPolicy.Permissive, stopPath,
                    persistTick: _ => checkpointed |= idle is not null && Reviewer(idle).LastProcess is { IsRunning: true },
                    maxIterations: 10, watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true,
                    sleepFunc: _ =>
                    {
                        switch (++waits)
                        {
                            case 1:
                                Assert.True(grouped.ReservesCapacity(Assert.IsType<ConductorGroupedGateAttempt>(gate)));
                                idle = StartPreReviewEvidence("Idle follow-up");
                                if (includeExcludedGoals)
                                    CreateVerifiedSimpleGoal(kernel, "Unrelated gate-ready goal");
                                break;
                            case 2:
                                Assert.Empty(followUps);
                                var idleGoalId = idle!.Id.Value;
                                var idleEvidence = completion.RequiredHandleForTests(idleGoalId);
                                idleEvidence.CompleteForTests();
                                if (intentStore is not null)
                                {
                                    Assert.True(File.Exists(idleEvidence.Attempt.ResultPath));
                                    var payload = JsonSerializer.Serialize(
                                        new GoalIsolationOperatorIntentPayload("solo", "Operator requested isolation"),
                                        OperatorIntentJson.Options);
                                    intentStore.EnqueueAsync(new OperatorIntentRecord(
                                        idleGoalIntentId, idleGoalIntentId, OperatorIntentVerbs.GoalIsolation, idleGoalId,
                                        null, payload, [], "operator", "test", "local-process", now)).GetAwaiter().GetResult();
                                }
                                if (gated is not null)
                                {
                                    completion.RequiredHandleForTests(gated.Id.Value).CompleteForTests();
                                    busy = StartPreReviewEvidence("Goal with a live dispatch");
                                    completion.RequiredHandleForTests(busy.Id.Value).CompleteForTests();
                                    var earlierTask = busy.Tasks[0];
                                    originalBusyDispatch = earlierTask.LastDispatch;
                                    Assert.NotNull(originalBusyDispatch);
                                    // Keep the Reviewer ready while another task has a live process record.
                                    kernel.RecordTaskProcessRefreshed(busy.Id, earlierTask.Id, ProcessFor(busy, 444), null);
                                    Assert.True(GoalLiveDispatchPredicate.HasLiveDispatch(busy));
                                    SupersedeFinishedEvidence("Goal with a new candidate",
                                        initialEvidenceContext with { CandidateSha = "new-idle-drain-sha" });
                                    SupersedeFinishedEvidence("Goal with a new evidence request", initialEvidenceContext with
                                    {
                                        FocusedRequest = $"Infrastructure.Tests: FullyQualifiedName~{nameof(ConductorBatchLoopSelfRelaunchDrainLiveGateTests)}",
                                        SelectedFocusedTests = initialEvidenceContext.SelectedFocusedTests.Select(test => test.Replace(
                                            nameof(ConductorDriverTests), nameof(ConductorBatchLoopSelfRelaunchDrainLiveGateTests),
                                            StringComparison.Ordinal)).ToArray()
                                    });
                                }
                                break;
                            case 3:
                                checkpointedBeforeWait = checkpointed;
                                var liveGate = Assert.IsType<ConductorGroupedGateAttempt>(gate);
                                File.WriteAllText(liveGate.ExitCodePath, "0");
                                holders.RecordExit(liveGate);
                                if (busy is not null) FinishProcess(busy, busy.Tasks[0]);
                                if (detachAtCap)
                                    now += TimeSpan.FromMinutes(3);
                                else
                                    FinishProcess(idle!, Reviewer(idle!));
                                break;
                        }
                        return false;
                    }));

            return new(output, idle!.Id, walked, followUps, checkpointedBeforeWait, gateAdmissions, handoffs,
                detachedAtHandoff, detachedAfter, originalBusyDispatch, busy?.Tasks[0].LastDispatch,
                busy is null ? null : Reviewer(busy).LastDispatch,
                gated is null ? null : Reviewer(gated).LastDispatch,
                staleEvidenceAttempts.Select(entry => (entry.Value, focused.TryReadLatest(entry.Key.Value)?.AttemptId)).ToArray(),
                completion.HeldCount, intentStore?.GetAsync(idleGoalIntentId).GetAwaiter().GetResult()?.Status);

            ConductorGroupedGateAttempt OpenTrainGate()
            {
                Assert.True(landed, "The train holds the drain after the relaunch-triggering landing.");
                if (includeExcludedGoals)
                    gated = StartPreReviewEvidence("Goal with its own gate");

                var first = gated ?? CreateVerifiedSimpleGoal(kernel, "First train member");
                var second = CreateVerifiedSimpleGoal(kernel, "Second train member");
                var mainRevision = new string('a', 40);
                var treeRevision = new string('b', 40);
                GateReadyCandidateProjection Member(Goal goal) => new(
                    goal.Id, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied, ChangeRiskTier.Behavior,
                    ConductorTransitionDecision.Auto, [$"src/{goal.Id.Value}.cs"], [], new GateReadyMergeEvidence(
                        treeRevision, mainRevision, GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected));

                var attempt = grouped.Create("train", [Member(first), Member(second)], mainRevision, treeRevision,
                    "manifest", "test-gate", root, ConductorAutonomyPolicy.Permissive) with
                {
                    OwnerProcessId = 222,
                    OwnerProcessStartedAt = now,
                    OwnerExecutablePath = "C:\\dotnet.exe"
                };
                ConductorGroupedGateAttemptCoordinator.Save(attempt);
                return attempt;
            }

            Goal StartPreReviewEvidence(string objective)
            {
                var goal = GoalLifecycleCommands.CreateAndActivateGoal(kernel, DefaultAgents(), objective);
                var reviewer = Reviewer(goal);
                foreach (var task in goal.Tasks.TakeWhile(task => task.Id != reviewer.Id))
                    PassVerification(kernel, goal, task);
                var held = Assert.IsType<ConductorAdvanceOutcome.Held>(
                    driver.AdvanceOnce(goal, ConductorAutonomyPolicy.Permissive).Outcome);
                Assert.Equal($"pre-review-evidence:{completion.RequiredHandleForTests(goal.Id.Value).Attempt.AttemptId}",
                    held.StableIdentity);
                return goal;
            }

            void SupersedeFinishedEvidence(string objective, PreReviewEvidenceContext nextContext)
            {
                var goal = StartPreReviewEvidence(objective);
                var handle = completion.RequiredHandleForTests(goal.Id.Value);
                handle.CompleteForTests();
                Assert.True(File.Exists(handle.Attempt.ResultPath));
                staleEvidenceAttempts.Add(goal.Id, handle.Attempt.AttemptId);
                evidenceContexts.Add(goal.Id, nextContext);
            }

            TaskProcessRecord ProcessFor(Goal goal, int pid) =>
                new(pid, "test-worker", root, Path.Combine(root, goal.Id.Value + ".out"),
                    Path.Combine(root, goal.Id.Value + ".err"), Path.Combine(root, goal.Id.Value + ".exit"),
                    now, null, null, OwnedProcessIds: [pid], ProcessIdentityStartedAt: now);

            void FinishProcess(Goal goal, TaskSpec task)
            {
                if (task.LastProcess is { } process)
                    kernel.RecordTaskProcessRefreshed(goal.Id, task.Id, process with { CompletedAt = now, ExitCode = 0 }, null);
            }
        }
        finally { TryDeleteDirectory(root); }
    }

    private static TaskSpec Reviewer(Goal goal) => goal.Tasks.Single(task => task.RequiredRole == AgentRole.Reviewer);

    private sealed record FollowUp(GoalId GoalId, AgentRole Role, int Handoffs, bool GateWasLive);

    private sealed record IdleScenarioResult(
        string Output, GoalId IdleGoalId, IReadOnlyList<GoalId> GoalsWalked, IReadOnlyList<FollowUp> FollowUps,
        bool IdleWorkerCheckpointedBeforeWait, int GateAdmissions, int Handoffs, bool DetachedAtHandoff,
        TimeSpan? DetachedAfter, TaskDispatchRecord? OriginalBusyDispatch, TaskDispatchRecord? FinalBusyDispatch,
        TaskDispatchRecord? BusyGoalReviewerDispatch, TaskDispatchRecord? GatedGoalDispatch,
        IReadOnlyList<(string Finished, string? Latest)> StaleEvidenceAttempts, int PendingFocusedEvidenceAttempts,
        OperatorIntentStatus? IdleGoalIntentStatus);

    private static ScenarioResult RunScenario(
        string kind, bool publishExit, bool runningDispatch, bool neverPublish = false)
    {
        var root = CreateTempDirectory("relaunch-live-gate");
        try
        {
            var stopPath = Path.Combine(root, "stop");
            var eventPath = Path.Combine(root, "events.log");
            var started = DateTimeOffset.UnixEpoch;
            var now = started;
            var holders = new AcceptanceHolderExitFixture();
            var coordinator = new ConductorGroupedGateAttemptCoordinator(
                Path.Combine(root, "attempts"), generationId: 111,
                isProcessAlive: pid => pid == 222, utcNow: () => now,
                classifyHolder: holders.Classify);
            var attempt = ConductorLiveGroupedGateCountTests.SaveAttempt(coordinator, root, kind);
            var kernel = new AgentOrchestratorKernel();
            CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
            if (runningDispatch)
            {
                var worker = GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Existing worker");
                var task = worker.Tasks.Single();
                const string command = "worker Developer";
                kernel.RecordTaskDispatch(worker.Id, task.Id,
                    new TaskDispatchRecord("test-worker", command, root, now, BaseCommit: "abc123"));
                kernel.RecordTaskProcessStarted(worker.Id, task.Id, new TaskProcessRecord(
                    111, command, root, Path.Combine(root, "out"), Path.Combine(root, "err"),
                    Path.Combine(root, "exit"), now, null, null,
                    OwnedProcessIds: [111], ProcessIdentityStartedAt: now));
            }
            var admissions = 0;
            var driver = ConductorLiveGroupedGateCountTests.LandingDriver(() => admissions++);
            var polls = 0;
            var sleeps = 0;
            var handoffs = 0;
            var handoffAtSleep = -1;
            var detached = 0;
            var drainWaits = new List<TimeSpan>();
            TimeSpan? rollbackAt = null;
            var output = AsyncLocalConsoleRouter.Capture(() => new ConductorBatchLoop(
                utcNow: () => now,
                readRelaunchDrainCap: () => null,
                conductEventLogWriter: new ConductEventLogWriter(eventPath, utcNow: () => now),
                countLiveGroupedGates: () =>
                {
                    if (++polls == 1)
                        GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Queued during drain");
                    return ConductorLiveGroupedGateCount.Count(coordinator);
                },
                detachGoalRunningDispatches: (_, goal) =>
                {
                    foreach (var task in goal.Tasks.Where(task => task.LastProcess is
                                 { IsRunning: true, WasGracefullyDetachedByConductor: false }))
                    {
                        kernel.RecordTaskProcessGracefullyDetached(goal.Id, task.Id,
                            task.LastProcess! with { WasGracefullyDetachedByConductor = true });
                        detached++;
                    }
                },
                selfRelaunchEnabled: true,
                selfRelaunch: _ =>
                {
                    handoffs++;
                    handoffAtSleep = sleeps;
                    return ConductorLiveGroupedGateCountTests.Handoff();
                }).Run(kernel, driver, ConductorAutonomyPolicy.Conservative, stopPath,
                    maxIterations: 10, watchInterval: TimeSpan.FromSeconds(1), keepAliveWhenIdle: true,
                    sleepFunc: interval =>
                    {
                        sleeps++;
                        var events = File.ReadAllText(eventPath);
                        var rollback = events.IndexOf("LOOP_RELAUNCH_ROLLBACK", StringComparison.Ordinal);
                        if (rollback >= 0)
                        {
                            rollbackAt ??= now - started;
                            if (events.IndexOf("LOOP_RELAUNCH_DRAIN", rollback, StringComparison.Ordinal) >= 0)
                                File.WriteAllText(stopPath, "stop after deferred drain re-arms");
                        }
                        if (rollback < 0) drainWaits.Add(interval);
                        now += TimeSpan.FromMinutes(neverPublish ? 5 : 1);
                        if (!neverPublish && sleeps == 5)
                        {
                            File.WriteAllText(publishExit ? attempt.ExitCodePath : attempt.ResultPath,
                                publishExit ? "0" : "{\"Verdict\":\"passed\"}");
                            holders.RecordExit(attempt);
                        }
                        // A broken hold/defer path must fail instead of leaving the acceptance host hung.
                        if (sleeps >= 20) File.WriteAllText(stopPath, "deferred drain did not re-arm");
                        return false;
                    }));
            return new(output, handoffs, handoffAtSleep, polls, detached, rollbackAt, admissions, drainWaits);
        }
        finally { TryDeleteDirectory(root); }
    }

    private sealed record ScenarioResult(
        string Output, int Handoffs, int HandoffAtSleep, int Polls, int Detached, TimeSpan? RollbackAt,
        int Admissions, IReadOnlyList<TimeSpan> DrainWaits);
}
