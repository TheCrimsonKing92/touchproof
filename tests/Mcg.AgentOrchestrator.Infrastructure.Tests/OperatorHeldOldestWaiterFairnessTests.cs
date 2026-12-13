using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Trait("Isolation", "DotnetBuildSlots")]
public sealed class OperatorHeldOldestWaiterFairnessTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Fact]
    public void YoungerGoalAdmittedWithoutFairnessDeferralNamingOperatorHeldOldest()
    {
        using var scenario = new Scenario(width: 2);
        var oldest = scenario.AddWaiter();
        var first = scenario.AddWaiter();
        var second = scenario.AddWaiter();
        scenario.SeedRepairHold(oldest, escalated: true);
        scenario.AssertRepairDecline(oldest, SoloHoldReasons.RepairEvidenceRequired, ConductorHoldOwner.Operator);

        var pass = scenario.RunAdmissionPass();

        Assert.Contains(pass, line => line.Contains(
            $"result=held reason=parallel-acceptance-candidate-none goal={Prefix(oldest)} detail={SoloHoldReasons.RepairEvidenceRequired}",
            StringComparison.Ordinal));
        Assert.DoesNotContain(pass, line => IsFairnessDeferral(line, first, oldest) || IsFairnessDeferral(line, second, oldest));
        Assert.Equal([Prefix(first), Prefix(second)], StartedGoals(pass));
        Assert.Equal(GoalStatus.Verified, scenario.Kernel.GetGoal(oldest.Id).Status);
    }

    [Fact]
    public void ClearedHoldRestoresOldestWaiterSeniority()
    {
        using var scenario = new Scenario(width: 4);
        const string sharedPath = "src/shared.cs";
        var oldest = scenario.AddWaiter(sharedPath);
        var verifiedAt = oldest.Tasks.Single().LastVerification!.CompletedAt;
        var first = scenario.AddWaiter(sharedPath);
        var second = scenario.AddWaiter();
        scenario.SeedRepairHold(oldest, escalated: true);
        Assert.Equal([Prefix(first), Prefix(second)], StartedGoals(scenario.RunAdmissionPass()));

        scenario.ClearRepairHold(oldest);
        var third = scenario.AddWaiter();
        var fourth = scenario.AddWaiter();
        var cleared = scenario.Kernel.GetGoal(oldest.Id);
        Assert.Equal(verifiedAt, cleared.Tasks.Single().LastVerification!.CompletedAt);
        Assert.Equal(oldest.Id, ConductorBatchLoop.OrderParallelAcceptanceEligibleGoals([fourth, third, cleared])[0].Id);

        // The first attempt still owns the shared path, so fairness names the cleared waiter while it waits.
        var pass = scenario.RunAdmissionPass();
        Assert.Equal([Prefix(third)], StartedGoals(pass));
        Assert.Contains(pass, line => IsFairnessDeferral(line, fourth, oldest));
        Assert.Equal(verifiedAt, scenario.Kernel.GetGoal(oldest.Id).Tasks.Single().LastVerification!.CompletedAt);
    }

    [Theory]
    [InlineData("resource-conflict")]
    [InlineData("repair-pending")]
    public void NonOperatorHoldOldestStillDefersYoungerGoals(string hold)
    {
        using var scenario = new Scenario(width: 3);
        const string sharedPath = "src/shared.cs";
        if (hold == "resource-conflict")
        {
            var occupant = scenario.AddWaiter(sharedPath);
            Assert.Equal([Prefix(occupant)], StartedGoals(scenario.RunAdmissionPass()));
        }

        var oldest = scenario.AddWaiter(sharedPath);
        var first = scenario.AddWaiter();
        var second = scenario.AddWaiter();
        if (hold == "repair-pending")
        {
            scenario.SeedRepairHold(oldest, escalated: false);
            scenario.AssertRepairDecline(oldest, SoloHoldReasons.RepairPending, ConductorHoldOwner.None);
        }

        var pass = scenario.RunAdmissionPass();

        Assert.Equal([Prefix(first)], StartedGoals(pass));
        Assert.Contains(pass, line => IsFairnessDeferral(line, second, oldest));
    }

    private static string Prefix(Goal goal) => goal.Id.Value[..8];

    private static bool IsFairnessDeferral(string line, Goal younger, Goal oldest) =>
        line.Contains($"result=deferred reason=parallel-acceptance-fairness goal={Prefix(younger)} oldest={Prefix(oldest)}",
            StringComparison.Ordinal);

    private static string[] StartedGoals(IEnumerable<string> lines) => lines
        .Where(line => line.StartsWith("ACCEPTANCE goal=", StringComparison.Ordinal) &&
            line.Contains("result=started", StringComparison.Ordinal))
        .Select(line => line.Substring("ACCEPTANCE goal=".Length, 8))
        .ToArray();

    private sealed class ScenarioClock(TimeProvider time) : IClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class Scenario : IDisposable
    {
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly string Main = new('a', 40);
        private readonly string _root = CreateTempDirectory("mcg-oldest-waiter");
        private readonly ManualConductorTimeProviderForTests _time = new(Start);
        private readonly Dictionary<GoalId, string> _paths = [];
        private readonly ConductorBatchLoop _loop;
        private readonly ConductorDriver _driver;
        private readonly ConductorAutonomyPolicy _policy;
        private SoloBaselineRepairStore? _store;

        internal Scenario(int width)
        {
            Kernel = new(new ScenarioClock(_time));
            _policy = ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = width };
            ConductorBatchLoop.ResetParallelAcceptanceFairnessForTests();
            var livePids = new HashSet<int>();
            var nextPid = 8600;
            var attempts = new ConductorParallelAcceptanceAttemptCoordinator(Path.Combine(_root, "attempts"),
                TrunkBranchName.Default, utcNow: _time.GetUtcNow, isProcessAlive: livePids.Contains,
                launchOwnedProcess: _ =>
                {
                    var pid = ++nextPid;
                    livePids.Add(pid);
                    return new(pid);
                });
            _loop = new(utcNow: _time.GetUtcNow);
            _driver = MakeDriver(
                getFacts: _ => new(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                getLandingFileScopes: goal => [_paths[goal.Id]],
                parallelAcceptanceAttemptCoordinator: attempts,
                getAcceptanceSlotCount: _ => width,
                resolveAcceptanceHeads: goal => (Branch(goal), Main),
                utcNow: _time.GetUtcNow,
                mergeTrainsEnabled: false);
        }

        internal AgentOrchestratorKernel Kernel { get; }

        internal Goal AddWaiter(string? landingPath = null)
        {
            var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, DefaultAgents(), "Update source");
            PassVerificationAt(Kernel, goal, goal.Tasks.Single(), _time.GetUtcNow());
            _paths.Add(goal.Id, landingPath ?? $"src/{goal.Id.Value}.cs");
            _time.AdvanceForTests(TimeSpan.FromMinutes(1));
            return Kernel.GetGoal(goal.Id);
        }

        internal void SeedRepairHold(Goal goal, bool escalated)
        {
            var workspace = OrchestratorWorkspace.ForProject("oldest-waiter-test", Path.Combine(_root, "repo"),
                dataRootDirectory: Path.Combine(_root, "data"));
            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            _store = store;
            var finding = SoloRepairReplayTests.Finding() with
            {
                Candidate = Branch(goal), Main = Main, Baseline = Main, Inherited = false,
                Proof = null, Reason = "Unresolved verifier evidence"
            };
            store.Retain(goal.Id.Value, [finding]);
            if (escalated)
            {
                var pair = new SoloRepairAttributionPair(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
                    Branch(goal), Main);
                var clock = new SoloRepairCheckTestDatabase.ManualClock();
                var wait = new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), finding.Reason!);
                Assert.Equal(SoloRepairAttributionState.AttributionWaiting, SoloBaselineRepairTransitions.Apply(store, wait, clock).State);
                clock.Advance(TimeSpan.FromDays(1));
                Assert.Equal(SoloRepairAttributionState.AttributionEscalated,
                    SoloBaselineRepairTransitions.Apply(store, wait with { Tick = Guid.NewGuid() }, clock).State);
            }

            static GateReadyCandidateRevisionPair ReadRevisions(Goal current) => new(Branch(current), Main);
            var repair = new SoloBaselineRepairCoordinator(workspace, Kernel, new ConductorDriverTests.FakeAcceptanceVerifier(),
                ReadRevisions, _ => null, () => throw new InvalidOperationException("Unexpected repair routing."),
                _ => new(WorkspaceExists: true), (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Unexpected repair verification."),
                readRecheckScope: (_, _, _) => SoloRepairRecheckScope.Unknown, clock: _time);
            // Attach the real coordinator to the delegate-based driver used by the admission fixture.
            var field = typeof(ConductorDriver).GetField(nameof(ConductorDriver._soloBaselineRepair),
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(_driver, repair);
            _driver.CohortAttributionRevisionReader = ReadRevisions;
        }

        internal void AssertRepairDecline(Goal goal, string reason, ConductorHoldOwner owner)
        {
            Assert.Null(_driver.TryBuildParallelAcceptanceCandidate(goal, _policy, 0, out var decline));
            Assert.Equal(reason, decline);
            Assert.Equal(owner, SoloBaselineRepairCoordinator.CreateSoloRepairHold(GoalLifecycleState.Verified, reason, reason).Owner);
        }

        internal void ClearRepairHold(Goal goal)
        {
            var resolution = new AttributionResolutionOperatorIntentPayload(AttributionResolutionOperatorIntentPayload.Retired,
                "Reviewed the retained finding", ["receipt:review"]);
            Assert.Equal(SoloRepairOperatorResolutionOutcome.Applied, _store!.ResolveUnresolvedAttribution(goal.Id.Value,
                Branch(goal), Main, resolution, "retire-finding", _time.GetUtcNow()));
        }

        internal IReadOnlyList<string> RunAdmissionPass()
        {
            _time.AdvanceForTests(TimeSpan.FromSeconds(1));
            BatchTickSummary? summary = null;
            _loop.Run(Kernel, _driver, _policy, Path.Combine(_root, "stop.txt"), maxIterations: 1, onTick: tick => summary = tick);
            return Assert.IsType<BatchTickSummary>(summary).ProgressLines!;
        }

        public void Dispose()
        {
            ConductorBatchLoop.ResetParallelAcceptanceFairnessForTests();
            TryDeleteDirectory(_root);
        }

        private static string Branch(Goal goal) => goal.Id.Value.PadRight(40, '0');
    }
}
