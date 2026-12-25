using System.Collections.Concurrent;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class SoloRepairAdmissionPriorityTests(ITestOutputHelper output) : ConductorBatchLoopTests(output)
{
    [Xunit.Fact]
    public void RepairGoalIsOfferedFirstAheadOfOrdinaryGoals()
    {
        using var fixture = new AdmissionFixture();
        var first = fixture.AddGoal("First", "first.cs");
        var second = fixture.AddGoal("Second", "second.cs");
        var repair = fixture.BindRepair(first);
        var ordered = GoalSchedulingOrder.ForAcceptance(fixture.Kernel.Goals);
        Assert.Equal(new[] { first, second, repair }, ordered);

        var promotion = fixture.Prioritize(ordered);

        Assert.Equal(new[] { repair, first, second }, promotion.Order);
        Assert.Empty(fixture.Prioritize(promotion.Order).ProgressLines);
    }

    [Xunit.Fact]
    public void UnverifiedRepairAndNonRepairVerifiedGoalKeepPositions()
    {
        using var fixture = new AdmissionFixture();
        var ordinary = fixture.AddGoal("Ordinary", "ordinary.cs");
        var repair = fixture.BindRepair(ordinary);
        Assert.True(fixture.Kernel.BeginGoalAcceptanceVerification(repair.Id, "awaiting gate"));
        Assert.Equal(GoalStatus.Verifying, repair.Status);
        Assert.Equal(GoalStatus.Verified, ordinary.Status);

        var promotion = fixture.Prioritize([ordinary, repair]);

        Assert.Equal(new[] { ordinary, repair }, promotion.Order);
        Assert.Empty(promotion.ProgressLines);
    }

    [Xunit.Fact]
    public void OrderUnchangedWhenNoRepairGroupExists()
    {
        using var fixture = new AdmissionFixture();
        var first = fixture.AddGoal("First", "first.cs");
        var second = fixture.AddGoal("Second", "second.cs");

        var promotion = fixture.Prioritize([second, first]);

        Assert.Equal(new[] { second, first }, promotion.Order);
        Assert.Empty(promotion.ProgressLines);
    }

    [Xunit.Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Xunit.Trait("Category", "CrossTick")]
    public void OccupiedSlotKeepsRunningAttemptAndDoesNotAdmitRepair()
    {
        using var fixture = new AdmissionFixture(live: true);
        var running = fixture.AddGoal("Running", "running.cs");
        fixture.RunTick();
        Assert.True(fixture.Entered.Wait(TestHangGuard.Bound, TestContext.Current.CancellationToken),
            "solo acceptance did not enter the running gate");
        var first = Assert.Single(fixture.ReadAttempts(running));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, first.Outcome);
        var ordinary = fixture.AddGoal("Ordinary", "ordinary.cs");
        var repair = fixture.BindRepair(ordinary);

        var tick = fixture.RunTick();

        Assert.Contains(tick.ProgressLines!, line => line.Contains("reason=solo-baseline-repair-priority", StringComparison.Ordinal));
        Assert.Empty(fixture.ReadAttempts(repair));
        var current = Assert.Single(fixture.ReadAttempts(running));
        Assert.Equal(first.AttemptId, current.AttemptId);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, current.Outcome);
        Assert.Null(current.ReconciledAt);
        Assert.Equal([running.Id], fixture.SoloGoals.ToArray());
    }

    [Xunit.Fact]
    public void PromotionEmitsOneAdmissionLineWithPrefixAndFailingClass()
    {
        using var fixture = new AdmissionFixture();
        var ordinary = fixture.AddGoal("Ordinary", "ordinary.cs");
        var repair = fixture.BindRepair(ordinary);

        var promotion = fixture.Prioritize([ordinary, repair]);

        Assert.Equal($"ADMISSION tick=7 result=prioritized reason=solo-baseline-repair-priority goal={repair.Id.Value[..8]} failing-class=Sample.Tests.SoloTests",
            Assert.Single(promotion.ProgressLines));
    }

    private sealed class AdmissionFixture : IDisposable
    {
        private const string MainRevision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private readonly string _attemptRoot = CreateTempDirectory("mcg-solo-repair-priority");
        private readonly Dictionary<GoalId, IReadOnlyList<string>> _paths = new();
        private readonly Action _waitForAttempts;
        private readonly ConductorDriver _driver;
        private readonly ConductorBatchLoop _loop;
        private readonly SoloBaselineRepairStore _store;
        private readonly bool _live;
        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal ConcurrentQueue<GoalId> SoloGoals { get; } = new();
        internal ManualResetEventSlim Entered { get; } = new(false);
        private ManualResetEventSlim Release { get; } = new(false);

        internal AdmissionFixture(bool live = false)
        {
            _store = new SoloBaselineRepairStore(Path.Combine(_attemptRoot, SoloBaselineRepairStore.FileName));
            _loop = new ConductorBatchLoop { RepairPriority = new SoloRepairAdmissionPriority(_store) };
            _live = live;
            ConductorParallelAcceptanceAttemptCoordinator coordinator;
            if (live)
            {
                coordinator = ConductorBatchLoopTestsParallelAcceptance.ThreadedAcceptanceAttemptCoordinator(
                    _attemptRoot, out var waitForAttempts, acquireStableSlotLease: (_, _) => null);
                _waitForAttempts = waitForAttempts;
            }
            else
            {
                coordinator = new ConductorParallelAcceptanceAttemptCoordinator(_attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default, runInline: true, acquireStableSlotLease: (_, _) => null);
                _waitForAttempts = () => { };
            }
            var projector = new GateReadyCandidateProjector(
                id => new GateReadyCandidateRevisionPair(BranchRevision(id), MainRevision),
                id => new GateReadyLandingScopeObservation(true, _paths[id]),
                (_, _, _) => new GateReadyMergeTreeObservation(true));
            _driver = MakeDriver(
                mergeTrainsEnabled: false,
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (goal, _) =>
                {
                    SoloGoals.Enqueue(goal.Id);
                    if (_live)
                    {
                        Entered.Set();
                        Release.Wait(TestContext.Current.CancellationToken);
                        return AcceptanceVerificationSummary.PassedWithNoUnmetCriteria;
                    }
                    throw new AcceptanceInfrastructureDeferredException(
                        "trusted-main-build-failed", 1, "test transient deferral");
                },
                classifyRisk: _ => ChangeRiskTier.DocsOnly,
                getLandingFileScopes: goal => _paths[goal.Id],
                isVerificationGateSatisfied: _ => true,
                gateReadyCandidateProjector: projector,
                resolveAcceptanceHeads: goal => (BranchRevision(goal.Id), MainRevision),
                parallelAcceptanceAttemptCoordinator: coordinator);
        }

        internal Goal AddGoal(string name, string path)
        {
            var goal = CreateVerifiedSimpleGoal(Kernel, name);
            Kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective,
                ["Worker checks output"], VerificationClass.TestVerifiable, [], []));
            _paths.Add(goal.Id, [path]);
            return goal;
        }

        internal Goal BindRepair(Goal dependent)
        {
            var repair = AddGoal("Repair", "repair.cs");
            var finding = SoloRepairReplayTests.Finding() with
            {
                FailureSignature = new SoloRepairFailureSignature("Sample.Tests.SoloTests", "expected true")
            };
            _store.Retain(dependent.Id.Value, [finding]);
            _store.ReserveGroup(finding.GroupKey, "{}");
            _store.AcknowledgeRepair(finding.GroupKey, repair.Id.Value);
            return repair;
        }

        internal (IReadOnlyList<Goal> Order, IReadOnlyList<string> ProgressLines) Prioritize(IReadOnlyList<Goal> ordered) =>
            SoloRepairAdmissionPriority.Apply(ordered, () => _store, new HashSet<string>(), null, 7, Kernel.Goals);

        internal BatchTickSummary RunTick()
        {
            BatchTickSummary? tick = null;
            _loop.Run(Kernel, _driver,
                ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = 1 }, NoStopPath(),
                maxIterations: 1, onTick: observed => tick = observed);
            return Assert.IsType<BatchTickSummary>(tick);
        }

        internal ConductorParallelAcceptanceAttempt[] ReadAttempts(Goal goal)
        {
            var directory = Path.Combine(_attemptRoot, goal.Id.Value);
            return !Directory.Exists(directory) ? [] : Directory.EnumerateFiles(directory, "*.attempt.json")
                .Select(path => JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(
                    File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
                .ToArray();
        }

        private static string BranchRevision(GoalId id) => id.Value.PadRight(40, 'b')[..40];

        public void Dispose()
        {
            Release.Set();
            try { _waitForAttempts(); }
            finally
            {
                Entered.Dispose();
                Release.Dispose();
                TryDeleteDirectory(_attemptRoot);
            }
        }
    }
}
