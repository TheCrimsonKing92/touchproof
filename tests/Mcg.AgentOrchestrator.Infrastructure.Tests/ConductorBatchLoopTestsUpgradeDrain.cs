using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
public sealed class ConductorBatchLoopTestsUpgradeDrain : ConductorBatchLoopTests
{
    public ConductorBatchLoopTestsUpgradeDrain(ITestOutputHelper output) : base(output) { }

    [Xunit.Fact]
    public void QuietLandingLogsPendingAndApplied()
    {
        var result = RunScenario([StateSchemaCompatibilityKind.Breaking], dispatches: 0, finishAfterSleeps: 0);
        AssertTransitions(result, "UpgradePending", "Applied");
        Assert.DoesNotContain("LOOP_RELAUNCH_DRAIN ", result.Output, StringComparison.Ordinal);
        Assert.True(result.HandoffStarted);
    }

    [Xunit.Fact]
    public void PendingLandingAdmitsBeforeDrainAndQuietApplies()
    {
        var result = RunScenario([StateSchemaCompatibilityKind.Breaking], dispatches: 0,
            finishAfterSleeps: 2, admitAfterLanding: true);
        Assert.True(result.AdmittedAfterLanding);
        AssertTransitions(result, "UpgradePending", "Draining", "Applied");
        Assert.Contains("elapsedSeconds=120 ", result.Transitions[2], StringComparison.Ordinal);
        Assert.True(result.HandoffStarted);
        Assert.Equal(0, result.Detached);
    }

    [Xunit.Fact]
    public void ExpiredDrainNamesEveryDispatchAndNeverDetaches()
    {
        var result = RunScenario([StateSchemaCompatibilityKind.Breaking], dispatches: 2, finishAfterSleeps: 8);
        AssertTransitions(result, "UpgradePending", "Draining", "Escalated");
        var escalation = result.Transitions[2];
        Assert.Contains("elapsedSeconds=180 ", escalation, StringComparison.Ordinal);
        Assert.Contains("active=2 liveGates=0", escalation, StringComparison.Ordinal);
        Assert.Equal(2, result.WorkerGoalIds.Count);
        var fields = ReadFields(escalation);
        Assert.Equal(result.WorkerGoalIds.Select(id => $"dispatch:{id}:1").Order(),
            fields["running"].Split(',').Order());
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH ", result.Output, StringComparison.Ordinal);
        Assert.Equal(0, result.Detached);
        Assert.True(result.HandoffStarted);
        Assert.Equal(8, result.HandoffAtSleep);
        Assert.True(result.Output.IndexOf(escalation, StringComparison.Ordinal) <
                    result.Output.IndexOf("LOOP_RELAUNCH_REBUILD ", StringComparison.Ordinal));
    }

    [Xunit.Theory]
    [Xunit.InlineData(1)]
    [Xunit.InlineData(2)]
    public void UnavailablePlanEscalatesForGateOnlyWork(int developerTasks)
    {
        var result = RunScenario(null, dispatches: 0, finishAfterSleeps: 5, gateDeveloperTasks: developerTasks);
        AssertTransitions(result, "UpgradePending", "Draining", "Escalated");
        Assert.Contains("active=0 liveGates=1", result.Transitions[2], StringComparison.Ordinal);
        Assert.Equal(Enumerable.Range(1, developerTasks).Select(number => $"gate:{result.LandingGoalId}:{number}:{result.GateAttemptId}"),
            ReadFields(result.Transitions[2])["running"].Split(','));
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH ", result.Output, StringComparison.Ordinal);
        Assert.Equal(0, result.Detached);
        Assert.True(result.HandoffStarted);
        Assert.Equal(5, result.HandoffAtSleep);
    }

