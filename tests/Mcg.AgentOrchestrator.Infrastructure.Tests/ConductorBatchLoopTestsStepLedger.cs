using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.DotnetBuildSlots)]
[LiveTreeStructural]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsStepLedger(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void Sweep_ProgramHealth_ReportsCpuAsLastStepWithinPhaseBudget()
    {
        Assert.Equal(new[] { "kernel-reload", "refresh-dispatches", "parked-reloads", "terminal-sweep-run",
            "owned-root-reap", "owned-root-build-roots", "owned-root-temp-janitor", "owned-root-orphan-fixtures",
            "registered-run-roots",
            "reconcile-remediation", "host-health", "maintenance", "state-log-check",
            "failure-clusters", "remote-git-mirror", "goal-refinement", "capability-health", "program-health" }, ConductorTickStepLedger.SweepNames);
        var (kernel, _) = SimpleGoal();
        var cpu = TimeSpan.Zero;
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            ConductorTickStepLedger.Measure("program-health", () => cpu += TimeSpan.FromMilliseconds(4));
            return null;
        }, processCpuTime: () => cpu);
        var tick = OneTick(loop, kernel, MakeDriver());
        var sweep = Phase(tick, "sweep");
        Assert.Contains(",program-health:4:1", sweep);
        Assert.EndsWith(" cpu_ms=4", sweep);
        AssertBound(sweep, "sweep_steps");
    }

    [Xunit.Fact(DisplayName = "Early intent and prewalk steps stay within their injected CPU phases")]
    public void PrewalkReportsInjectedStepCpu()
    {
        var root = CreateTempDirectory("mcg-step-ledger");
        try
        {
            var (kernel, _) = SimpleGoal();
            var cpu = TimeSpan.Zero;
            var advances = new Dictionary<string, int>
            {
                ["retire-until-goal-lessons"] = 11, ["workspace-intents"] = 13, ["steward"] = 17,
                ["author"] = 19, ["store-evidence"] = 23, ["judge-panel"] = 29,
                ["board-fill"] = 31, ["operator-intent-list"] = 37, ["eligibility"] = 41,
                ["attempt-census"] = 0, ["attempt-reconcile"] = 0, ["grouped-admission-prep"] = 0,
                ["candidate-supersession"] = 43,
                ["prep-train-reconcile"] = 0, ["prep-projection"] = 0,
                ["prep-census"] = 0, ["prep-plan-receipt"] = 0, ["prep-cohort-members"] = 0,
                ["prep-obligation-filter"] = 0, ["prep-merge-conflict"] = 0,
                ["prep-train-receipts"] = 0, ["prep-oldest-waiter"] = 0,
                ["prep-retry-priority"] = 0, ["prep-probe-backoff"] = 0,
                ["merge-train"] = 0, ["pair-cohort"] = 0, ["solo-admission"] = 0,
                ["activation-probe-record"] = 0, ["priority-order"] = 0, ["hold-cohort-members"] = 0,
                ["hold-lone-ready"] = 0, ["priority-guard"] = 0, ["deferral-summary"] = 0,
                ["admission-pre-batch"] = 0, ["begin-tick"] = 0
            };
            var observed = new List<string>();
            var store = new SqliteOperatorIntentStore(Path.Combine(root, "intents.db"), Path.Combine(root, "logs"));
            var loop = new ConductorBatchLoop(operatorIntents: new OperatorIntentCoordinator(store), processCpuTime: () => cpu)
                .WithStepProbe(name => { observed.Add(name); cpu += TimeSpan.FromMilliseconds(advances.GetValueOrDefault(name)); });

            var tick = OneTick(loop, kernel, MakeDriver());

            var line = Phase(tick, "prewalk");
            Assert.Contains("prewalk_steps=retire-until-goal-lessons:11:1,workspace-intents:13:1,steward:17:1,author:19:1,store-evidence:23:1,judge-panel:29:1,board-fill:31:1,eligibility:41:1", line);
            var intentLine = Phase(tick, "operator-intent");
            Assert.Contains("operator_intent_steps=operator-intent-list:37:1", intentLine);
            Assert.EndsWith(" cpu_ms=37", intentLine);
            AssertBound(intentLine, "operator_intent_steps");
            // The 37 ms capture belongs to the early phase: 221 - 37 = 184 ms.
            Assert.EndsWith(" cpu_ms=184", line);
            var admissionLine = Phase(tick, "acceptance-admission");
            Assert.Matches(@"candidate-supersession:\d+:43:1(?:,| )", admissionLine);
            Assert.EndsWith(" cpu_ms=43", admissionLine);
            // Emission order differs from call order; instrumentation cannot reorder calls.
            // Supersession follows fresh grouped preparation and precedes priority handling and admission.
            // Measure probes run after their actions, so nested driver steps precede their parents.
            Assert.Equal(new[] { "operator-intent-list", "retire-until-goal-lessons", "steward", "author", "store-evidence", "judge-panel", "board-fill", "workspace-intents", "eligibility", "admission-pre-batch", "admission-pre-batch", "admission-pre-batch", "begin-tick", "attempt-census", "activation-probe-record", "attempt-reconcile", "prep-train-reconcile", "prep-projection", "prep-census", "prep-plan-receipt", "prep-cohort-members", "prep-obligation-filter", "prep-merge-conflict", "prep-train-receipts", "prep-oldest-waiter", "prep-probe-backoff", "grouped-admission-prep", "candidate-supersession", "priority-order", "merge-train", "pair-cohort", "hold-cohort-members", "hold-lone-ready", "solo-admission", "priority-guard", "deferral-summary", "begin-tick", "walk-intent-checkpoint", "walk-running-refresh", "walk-projection-invalidate", "walk-hold-lifecycle-reconcile", "walk-hold-lifecycle-facts", "walk-hold-entry-holds", "walk-hold-lifecycle-entry", "walk-hold-recovery-routing", "walk-hold-deferred-no-change", "walk-hold-entry-gates", "walk-advance", "walk-held-goal", "walk-outcome-capacity", "walk-disposition", "walk-policy-decision", "walk-projection-invalidate" }, observed);
            AssertBound(line, "prewalk_steps");
        }
        finally { TryDeleteDirectory(root); }
    }

    [Xunit.Fact(DisplayName = "Sweep reports twelve exclusive CPU steps including nested owned root reap")]
    public void SweepReportsExclusiveInjectedStepCpu()
    {
        var (kernel, _) = SimpleGoal();
        var cpu = TimeSpan.Zero;
        var sweepNames = new[] { "kernel-reload", "refresh-dispatches", "parked-reloads", "terminal-sweep-run", "owned-root-reap", "reconcile-remediation", "host-health", "maintenance", "state-log-check", "failure-clusters", "remote-git-mirror", "goal-refinement" };
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            foreach (var name in sweepNames.Where(name => name != "owned-root-reap"))
                ConductorTickStepLedger.Measure(name, () =>
                {
                    if (name == "terminal-sweep-run")
                        ConductorTickStepLedger.Measure("owned-root-reap", () => cpu += TimeSpan.FromMilliseconds(7));
                    cpu += TimeSpan.FromMilliseconds(3);
                });
            cpu += TimeSpan.FromMilliseconds(5);
            return null;
        }, processCpuTime: () => cpu);

        var tick = OneTick(loop, kernel, MakeDriver());

        var sweep = Phase(tick, "sweep");
        Assert.Contains("sweep_steps=kernel-reload:3:1,refresh-dispatches:3:1,parked-reloads:3:1,terminal-sweep-run:3:1,owned-root-reap:7:1,owned-root-build-roots:0:0,owned-root-temp-janitor:0:0,owned-root-orphan-fixtures:0:0,reconcile-remediation:3:1,host-health:3:1,maintenance:3:1,state-log-check:3:1,failure-clusters:3:1,remote-git-mirror:3:1,goal-refinement:3:1", sweep);
        Assert.EndsWith(" cpu_ms=45", sweep);
        AssertBound(sweep, "sweep_steps");
        AssertBound(Phase(tick, "prewalk"), "prewalk_steps");
    }

    [Fact]
    public void OwnedRootReapReportsOwnPlusSubStepsWithoutDoubleCountingPartition()
    {
        var (kernel, _) = SimpleGoal();
        var cpu = TimeSpan.Zero;
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            ConductorTickStepLedger.Measure("owned-root-reap", () =>
            {
                cpu += TimeSpan.FromMilliseconds(5.5);
                ConductorTickStepLedger.Measure("owned-root-build-roots", () => cpu += TimeSpan.FromMilliseconds(7.5));
                ConductorTickStepLedger.Measure("owned-root-temp-janitor", () => cpu += TimeSpan.FromMilliseconds(11));
                ConductorTickStepLedger.Measure("owned-root-orphan-fixtures", () => cpu += TimeSpan.FromMilliseconds(13));
            });
            return null;
        }, processCpuTime: () => cpu);

        var tick = OneTick(loop, kernel, MakeDriver());
        var sweep = Phase(tick, "sweep");

        Assert.Contains(" owned_root_reap_steps=own:5:1,owned-root-build-roots:7:1,owned-root-temp-janitor:11:1,owned-root-orphan-fixtures:13:1,registered-run-roots:0:0 ", sweep);
        Assert.EndsWith(" cpu_ms=37", sweep);
        var partition = Regex.Match(sweep, @" sweep_steps=(\S+)").Groups[1].Value.Split(',');
        Assert.Contains("owned-root-reap:37:1", partition);
        Assert.DoesNotContain(partition, entry => entry.StartsWith("owned-root-", StringComparison.Ordinal)
            && !entry.StartsWith("owned-root-reap:", StringComparison.Ordinal));
        Assert.Equal(37L, partition.Sum(entry => long.Parse(entry.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture)));

        var root = CreateTempDirectory("mcg-owned-root-ledger");
        try
        {
            var path = Path.Combine(root, ConductEventLogWriter.CurrentFileName);
            var log = new ConductEventLogWriter(path);
            var legacyAt = DateTimeOffset.UnixEpoch;
            var sweepAt = legacyAt.AddSeconds(1);
            log.Append("phase-timing", null,
                "PHASE_TIMING tick=0 phase=sweep sweep_steps=owned-root-reap:2:1,owned-root-build-roots:3:1," +
                "owned-root-temp-janitor:4:1,owned-root-orphan-fixtures:5:1",
                legacyAt);
            log.Append("phase-timing", null, sweep, sweepAt);

            var observations = TickStepLedgerReader.Read(path, earliest: legacyAt);
            TickStepObservation[] expected =
            [
                new(legacyAt, 0, "owned-root-reap", 2),
                new(legacyAt, 0, "owned-root-build-roots", 3),
                new(legacyAt, 0, "owned-root-temp-janitor", 4),
                new(legacyAt, 0, "owned-root-orphan-fixtures", 5),
                new(sweepAt, tick.Tick, "owned-root-reap", 37),
                new(sweepAt, tick.Tick, "owned-root-build-roots", 7),
                new(sweepAt, tick.Tick, "owned-root-temp-janitor", 11),
                new(sweepAt, tick.Tick, "owned-root-orphan-fixtures", 13)
            ];
            Assert.Equal(expected,
                observations.Where(observation => observation.Step.StartsWith("owned-root-", StringComparison.Ordinal)));
            Assert.DoesNotContain(observations, observation => observation.Step == "own");
        }
        finally { TryDeleteDirectory(root); }
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 0)]
    public void RegisteredRunRootsAreMeasuredWithoutSelectedGoalRoots(bool establishBaseline, int expectedMilliseconds)
    {
        var (kernel, _) = SimpleGoal();
        var cpu = TimeSpan.Zero;
        var root = CreateTempDirectory("mcg-registered-run-roots-ledger");
        try
        {
            var dbPath = Path.Combine(root, "state.db");
            StateDbMigrations.EnsureUpToDate(dbPath);
            var storage = new DotnetBuildStorageRoot(Path.Combine(root, "storage"));
            var state = new TerminalGoalSweep.OwnedRootSweepState
            {
                RunRootDirectories = new MeasuredRunRootDirectories(() => cpu += TimeSpan.FromMilliseconds(7))
            };
            var goalRootsExamined = -1;
            if (establishBaseline)
            {
                Reap();
                cpu = TimeSpan.Zero;
            }
            var loop = new ConductorBatchLoop(measuredSweep: _ =>
            {
                ConductorTickStepLedger.Measure("owned-root-reap", Reap);
                return null;
            }, processCpuTime: () => cpu);

            var sweep = Phase(OneTick(loop, kernel, MakeDriver()), "sweep");

            Assert.Equal(0, goalRootsExamined);
            Assert.Contains(" owned_root_reap_steps=own:0:1,owned-root-build-roots:0:0,", sweep);
            Assert.Contains($",registered-run-roots:{expectedMilliseconds}:1 ", sweep);
            var partition = Regex.Match(sweep, @" sweep_steps=(\S+)").Groups[1].Value.Split(',');
            Assert.Contains($"owned-root-reap:{expectedMilliseconds}:1", partition);
            Assert.DoesNotContain(partition, entry => entry.StartsWith("registered-run-roots:", StringComparison.Ordinal));
            AssertBound(sweep, "sweep_steps");

            void Reap()
            {
                var result = TerminalGoalSweep.ReapOwnedBuildRoots(dbPath, reclaimGoalRoots: false,
                    tempRoot: Path.Combine(root, "temp"), sweepState: state, storageRoot: storage,
                    orchestratorTempParent: Path.Combine(root, "orchestrator-temp"));
                goalRootsExamined = result.GoalRootsExamined;
            }
        }
        finally { TryDeleteDirectory(root); }
    }

    [Fact]
    public void OwnedRootReapWithExitWatchIncludesOwnTimeAndAllSubSteps()
    {
        var (kernel, _) = SimpleGoal();
        using var fixture = new GoalBuildRootFixture();
        var owner = new TempArtifactOwner(1001, fixture.Now.GetUtcNow());
        var tempRoot = Path.Combine(fixture.Repo, "temp");
        var tempParent = Path.Combine(fixture.Repo, "janitor");
        new TempArtifactOwnerLedger(tempParent).RecordCreated(TempArtifactKind.Capture,
            Path.Combine(tempRoot, $"mcg-acc-{Guid.NewGuid():N}.out"), owner);
        var watcher = new GoalBuildRootChangeTriggerTests.OwnerExitWatchProbe();
        using var exits = new OwnerExitWatchSet(watcher);
        var cpu = TimeSpan.Zero;
        var state = new TerminalGoalSweep.OwnedRootSweepState
        {
            TempArtifactOwnerExits = exits,
            RunRootDirectories = new MeasuredRunRootDirectories(() => cpu += TimeSpan.FromMilliseconds(7))
        };
        var loop = new ConductorBatchLoop(measuredSweep: _ =>
        {
            ConductorTickStepLedger.Measure("owned-root-reap", () =>
            {
                cpu += TimeSpan.FromMilliseconds(5);
                TerminalGoalSweep.ReapOwnedBuildRoots(fixture.Db, reclaimGoalRoots: false,
                    tempRoot: tempRoot, clock: fixture.Now, sweepState: state, storageRoot: fixture.Storage,
                    orchestratorTempParent: tempParent, inspectGoalOwner: (pid, start) =>
                    {
                        Assert.Equal(owner, new TempArtifactOwner(pid, start!.Value));
                        cpu += TimeSpan.FromMilliseconds(11);
                        return new(TerminalBuildRootOwnerLiveness.Live, "fixture owner live");
                    });
            });
            return null;
        }, processCpuTime: () => cpu);

        var sweep = Phase(OneTick(loop, kernel, MakeDriver()), "sweep");

        Assert.Equal(owner.StartedAt, Assert.Single(watcher.Subscriptions).Owner.StartedAt);
        Assert.Contains(" owned_root_reap_steps=own:5:1,owned-root-build-roots:0:0," +
            "owned-root-temp-janitor:11:1,owned-root-orphan-fixtures:0:1,registered-run-roots:7:1 ", sweep);
        var partition = Regex.Match(sweep, @" sweep_steps=(\S+)").Groups[1].Value.Split(',');
        Assert.Contains("owned-root-reap:23:1", partition);
    }

    private sealed class MeasuredRunRootDirectories(Action onEnumerate) : IOwnedRunRootDirectoryEnumerator
    {
        public OwnedRunRootDirectoryPage EnumerateBuildRoots(string storageRoot, int afterIndex, int maxRoots)
        {
            onEnumerate();
            return new([], 0);
        }
    }

    [Xunit.Fact(DisplayName = "Uncalled steps are zero filled and ledger restores on loop exit")]
    public void UncalledStepsAndLoopExit()
    {
        const int expectedProbeCalls = 52;
        var ledger = new ConductorTickStepLedger(() => TimeSpan.Zero);
        Assert.Contains("candidate-supersession:0:0:0", ledger.FormatAdmission(TimeSpan.Zero));
        var (kernel, _) = SimpleGoal();
        var probeCalls = 0;
        var loop = new ConductorBatchLoop(processCpuTime: () => TimeSpan.Zero).WithStepProbe(_ => probeCalls++);
        var tick = OneTick(loop, kernel, MakeDriver());

        Assert.DoesNotContain("operator-intent-list", Phase(tick, "prewalk"));
        Assert.DoesNotContain(tick.ProgressLines!, line => line.Contains("phase=operator-intent ", StringComparison.Ordinal));
        Assert.Contains("sweep_steps=kernel-reload:0:0,refresh-dispatches:0:0,parked-reloads:0:0,terminal-sweep-run:0:0,owned-root-reap:0:0,owned-root-build-roots:0:0,owned-root-temp-janitor:0:0,owned-root-orphan-fixtures:0:0,reconcile-remediation:0:0,host-health:0:0,maintenance:0:0,state-log-check:0:0,failure-clusters:0:0,remote-git-mirror:0:0,goal-refinement:0:0", Phase(tick, "sweep"));
        Assert.Matches(@"candidate-supersession:\d+:0:1(?:,| )", Phase(tick, "acceptance-admission"));
        Assert.Equal(expectedProbeCalls, probeCalls);
        var outsideCalls = 0;
        ConductorTickStepLedger.Measure("candidate-supersession", () => outsideCalls++);
        Assert.Equal(1, outsideCalls);
        Assert.Equal(expectedProbeCalls, probeCalls);
    }

    [Xunit.Fact(DisplayName = "Repeated fractional CPU samples truncate after accumulation and reset each tick")]
    public void FractionalCpuAccumulatesAndResets()
    {
        var cpu = TimeSpan.Zero;
        var first = new ConductorTickStepLedger(() => cpu);
        using (first.Activate())
            for (var i = 0; i < 3; i++)
                ConductorTickStepLedger.Measure("eligibility", () => cpu += TimeSpan.FromTicks(6000));
        Assert.EndsWith("eligibility:1:3", first.FormatSteps(ConductorTickStepLedger.PrewalkNames));
        var second = new ConductorTickStepLedger(() => cpu);
        using (second.Activate())
            ConductorTickStepLedger.Measure("eligibility", () => cpu += TimeSpan.FromTicks(6000));
        Assert.EndsWith("eligibility:0:1", second.FormatSteps(ConductorTickStepLedger.PrewalkNames));
    }

    [Xunit.Fact(DisplayName = "Failed step runs once and records CPU while preserving the thrown exception")]
    public void FailedStepPreservesException()
    {
        var cpu = TimeSpan.Zero;
        var ledger = new ConductorTickStepLedger(() => cpu);
        var failure = new InvalidOperationException("step failed");
        var calls = 0;
        using (ledger.Activate())
        {
            var thrown = Assert.Throws<InvalidOperationException>(() => ConductorTickStepLedger.Measure("author", () =>
            {
                calls++;
                cpu += TimeSpan.FromMilliseconds(9);
                throw failure;
            }));
            Assert.Same(failure, thrown);
        }
        Assert.Equal(1, calls);
        Assert.Contains("author:9:1", ledger.FormatSteps(ConductorTickStepLedger.PrewalkNames));
    }

    internal static ConductorDriver FixtureDriver() => MakeDriver();

    internal static BatchTickSummary OneTick(ConductorBatchLoop loop, AgentOrchestratorKernel kernel, ConductorDriver driver)
    {
        BatchTickSummary? captured = null;
        loop.Run(kernel, driver, ConductorAutonomyPolicy.Conservative, NoStopPath(), maxIterations: 1, onTick: tick => captured = tick);
        return Assert.IsType<BatchTickSummary>(captured);
    }

    internal static string Phase(BatchTickSummary tick, string phase) => Regex.Replace(
        Assert.Single(tick.ProgressLines!, line => line.StartsWith($"PHASE_TIMING tick={tick.Tick} phase={phase} ", StringComparison.Ordinal)), @" ts=\S+$", "");

    private static void AssertBound(string line, string token)
    {
        var values = Regex.Match(line, token + @"=(\S+)").Groups[1].Value;
        Assert.NotEmpty(values);
        var sum = values.Split(',').Sum(entry => long.Parse(entry.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var total = long.Parse(Regex.Match(line, @" cpu_ms=(\d+)$").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(sum <= total, $"Step sum {sum} exceeds phase CPU {total}: {line}");
    }
}
