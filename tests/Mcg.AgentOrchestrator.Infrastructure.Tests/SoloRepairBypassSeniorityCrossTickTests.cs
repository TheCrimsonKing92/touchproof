using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests.ConductorCrossTickTests;

[Xunit.Trait("Category", "CrossTick")]
public sealed class SoloRepairBypassSeniorityCrossTickTests
{
    private const string Bypass = "reason=parallel-acceptance-stalled-oldest-bypass";
    private const string Held = "result=held reason=solo-baseline-repair-seniority-held";
    private const string Expired = "result=expired reason=solo-baseline-repair-seniority-expired";
    private const string Released = "result=released reason=solo-baseline-repair-seniority-released";

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SeniorRecheckLaunchesThroughReservedSlotByNextTick()
    {
        await using var scenario = new Scenario();
        var limit = ConductorAutonomyPolicy.Conservative.MaxConcurrentSoloRepairChecks;
        var (attempts, launches) = scenario.HoldSharedRepairChecks(limit);
        Assert.Equal(limit, attempts.CountLiveAttempts());
        Assert.Equal(limit, launches.Count);

        scenario.StartProtection();

        var launch = Assert.Single(launches.Skip(limit));
        Assert.Equal(Scenario.Branch(scenario.Oldest.Id), launch.Request.Finding.Candidate);
        Assert.Equal(SoloBaselineRepairStore.ValidationKey(launch.Request.Finding, launch.Request.CheckoutSha), launch.Request.Key);
        Assert.InRange(launch.Tick, scenario.SeniorityRecordedTick,
            scenario.SeniorityRecordedTick + Math.Min(1, ConductorBatchLoop.SoloRepairBypassSeniorityMaxTicks));
        Assert.Equal(limit + 1, attempts.CountLiveAttempts());
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SuppressesAnotherBypassAcrossThreeMainMoves()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();

        for (var age = 2; age <= 4; age++)
            AssertProtected(scenario.MoveMainAndTick(), scenario.Oldest, newer, age);

        scenario.PassRecheck();
        var buildable = scenario.Tick();
        Assert.Equal([Prefix(scenario.Oldest), Prefix(newer)], StartedGoals(buildable));
        AssertNoBypass(buildable);
        Assert.Equal(scenario.Main, scenario.Attempts.RequiredHandleForTests(scenario.Oldest).Attempt.MainHeadSha);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task AdmitsOnFirstBuildableTickAtSixTickBound()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();
        Assert.Equal(6, ConductorBatchLoop.SoloRepairBypassSeniorityMaxTicks);

        for (var age = 2; age <= 5; age++)
            AssertProtected(scenario.MoveMainAndTick(), scenario.Oldest, newer, age);

        scenario.PassRecheck();
        var deadline = scenario.Tick();
        Assert.Equal(Prefix(scenario.Oldest), StartedGoals(deadline)[0]);
        Assert.Contains(deadline, line => IsAdmission(line, $"{Released} cause=admitted senior={Prefix(scenario.Oldest)} age=6/6"));
        Assert.DoesNotContain(deadline, line => IsAdmission(line, Expired));
        AssertNoBypass(deadline);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ExpiryRestoresTheStalledOldestBypassDuringTheDeadlineTick()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();
        for (var age = 2; age <= 5; age++)
            AssertProtected(scenario.MoveMainAndTick(), scenario.Oldest, newer, age);

        var deadline = scenario.MoveMainAndTick();
        var expiry = Array.FindIndex(deadline, line => IsAdmission(line, $"{Expired} senior={Prefix(scenario.Oldest)} age=6/6"));
        var bypass = Array.FindIndex(deadline, line => IsAdmission(line, $"{Bypass} goal={Prefix(newer)} bypassedOldest={Prefix(scenario.Oldest)}"));
        Assert.True(expiry >= 0 && bypass > expiry, "The expiry must precede the restored bypass on the deadline tick.");
        Assert.Equal([Prefix(newer)], StartedGoals(deadline));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ReleasesOnAdmissionAndAllowsALaterStalledOldestBypass()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();
        scenario.Kernel.CancelGoal(newer.Id, "Use a fresh queue after admission.");
        scenario.PassRecheck();

        var admitted = scenario.Tick();
        Assert.Equal([Prefix(scenario.Oldest)], StartedGoals(admitted));
        Assert.Contains(admitted, line => IsAdmission(line, $"{Released} cause=admitted senior={Prefix(scenario.Oldest)} age=2/6"));
        scenario.Attempts.RequiredHandleForTests(scenario.Oldest).CompleteForTests();
        scenario.Tick();
        scenario.AssertLaterWaiterCanBeBypassed();
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ReleasesOnLossOfEligibilityAndAllowsALaterStalledOldestBypass()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();
        scenario.Kernel.CancelGoal(newer.Id, "Use a fresh queue after cancellation.");
        scenario.Kernel.CancelGoal(scenario.Oldest.Id, "Stop waiting for the re-check.");

        var firstLaterTick = scenario.AssertLaterWaiterCanBeBypassed();
        Assert.Contains(firstLaterTick, line => IsAdmission(line,
            $"{Released} cause=goal-no-longer-verified-eligible senior={Prefix(scenario.Oldest)} age=2/6"));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task ClearsSeniorityOnAnEmptyOperatorIntentTick()
    {
        await using var scenario = new Scenario(enableOperatorIntents: true);
        var newer = scenario.StartProtection();
        scenario.Kernel.ParkGoal(newer.Id, "Leave only the senior goal eligible.");
        scenario.Kernel.ParkGoal(scenario.Oldest.Id, "Pause the last eligible goal.");
        var intents = Assert.IsType<SqliteOperatorIntentStore>(scenario.Intents);
        var intent = new OperatorIntentRecord(
            "parked-goal-retry", "parked-goal-retry", OperatorIntentVerbs.Retry,
            scenario.Oldest.Id.Value, TaskId.New().Value,
            JsonSerializer.Serialize(new RetryOperatorIntentPayload("invalid task", null,
                RetryCause: RetryCause.ContractClarification), OperatorIntentJson.Options),
            [], "operator", "test", "test", scenario.UtcNow);
        await intents.EnqueueAsync(intent);

        var emptyTick = scenario.Tick();
        Assert.Equal(OperatorIntentStatus.Rejected, (await intents.GetAsync(intent.Id))!.Status);
        Assert.Empty(StartedGoals(emptyTick));
        Assert.Contains(emptyTick, line => IsAdmission(line,
            $"{Released} cause=goal-no-longer-verified-eligible senior={Prefix(scenario.Oldest)} age=2/6"));

        scenario.Kernel.UnparkGoal(scenario.Oldest.Id, "Resume the retained-finding re-check.");
        Assert.Equal(GoalStatus.Verified, scenario.Oldest.Status);
        var ready = scenario.NewWaiter();
        scenario.SeedPassedReceipt(ready);

        var resumed = scenario.Tick();
        Assert.Contains(resumed, line => IsAdmission(line, $"result=replayed goal={Prefix(ready)}"));
        Assert.Equal(GoalStatus.Completed, ready.Status);
        Assert.DoesNotContain(resumed, line => IsAdmission(line, Held));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task AgesDuringTicksWithNewAdmissionSuppressed()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();

        for (var age = 2; age <= 6; age++)
        {
            var blocked = scenario.TickWithFleetHold();
            Assert.Empty(StartedGoals(blocked));
            Assert.Equal(age == 6, blocked.Any(line => IsAdmission(line, $"{Expired} senior={Prefix(scenario.Oldest)} age=6/6")));
        }

        var resumed = scenario.Tick();
        Assert.Equal([Prefix(newer)], StartedGoals(resumed));
        Assert.DoesNotContain(resumed, line => IsAdmission(line, Held));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task HoldsReconciledSoloReceiptReplayUntilSeniorityClears()
    {
        await using var scenario = new Scenario();
        var newer = scenario.StartProtection();
        scenario.SeedPassedReceipt(newer);

        var protectedTick = scenario.Tick();
        AssertProtected(protectedTick, scenario.Oldest, newer, age: 2);
        Assert.Equal(GoalStatus.Verified, newer.Status);
        Assert.DoesNotContain(protectedTick, line => IsAdmission(line, $"result=replayed goal={Prefix(newer)}"));

        scenario.Kernel.CancelGoal(scenario.Oldest.Id, "Release the protected solo turn.");
        var released = scenario.Tick();
        Assert.Contains(released, line => IsAdmission(line, $"result=replayed goal={Prefix(newer)}"));
        Assert.Equal(GoalStatus.Completed, newer.Status);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task DeadlineTickHonorsOperatorBlockerOnDeferredPassedReceipt()
    {
        await using var scenario = new Scenario(enableReceiptJournal: true);
        var newer = scenario.StartProtection();
        var pass = scenario.SeedPassedReceipt(newer, requiresOperatorEvidence: true);

        for (var age = 2; age < 6; age++)
            AssertProtected(scenario.MoveMainAndTick(), scenario.Oldest, newer, age);

        var deadline = scenario.MoveMainAndTick();
        Assert.NotEqual(pass.MainHeadSha, scenario.Main);
        var expiry = Array.FindIndex(deadline, line => IsAdmission(line, $"{Expired} senior={Prefix(scenario.Oldest)} age=6/6"));
        var deferred = Array.FindIndex(deadline, line => IsAdmission(line,
            $"result=held reason=operator-prelanding-repeat-gate goal={Prefix(newer)} gatesLaunched=0"));
        Assert.True(expiry >= 0 && deferred > expiry, "The deadline tick must honor the operator hold after seniority expires.");
        Assert.Empty(StartedGoals(deadline));
        Assert.Equal(GoalStatus.Verified, newer.Status);
        Assert.Equal(pass.AttemptId, scenario.Attempts.AttemptCoordinator.TryReadLatest(newer.Id.Value)?.AttemptId);
        var deferral = Assert.Single(GoalOperationJournal.Read(scenario.Root, newer.Id).Entries,
            entry => entry.Operation == GoalOperationJournal.RepeatGateDeferralOperation);
        Assert.Contains(pass.AttemptId, deferral.Detail!);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task KeepsProtectionLocalToTheLoopThatAcquiredIt()
    {
        await using var first = new Scenario();
        var newer = first.StartProtection();
        await using var second = new Scenario();

        Assert.NotEmpty(StartedGoals(second.Tick()));
        AssertProtected(first.MoveMainAndTick(), first.Oldest, newer, age: 2);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task SeniorReleasedBySoloReplay_StillNamesBlockingSeniorForUnobservedTrain()
    {
        await using var scenario = new Scenario(enableTrains: true, enableReceiptJournal: true);
        var first = scenario.StartProtection();
        var second = scenario.EnableTrainWith(first);
        scenario.PassRecheck();
        scenario.SeedPassedReceipt(scenario.Oldest);
        // The train override skips selection, so this receipt still needs the fallback decline.
        var receipt = scenario.SeedWaitingTrain(first, second);

        var lines = scenario.Tick();

        Assert.Equal(GoalStatus.Completed, scenario.Oldest.Status);
        Assert.Contains(lines, line => IsAdmission(line, $"{Released} cause=admitted senior={Prefix(scenario.Oldest)}"));
        var decline = Assert.Single(lines, line => line.Contains("TRAIN_RECEIPT_DECLINED ", StringComparison.Ordinal) &&
            line.Contains($"receipt={receipt.ReceiptId} ", StringComparison.Ordinal));
        Assert.Contains($"reason=SeniorityBlock senior={Prefix(scenario.Oldest)}", decline);
        Assert.Empty(scenario.Trains);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task HoldsAReadyMergeTrainUntilSeniorityClears()
    {
        await using var scenario = new Scenario(enableTrains: true);
        var first = scenario.StartProtection();
        var second = scenario.EnableTrainWith(first);

        var protectedTick = scenario.MoveMainAndTick();
        AssertProtected(protectedTick, scenario.Oldest, first, age: 2);
        AssertProtected(protectedTick, scenario.Oldest, second, age: 2);
        Assert.Empty(scenario.Trains);

        scenario.Kernel.CancelGoal(scenario.Oldest.Id, "Release the protected solo turn.");
        scenario.Tick();
        Assert.Equal(new[] { first.Id, second.Id }, Assert.Single(scenario.Trains));
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    public async Task DeadlineExpiryDuringPreparationReplaysPassedSoloReceiptBeforeAnyTrain()
    {
        await using var scenario = new Scenario(enableTrains: true, enableReceiptJournal: true);
        var first = scenario.StartProtection();
        scenario.EnableTrainWith(first);
        for (var age = 2; age < 6; age++)
            AssertProtected(scenario.MoveMainAndTick(), scenario.Oldest, first, age);

        scenario.RecordOldestRefusedCarry();
        var pass = scenario.SeedPassedReceipt(first);
        var deadline = scenario.Tick();

        Assert.Equal(pass.MainHeadSha, scenario.Main);
        var refused = Array.FindIndex(deadline, line => IsAdmission(line,
            $"result=held reason={AcceptanceCriterionEvidence.RefusedCarryAdmissionReason} goal={Prefix(scenario.Oldest)}"));
        var expiry = Array.FindIndex(deadline, line => IsAdmission(line,
            $"{Expired} senior={Prefix(scenario.Oldest)} age=6/6"));
        var replay = Array.FindIndex(deadline, line => IsAdmission(line,
            $"result=replayed goal={Prefix(first)} gatesLaunched=0"));
        Assert.True(refused >= 0 && expiry > refused && replay > expiry,
            "The senior must be filtered out before expiry, and the passed solo receipt must replay after expiry.");
        Assert.Empty(scenario.Trains);
        Assert.Equal(GoalStatus.Completed, first.Status);
    }

    [Xunit.Theory(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.InlineData(SoloHoldReasons.RepairPending, true)]
    [Xunit.InlineData(ConductorDriver.CandidateDeclineHoldActive, false)]
    [Xunit.InlineData(null, false)]
    public async Task DefaultClassifierRequiresRepairPendingDetail(string? detail, bool expected)
    {
        await using var scenario = new Scenario();
        Assert.Equal(expected, new SoloRepairBypassSeniority().IsRepairPendingHold(scenario.Oldest, detail));
    }

    private static void AssertProtected(string[] lines, Goal oldest, Goal newer, int age)
    {
        AssertNoBypass(lines);
        Assert.Empty(StartedGoals(lines));
        Assert.Contains(lines, line => IsAdmission(line, $"{Held} goal={Prefix(newer)} senior={Prefix(oldest)} age={age}/6"));
    }

    private static string[] StartedGoals(IEnumerable<string> lines) => lines
        .Where(line => line.StartsWith("ACCEPTANCE goal=", StringComparison.Ordinal) &&
            line.Contains("result=started", StringComparison.Ordinal))
        .Select(line => line.Substring("ACCEPTANCE goal=".Length, 8))
        .ToArray();

    private static void AssertNoBypass(string[] lines) => Assert.DoesNotContain(lines, line => IsAdmission(line, Bypass));

    private static bool IsAdmission(string line, string detail) => line.StartsWith("ADMISSION ", StringComparison.Ordinal) &&
        line.Contains(detail, StringComparison.Ordinal);

    private static string Prefix(Goal goal) => goal.Id.Value[..8];

    private sealed class ScenarioClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly ManualConductorTimeProviderForTests _time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly DirectoryInfo _loopDirectory = Directory.CreateTempSubdirectory("mcg-seniority-");
        private readonly ConductorBatchLoop _loop;
        private readonly ConductorDriver _driver;
        private readonly Goal _overtaker;
        private readonly Goal _bypass;
        private readonly Dictionary<GoalId, string[]> _trainPaths = [];
        private string? _evidenceMain;
        private GoalId? _laterStalled;
        private int _created;
        private int _mainVersion;

        internal Scenario(bool enableTrains = false, bool enableOperatorIntents = false, bool enableReceiptJournal = false)
        {
            Attempts = new(_time);
            Kernel = new(new ScenarioClock(_time));
            Oldest = NewWaiter();
            _overtaker = NewWaiter();
            _bypass = NewWaiter();
            if (enableOperatorIntents)
                Intents = new(Path.Combine(_loopDirectory.FullName, "operator-intents.db"),
                    Path.Combine(_loopDirectory.FullName, "operator-intent-logs"));
            _loop = new(utcNow: _time.GetUtcNow, operatorIntents: Intents is { } store ? new OperatorIntentCoordinator(store) : null)
            {
                BypassSeniority = new((goal, _) => RepairPending(goal))
            };
            _driver = new ConductorDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                getRunningPaidWorkerCount: () => 0,
                createWorkspace: _ => "/tmp/workspace",
                dispatchAndStart: _ => throw new InvalidOperationException("This fixture uses already-verified goals."),
                startRecordedDispatches: null,
                buildServerShutdown: null,
                runAcceptanceVerification: _ => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                runAdvisorySemanticAcceptance: null,
                retryTask: null,
                recordTaskNote: null,
                recordCriterionRetryFeedback: null,
                clearCriterionRetryFeedback: null,
                rebaseOntoMain: _ => new GoalWorktreeRebaseResult(
                    GoalWorktreeRebaseStatus.AlreadyFastForwardable, "goal/test", "OK", [], null),
                land: (goal, _) =>
                {
                    if (goal.Id == _bypass.Id) MoveMain();
                    return new LandingResult(goal.Id.Value, Prefix(goal), new LandingDecision.Promote(), "integration", true, "ok");
                },
                afterSuccessfulLanding: (goal, _) => Kernel.CompleteGoal(goal.Id, "Fixture landing finished."),
                record: _ => { },
                cleanup: _ => new GoalWorktreeRemoveResult("Workspace cleaned up.", null, [], null),
                writeEscalation: (_, _, _) => { },
                classifyChangeRisk: goal => _trainPaths.ContainsKey(goal.Id) ? ChangeRiskTier.DocsOnly : null,
                getLandingFileScopes: goal => RepairPending(goal) || goal.Id == _laterStalled
                    ? throw new IOException("Waiter candidate preparation unavailable.")
                    : _trainPaths.GetValueOrDefault(goal.Id) ?? [$"src/{goal.Id.Value}.cs"],
                runAcceptanceVerificationWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                parallelAcceptanceAttemptCoordinator: Attempts.AttemptCoordinator,
                resolveAcceptanceHeads: goal => (Branch(goal.Id), Main),
                isVerificationGateSatisfied: _ => true,
                gateReadyCandidateProjector: enableTrains ? new(
                    id => new(Branch(id), Main),
                    id => new(_trainPaths.ContainsKey(id), _trainPaths.GetValueOrDefault(id) ?? []),
                    (_, _, _) => new(true)) : null,
                runMergeTrain: enableTrains ? (selection, _, policy) =>
                {
                    Trains.Add(selection.Members.Select(member => member.GoalId).ToArray());
                    return new(null, selection.Members.ToDictionary(member => member.GoalId.Value, member =>
                        new ConductorAdvanceResult(member.GoalId.Value, member.GoalId.Value[..8], policy.Name,
                            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "admitted by train"))), [], "outcome=passed");
                } : null,
                utcNow: _time.GetUtcNow, executionDirectory: enableReceiptJournal ? Root : null);
        }

        internal AgentOrchestratorKernel Kernel { get; }
        internal Goal Oldest { get; }
        internal HoldingAcceptanceAttemptsAcrossTicksFixture Attempts { get; }
        internal SqliteOperatorIntentStore? Intents { get; }
        internal string Root => _loopDirectory.FullName;
        internal DateTimeOffset UtcNow => _time.GetUtcNow();
        internal List<GoalId[]> Trains { get; } = [];
        internal string Main { get; private set; } = new('a', 40);
        internal int SeniorityRecordedTick { get; private set; }
        private int TickNumber { get; set; }

        internal (SoloRepairCheckAttemptCoordinator Attempts, List<(int Tick, SoloRepairCheckRequest Request)> Launches)
            HoldSharedRepairChecks(int limit)
        {
            var workspace = OrchestratorWorkspace.ForProject("seniority-recheck-test", Path.Combine(Root, "repo"),
                dataRootDirectory: Path.Combine(Root, "data"));
            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            var launches = new List<(int Tick, SoloRepairCheckRequest Request)>();
            var attempts = new SoloRepairCheckAttemptCoordinator(workspace,
                new(Path.Combine(workspace.OrchestratorDirectory, "build")),
                launch: (path, _) =>
                {
                    var attempt = Assert.IsType<SoloRepairCheckAttempt>(
                        JsonSerializer.Deserialize<SoloRepairCheckAttempt>(File.ReadAllBytes(path)));
                    launches.Add((TickNumber, attempt.Request));
                    var owner = new SpawnProcessIdentity(launches.Count, UtcNow, "fixture-repair-check");
                    return new(owner.ProcessId, owner);
                },
                classifyHolder: _ => SpawnTrackedProcessStatus.LiveMatch,
                clock: _time);

            var previousMain = new string('b', 40);
            var finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = Branch(Oldest.Id), Main = previousMain, Baseline = previousMain
            };
            var attributionKey = SoloBaselineRepairStore.AttributionKey(Oldest.Id.Value, finding, finding.Candidate, previousMain);
            var proofIdentity = SoloBaselineRepairStore.FocusedProofIdentity(attributionKey, finding, finding.Candidate, previousMain,
                runBaseline: true, allowCandidatePass: true);
            var proof = SoloBaselineRepairAttributionModelTests.WriteProof(store,
                new(attributionKey, proofIdentity, MovedPair: false), "inherited");
            store.Retain(Oldest.Id.Value, [finding with
            {
                Proof = proof.Proof, BaselineArtifacts = proof.Artifacts, CandidateArtifacts = proof.CandidateArtifacts!
            }]);

            for (var index = 0; index < limit; index++)
            {
                var other = new GoalId(Guid.NewGuid().ToString("N"));
                var request = new SoloRepairCheckRequest(other.Value, finding with { Candidate = Branch(other) },
                    Main, Main, false, false, other.Value);
                attempts.StartOrObserve(store, request, limit, other);
            }

            GateReadyCandidateRevisionPair ReadScenarioRevisions(Goal goal) => new(Branch(goal.Id), Main);
            var repair = new SoloBaselineRepairCoordinator(workspace, Kernel, new ConductorDriverTests.FakeAcceptanceVerifier(),
                ReadScenarioRevisions, _ => null, () => throw new InvalidOperationException("Unexpected repair routing."),
                _ => new(WorkspaceExists: true), (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("The re-check must launch in the background."),
                checkAttempts: attempts, readRecheckScope: (_, _, _) => SoloRepairRecheckScope.Unknown);
            var field = typeof(ConductorDriver).GetField(nameof(ConductorDriver._soloBaselineRepair),
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(_driver, repair);
            _driver.CohortAttributionRevisionReader = ReadScenarioRevisions;
            return (attempts, launches);
        }

        internal Goal StartProtection()
        {
            Assert.Equal([Prefix(_overtaker)], StartedGoals(Tick()));
            var deferred = Tick();
            Assert.Empty(StartedGoals(deferred));
            Assert.Contains(deferred, line => IsAdmission(line,
                $"result=deferred reason=parallel-acceptance-fairness goal={Prefix(_bypass)} oldest={Prefix(Oldest)}"));
            Attempts.RequiredHandleForTests(_overtaker).CompleteForTests();

            var bypassed = Tick();
            Assert.Equal([Prefix(_bypass)], StartedGoals(bypassed));
            Assert.Contains(bypassed, line => IsAdmission(line,
                $"{Bypass} goal={Prefix(_bypass)} bypassedOldest={Prefix(Oldest)} stalledTicks=3 threshold=3"));
            Assert.Equal(Oldest.Id, _loop.BypassSeniority.GoalId);
            SeniorityRecordedTick = TickNumber;
            Attempts.RequiredHandleForTests(_bypass).CompleteForTests();

            var newer = NewWaiter();
            var beforeLanding = Main;
            AssertProtected(Tick(), Oldest, newer, age: 1);
            Assert.NotEqual(beforeLanding, Main);
            Assert.Equal(0, Attempts.HeldAttemptCount);
            return newer;
        }

        internal string[] AssertLaterWaiterCanBeBypassed()
        {
            var stalled = NewWaiter();
            _laterStalled = stalled.Id;
            var overtaker = NewWaiter();
            var bypass = NewWaiter();
            var first = Tick();
            Assert.Equal([Prefix(overtaker)], StartedGoals(first));
            Assert.DoesNotContain(first, line => IsAdmission(line, Held));
            Assert.Contains(Tick(), line => IsAdmission(line,
                $"result=deferred reason=parallel-acceptance-fairness goal={Prefix(bypass)} oldest={Prefix(stalled)}"));
            var third = Tick();
            Assert.Contains(third, line => IsAdmission(line,
                $"{Bypass} goal={Prefix(bypass)} bypassedOldest={Prefix(stalled)} stalledTicks=3 threshold=3"));
            Assert.Equal([Prefix(bypass)], StartedGoals(third));
            return first;
        }

        internal string[] Tick()
        {
            TickNumber++;
            Attempts.AdvanceTimeForTests(TimeSpan.FromSeconds(1));
            BatchTickSummary? summary = null;
            _loop.Run(Kernel, _driver, ConductorAutonomyPolicy.Conservative,
                Path.Combine(_loopDirectory.FullName, "stop.txt"), maxIterations: 1, onTick: tick => summary = tick);
            Assert.Equal(0, Attempts.ProcessSpawnCount);
            return Assert.IsType<BatchTickSummary>(summary).ProgressLines!.ToArray();
        }

        internal string[] TickWithFleetHold()
        {
            var hold = FleetRestartAdmissionHold.Acquire(_loopDirectory.FullName, Main, _time.GetUtcNow().AddHours(1));
            try
            {
                var lines = Tick();
                Assert.True(hold.IsDrainedAcknowledgement(_loopDirectory.FullName));
                return lines;
            }
            finally { hold.Release(_loopDirectory.FullName); }
        }

        private string WritePassingTrx()
        {
            var trx = Path.Combine(Root, "full-pass.trx");
            File.WriteAllText(trx, """
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <Results><UnitTestResult testId="1" testName="Passes" outcome="Passed" /></Results>
                  <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
                </TestRun>
                """);
            return trx;
        }

        internal ConductorParallelAcceptanceAttempt SeedPassedReceipt(Goal goal, bool requiresOperatorEvidence = false)
        {
            const string criterion = "The acceptance gate passes.";
            if (requiresOperatorEvidence || goal.AuthoritativeRefinedSpecVersion is null)
                Kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, [criterion],
                    VerificationClass.TestVerifiable, [], [])
                { OperatorOwnedAcceptanceCriteria = requiresOperatorEvidence ? [criterion] : [] });
            if (requiresOperatorEvidence)
                Kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Operator, "fixture",
                    "operator observation", expectedCandidateSha: Branch(goal.Id));
            string[]? resultPaths = null;
            if (requiresOperatorEvidence || _trainPaths.ContainsKey(goal.Id))
                resultPaths = [WritePassingTrx()];
            var bypass = Assert.IsType<ConductorParallelAcceptanceAttempt>(Attempts.AttemptCoordinator.TryReadLatest(_bypass.Id.Value));
            var attemptRoot = Path.GetDirectoryName(Path.GetDirectoryName(bypass.MetadataPath))!;
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(attemptRoot, TrunkBranchName.Default,
                utcNow: _time.GetUtcNow, runInline: true, acquireStableSlotLease: (_, _) => null);
            var paths = _trainPaths.GetValueOrDefault(goal.Id) ?? [$"src/{goal.Id.Value}.cs"];
            var candidate = ConductorParallelAcceptanceCandidate.Create(goal, 0, paths, Branch(goal.Id), Main);
            var seed = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, (current, _, _, _, _) =>
                ConductorParallelAcceptanceRunResult.Accepted(current, new AcceptanceVerificationSummary(true, [],
                    TestResultPaths: resultPaths, BranchHeadSha: current.BranchHeadSha, MainHeadSha: current.MainHeadSha)));
            Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Completed, seed.Kind);
            Assert.NotNull(seed.Attempt.ReplayContextFingerprint);
            coordinator.MarkReconciled(seed.Attempt);
            Assert.True(Attempts.AttemptCoordinator.HasPassedReconciledReceipt(goal.Id.Value));
            return seed.Attempt;
        }

        internal MergeTrainReceipt SeedWaitingTrain(Goal first, Goal second)
        {
            var store = new MergeTrainAcceptanceStore(Path.Combine(Root, "merge-train-acceptance.db"));
            var field = typeof(ConductorDriver).GetField("_mergeTrainAcceptanceStore",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(_driver, store);
            MergeTrainMemberBinding Member(Goal goal) => new(
                goal.Id, Branch(goal.Id), Main, _trainPaths[goal.Id], [], ChangeRiskTier.DocsOnly,
                ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", Branch(goal.Id));
            var identity = MergeTrainIdentity.Create([Member(first), Member(second)], Main, new string('c', 40), "manifest");
            return store.SaveGateReceipt(new MergeTrainReceipt("waiting-train", identity, MergeTrainGateOutcome.Passed,
                UtcNow, 1, [], 0, [WritePassingTrx()], ValidForLanding: true));
        }

        internal void RecordOldestRefusedCarry()
        {
            const string criterion = "The full acceptance gate passes";
            Kernel.RecordGoalRefinement(Oldest.Id, new RefinedSpec(Oldest.Objective, [criterion],
                VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
            var obligation = Kernel.MapCriterionEvidenceOwner(Oldest.Id, 0, 1, CriterionEvidenceOwner.Acceptance,
                "test", CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: new string('e', 40));
            GoalOperationJournal.RecordRefusedCarryHold(Root, Oldest, Branch(Oldest.Id), Main, [obligation],
                "The retained gate pass cannot be carried to the current candidate.");
        }

        internal Goal EnableTrainWith(Goal first)
        {
            var second = NewWaiter();
            _trainPaths[first.Id] = ["tests/Mcg.AgentOrchestrator.Core.Tests/SeniorityWaiter.cs"];
            _trainPaths[second.Id] = ["tests/Mcg.AgentOrchestrator.Infrastructure.Tests/SeniorityWaiter.cs"];
            foreach (var member in new[] { first, second })
            {
                const string criterion = "The full acceptance gate passes";
                Kernel.RecordGoalRefinement(member.Id, new RefinedSpec(member.Objective, [criterion],
                    VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = [criterion] });
                Kernel.MapCriterionEvidenceOwner(member.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "test",
                    CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: Branch(member.Id));
            }
            return second;
        }

        internal string[] MoveMainAndTick()
        {
            MoveMain();
            return Tick();
        }

        internal void PassRecheck() => _evidenceMain = Main;

        public async ValueTask DisposeAsync()
        {
            try { await Attempts.DisposeAsync(); }
            finally { _loopDirectory.Delete(recursive: true); }
        }

        private bool RepairPending(Goal goal) => goal.Id == Oldest.Id && _evidenceMain != Main;

        internal static string Branch(GoalId id) => id.Value.PadRight(40, 'f');

        private void MoveMain() => Main = $"{++_mainVersion:x40}";

        internal Goal NewWaiter()
        {
            _time.AdvanceForTests(TimeSpan.FromSeconds(1));
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, AgentCatalog.Default().Agents,
                $"Update src/SeniorityWaiter{++_created}.cs");
            var completedAt = _time.GetUtcNow();
            var task = goal.Tasks.Single();
            Kernel.RecordTaskDispatch(goal.Id, task.Id, new TaskDispatchRecord("test-worker", "test.exe", "C:\\tmp", completedAt));
            Kernel.RecordTaskVerification(goal.Id, task.Id,
                new TaskVerificationRecord("test.exe", "C:\\tmp", 0, "ok", string.Empty, completedAt));
            Kernel.RecordGoalPolicyDecision(goal.Id, "Verified before acceptance admission.");
            return goal;
        }
    }
}