    [Xunit.Fact]
    public void LandingAfterDrainRollbackStartsItsOwnUpgradeDrain()
    {
        var result = RunScenario([StateSchemaCompatibilityKind.Breaking], dispatches: 1,
            finishAfterSleeps: 8, landAfterDrainRollback: true);
        Assert.NotNull(result.ReplacementGoalId);
        Assert.Collection(result.Transitions.Select(ReadFields),
            entry => AssertState(entry, result.LandingGoalId, "UpgradePending"),
            entry => AssertState(entry, result.LandingGoalId, "Draining"),
            entry => AssertState(entry, result.LandingGoalId, "Escalated"),
            entry => AssertState(entry, result.ReplacementGoalId, "UpgradePending"),
            entry => AssertState(entry, result.ReplacementGoalId, "Draining"),
            entry => AssertState(entry, result.ReplacementGoalId, "Escalated"));
        var rollback = Assert.Single(result.Output.Split('\n').Where(line =>
            line.StartsWith("LOOP_RELAUNCH_ROLLBACK ", StringComparison.Ordinal)));
        Assert.Equal(result.LandingGoalId, ReadFields(rollback)["goal"]);
        Assert.Equal("drain", ReadFields(rollback)["phase"]);
        Assert.True(result.Output.IndexOf(rollback, StringComparison.Ordinal) <
                    result.Output.IndexOf(result.Transitions[3], StringComparison.Ordinal));
        var replacementEscalation = ReadFields(result.Transitions[5]);
        Assert.Equal("180", replacementEscalation["elapsedSeconds"]);
        Assert.Equal($"dispatch:{Assert.Single(result.WorkerGoalIds)}:1", replacementEscalation["running"]);
        Assert.DoesNotContain("LOOP_RELAUNCH_DETACH ", result.Output, StringComparison.Ordinal);
        Assert.True(result.HandoffStarted);

        static void AssertState(Dictionary<string, string> fields, string goalId, string state)
        {
            Assert.Equal(goalId, fields["goal"]);
            Assert.Equal(state, fields["state"]);
        }
    }

    [Xunit.Fact]
    public void ExpandPlanStillDetachesAtTheCapAndPersistsBeforeHandoff()
    {
        var result = RunScenario([StateSchemaCompatibilityKind.Expand], dispatches: 1, finishAfterSleeps: 8);
        Assert.Empty(result.Transitions);
        Assert.Equal(1, result.Detached);
        Assert.Equal(TimeSpan.FromMinutes(3), result.DetachAfterLanding);
        var detach = Assert.Single(result.Output.Split('\n').Where(line =>
            line.StartsWith("LOOP_RELAUNCH_DETACH ", StringComparison.Ordinal)));
        Assert.Contains("detached=1", detach, StringComparison.Ordinal);
        Assert.True(result.Output.IndexOf(detach, StringComparison.Ordinal) <
                    result.Output.IndexOf("LOOP_RELAUNCH_REBUILD ", StringComparison.Ordinal));
        Assert.True(result.HandoffStarted);
        Assert.True(result.DetachPersistedBeforeHandoff);
    }

    private static void AssertTransitions(ScenarioResult result, params string[] expectedStates)
    {
        Assert.Equal(expectedStates, result.Transitions.Select(line => ReadFields(line)["state"]));
        var outputTransitions = result.Output.Split('\n').Select(line => line.TrimEnd('\r'))
            .Where(line => line.StartsWith("LOOP_UPGRADE_DRAIN ", StringComparison.Ordinal))
            .Select(line => line[..line.LastIndexOf(" ts=", StringComparison.Ordinal)]);
        Assert.Equal(result.Transitions, outputTransitions);
        var pendingTick = ReadFields(result.Transitions[0])["tick"];
        Assert.DoesNotContain(result.Output.Split('\n'), line =>
            line.StartsWith("LOOP_RELAUNCH_DRAIN ", StringComparison.Ordinal) &&
            ReadFields(line)["tick"] == pendingTick);

        var previous = "none";
        foreach (var line in result.Transitions)
        {
            var fields = ReadFields(line);
            Assert.Equal(result.LandingGoalId, fields["goal"]);
            Assert.Equal(previous, fields["from"]);
            Assert.True(int.TryParse(fields["tick"], NumberStyles.None, CultureInfo.InvariantCulture, out var tick) && tick > 0);
            Assert.True(double.TryParse(fields["elapsedSeconds"], NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var elapsed) && elapsed >= 0);
            Assert.Equal(previous == "none" ? "true" : "false", fields["admitting"]);
            previous = fields["state"];
        }
    }

    private static Dictionary<string, string> ReadFields(string line) =>
        line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Where(field => field.Contains('=')).Select(field => field.Split('=', 2))
            .ToDictionary(field => field[0], field => field[1], StringComparer.Ordinal);

    private static ScenarioResult RunScenario(
        IReadOnlyList<StateSchemaCompatibilityKind?>? plan, int dispatches, int finishAfterSleeps,
        bool admitAfterLanding = false, int gateDeveloperTasks = 0, bool landAfterDrainRollback = false)
    {
        var root = CreateTempDirectory("upgrade-drain");
        try
        {
            var kernel = new AgentOrchestratorKernel();
            var landing = CreateVerifiedSimpleGoal(kernel, "Update conductor runtime");
            for (var index = 1; index < gateDeveloperTasks; index++)
            {
                var task = kernel.AddTask(landing.Id, AgentRole.Developer, "Additional implementation", DefaultAgents());
                PassVerification(kernel, landing, task);
            }
            kernel.SetGoalPriority(landing.Id, GoalPriority.Critical, "test", "land before queued work");
            var now = new DateTimeOffset(2026, 9, 28, 0, 0, 0, TimeSpan.Zero);
            var workers = new List<Goal>();
            void StartWorker(Goal goal)
            {
                var task = goal.Tasks.Single();
                var pid = 100 + workers.Count;
                const string command = "worker Developer";
                var dispatchRoot = Path.Combine(root, goal.Id.Value);
                kernel.RecordTaskDispatch(goal.Id, task.Id,
                    new TaskDispatchRecord("test-worker", command, dispatchRoot, now, BaseCommit: "abc123"));
                kernel.RecordTaskProcessStarted(goal.Id, task.Id, new TaskProcessRecord(
                    pid, command, dispatchRoot, Path.Combine(dispatchRoot, "out"), Path.Combine(dispatchRoot, "err"),
                    Path.Combine(dispatchRoot, "exit"), now, null, null,
                    OwnedProcessIds: [pid], ProcessIdentityStartedAt: now));
                workers.Add(goal);
            }

            for (var index = 0; index < dispatches; index++)
                StartWorker(GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), $"Worker {index}"));
            var queued = admitAfterLanding
                ? GoalLifecycleCommands.CreateAndActivateSimpleGoal(kernel, DefaultAgents(), "Queued for the landing tick")
                : null;
            var holders = new AcceptanceHolderExitFixture();
            var coordinator = gateDeveloperTasks > 0 ? new ConductorGroupedGateAttemptCoordinator(Path.Combine(root, "gates"),
                generationId: 111, isProcessAlive: pid => pid == 222, utcNow: () => now, classifyHolder: holders.Classify) : null;
            var gate = coordinator is null ? null : ConductorLiveGroupedGateCountTests.SaveAttempt(coordinator, root, "train") with
            {
                Members = [new(landing.Id.Value, "branch", "candidate", [], [], ChangeRiskTier.Behavior)]
            };
            if (gate is not null)
                ConductorGroupedGateAttemptCoordinator.Save(gate);

            DateTimeOffset? landedAt = null;
            Goal? replacement = null;
            var landedGoals = new HashSet<GoalId>();
            DateTimeOffset? detachedAt = null;
            var sleeps = 0;
            var detached = 0;
            var detachPersisted = false;
            var detachPersistedBeforeHandoff = false;
            var handoffAtSleep = -1;
            var admittedAfterLanding = false;
            var eventPath = Path.Combine(root, "events.jsonl");
            var stopPath = Path.Combine(root, "stop");
            var driver = MakeDriver(
                getFacts: goal => landedGoals.Contains(goal.Id)
                    ? new GoalLifecycleFacts(WorkspaceExists: true, IsMerged: true, IsRecorded: true, IsCleanedUp: true)
                    : new GoalLifecycleFacts(WorkspaceExists: true),
                dispatchAndStart: goal =>
                {
                    Assert.Equal(queued?.Id, goal.Id);
                    admittedAfterLanding = landedAt is not null && sleeps == 0;
                    StartWorker(goal);
                    return DispatchStartOutcome.Started();
                },
                land: goal =>
                {
                    Assert.True(goal.Id == landing.Id || goal.Id == replacement?.Id);
                    landedGoals.Add(goal.Id);
                    landedAt ??= now;
                    return new LandingResult(goal.Id.Value, goal.Id.Value[..8],
                        new LandingDecision.Promote(), "integration", true, "Landed");
                },
                getLandingFileScopes: _ => ["src/Mcg.AgentOrchestrator.App/Orchestration/ConductorBatchLoop.cs"]);
            var handoffStarted = false;
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                var summary = new ConductorBatchLoop(
                    utcNow: () => now,
                    readRelaunchDrainCap: () => null,
                    readPendingSchemaStepKinds: _ =>
                    {
                        driver._groupedGateAttempts = coordinator;
                        return plan;
                    },
                    conductEventLogWriter: new ConductEventLogWriter(eventPath, utcNow: () => now),
                    detachGoalRunningDispatches: (_, goal) =>
                    {
                        foreach (var task in goal.Tasks.Where(task => task.LastProcess is
                                     { IsRunning: true, WasGracefullyDetachedByConductor: false }))
                        {
                            kernel.RecordTaskProcessGracefullyDetached(goal.Id, task.Id,
                                task.LastProcess! with { WasGracefullyDetachedByConductor = true });
                            detached++;
                            detachedAt = now;
                        }
                    },
                    selfRelaunchEnabled: true,
                    selfRelaunch: _ =>
                    {
                        handoffAtSleep = sleeps;
                        detachPersistedBeforeHandoff = detachPersisted;
                        return ConductorLiveGroupedGateCountTests.Handoff();
                    }).Run(kernel, driver, ConductorAutonomyPolicy.Conservative, stopPath,
                    maxIterations: 20, watchInterval: TimeSpan.FromMilliseconds(1),
                    persistTick: _ => detachPersisted |= detached > 0,
                    sleepFunc: _ =>
                    {
                        now += TimeSpan.FromMinutes(1);
                        sleeps++;
                        if (landAfterDrainRollback && sleeps == 4)
                        {
                            now = landedAt!.Value + DispatchRecoveryPolicy.DefaultLiveIdleTimeout;
                            replacement = CreateVerifiedSimpleGoal(kernel, "Land another conductor update after rollback");
                            kernel.SetGoalPriority(replacement.Id, GoalPriority.Critical, "test", "land on resumed admission");
                        }
                        if (sleeps == finishAfterSleeps)
                        {
                            foreach (var worker in workers)
                                CompleteDispatchedTask(kernel, worker, worker.Tasks.Single(), now, "def456");
                            if (gate is not null)
                            {
                                File.WriteAllText(gate.ExitCodePath, "0");
                                holders.RecordExit(gate);
                            }
                        }
                        if (sleeps >= 12) File.WriteAllText(stopPath, "scenario did not hand off");
                        return false;
                    });
                handoffStarted = summary.Handoff?.Started == true;
            });

            var transitions = File.ReadLines(eventPath).Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                var detail = document.RootElement.GetProperty("detail").GetString()!;
                if (detail.StartsWith("LOOP_UPGRADE_DRAIN state=Escalated ", StringComparison.Ordinal))
                    Assert.Equal("decision", document.RootElement.GetProperty("operator").GetString());
                return detail;
            }).Where(line => line.StartsWith("LOOP_UPGRADE_DRAIN ", StringComparison.Ordinal)).ToArray();
            return new(output, transitions, landing.Id.Value, workers.Select(goal => goal.Id.Value).ToArray(),
                gate?.AttemptId, handoffStarted, handoffAtSleep, detached, detachedAt - landedAt,
                detachPersistedBeforeHandoff, admittedAfterLanding, replacement?.Id.Value);
        }
        finally
        {
            TryDeleteDirectory(root);
        }
    }

    private sealed record ScenarioResult(string Output, string[] Transitions, string LandingGoalId,
        IReadOnlyList<string> WorkerGoalIds, string? GateAttemptId, bool HandoffStarted, int HandoffAtSleep,
        int Detached, TimeSpan? DetachAfterLanding, bool DetachPersistedBeforeHandoff, bool AdmittedAfterLanding,
        string? ReplacementGoalId);
}
