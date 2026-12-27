using System.Reflection;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class ConductorBatchLoopTestsFallbackAcceptanceWidthAdmission : ConductorBatchLoopTests
{
    public ConductorBatchLoopTestsFallbackAcceptanceWidthAdmission(ITestOutputHelper output)
        : base(output)
    {
    }

    [Xunit.Fact]
    public void DocsCompletion_OccupiedWidthOne_HoldsWithoutLaunching()
        => AssertCompletionTick(width: 1, withOccupant: true, expectLaunch: false);

    [Xunit.Fact]
    public void DocsCompletion_EmptyWidthOne_LaunchesAttempt()
        => AssertCompletionTick(width: 1, withOccupant: false, expectLaunch: true);

    [Xunit.Fact]
    public void DocsCompletion_OneOccupantAtWidthTwo_LaunchesAttempt()
        => AssertCompletionTick(width: 2, withOccupant: true, expectLaunch: true);

    [Xunit.Fact]
    public void DocsCompletion_OneForeignGoalWithThreePids_AdmitsAtWidthTwo()
    {
        using var fixture = new AdmissionFixture();
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => [
            new(4601, "231f9591-foreign", 0, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "run-a"),
            new(4602, "231f9591-foreign", 1, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "run-a"),
            new(4603, "231f9591-foreign", 2, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "run-a")]);
        var goal = fixture.CreateGoal();
        var refreshed = false;
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, current) =>
        {
            Assert.Equal(goal.Id, current.Id);
            PassVerification(kernel, current, current.Tasks.Single());
            Assert.Equal(GoalStatus.Verified, current.Status);
            refreshed = true;
            return null;
        });

        loop.Run(fixture.Kernel, fixture.Driver, Width(2), NoStopPath(),
            maxIterations: 1, onlyGoalId: goal.Id.Value);

        Assert.True(refreshed);
        Assert.Equal(1, fixture.LaunchCount(goal));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(goal)).Outcome);
        Assert.Equal(GoalStatus.Verifying, goal.Status);
    }

    [Xunit.Fact]
    public void DocsCompletion_TwoForeignGoals_HoldsAtWidthTwo()
    {
        using var fixture = new AdmissionFixture();
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => [
            new(4611, "aaaaaaaa-foreign", 0, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "run-a"),
            new(4612, "bbbbbbbb-foreign", 1, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "run-a")]);
        var goal = fixture.CreateGoal();
        var refreshed = false;
        BatchTickSummary? tick = null;
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, current) =>
        {
            Assert.Equal(goal.Id, current.Id);
            PassVerification(kernel, current, current.Tasks.Single());
            Assert.Equal(GoalStatus.Verified, current.Status);
            refreshed = true;
            return null;
        });

        loop.Run(fixture.Kernel, fixture.Driver, Width(2), NoStopPath(),
            maxIterations: 1, onlyGoalId: goal.Id.Value, onTick: current => tick = current);

        Assert.True(refreshed);
        Assert.Equal(0, fixture.LaunchCount(goal));
        Assert.Empty(fixture.Attempts(goal));
        Assert.Equal(GoalStatus.Verified, goal.Status);
        Assert.Contains(tick!.ProgressLines!, line =>
            line.Contains($"GOAL goal={goal.Id.Value[..8]} result=held state=Verified", StringComparison.Ordinal) &&
            line.Contains("acceptance_width_2_reached", StringComparison.Ordinal));
        Assert.StartsWith("acceptance width 2 reached; live acceptance occupants goal:",
            Held(fixture.Driver.AdvanceOnce(goal, Width(2))).Reason);
    }

    [Xunit.Fact]
    public void OwnRunningAttempt_WidthOne_ObservesWithoutLaunchingAgain()
    {
        using var fixture = new AdmissionFixture();
        var goal = fixture.CreateGoal();
        PassVerification(fixture.Kernel, goal, goal.Tasks.Single());
        fixture.Driver.BeginTick(fixture.Kernel, 1);
        var first = fixture.Driver.AdvanceOnce(goal, Width(1));
        var attempt = Assert.Single(fixture.Attempts(goal));
        Assert.Equal(GoalLifecycleState.Verifying, Held(first).State);

        var second = fixture.Driver.AdvanceOnce(goal, Width(1));

        Assert.Equal(GoalLifecycleState.Verifying, Held(second).State);
        Assert.Equal($"Acceptance verification running in background; attempt={attempt.AttemptId}.",
            Held(second).Reason);
        Assert.Equal(1, fixture.LaunchCount(goal));
        Assert.Equal(attempt.AttemptId, Assert.Single(fixture.Attempts(goal)).AttemptId);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(goal)).Outcome);
    }

    [Xunit.Fact]
    public void MissingAttempt_OccupiedWidthOne_PreservesVerifyingHoldState()
    {
        using var fixture = new AdmissionFixture();
        var occupant = fixture.StartOccupant();
        var goal = fixture.CreateGoal();
        PassVerification(fixture.Kernel, goal, goal.Tasks.Single());
        fixture.Kernel.BeginGoalAcceptanceVerification(goal.Id, "Previously tracked attempt is missing");
        fixture.Driver.BeginTick(fixture.Kernel, 1);

        var result = fixture.Driver.AdvanceOnce(goal, Width(1));

        Assert.Equal(GoalLifecycleState.Verifying, Held(result).State);
        Assert.Equal(WidthReason(occupant), Held(result).Reason);
        Assert.Equal(GoalStatus.Verifying, goal.Status);
        Assert.Empty(fixture.Attempts(goal));
        Assert.Equal(0, fixture.LaunchCount(goal));
    }

    [Xunit.Fact]
    public void TwoDocsCompletions_SameTickWidthOne_FreshCensusAdmitsOnlyOne()
    {
        using var fixture = new AdmissionFixture();
        var goals = new[] { fixture.CreateGoal(), fixture.CreateGoal() };
        BatchTickSummary? tick = null;
        var completed = new HashSet<GoalId>();
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, goal) =>
        {
            Assert.NotEqual(GoalStatus.Verified, goal.Status);
            PassVerification(kernel, goal, goal.Tasks.Single());
            completed.Add(goal.Id);
            return null;
        });

        loop.Run(fixture.Kernel, fixture.Driver, Width(1), NoStopPath(),
            maxIterations: 1, onTick: current => tick = current);

        Assert.Equal(2, completed.Count);
        var admitted = Assert.Single(goals.Where(goal => fixture.LaunchCount(goal) == 1));
        var held = Assert.Single(goals.Where(goal => fixture.LaunchCount(goal) == 0));
        Assert.Equal(GoalStatus.Verifying, admitted.Status);
        Assert.Equal(GoalStatus.Verified, held.Status);
        Assert.Single(fixture.Attempts(admitted));
        Assert.Empty(fixture.Attempts(held));
        Assert.Contains(tick!.ProgressLines!, line =>
            line.Contains($"GOAL goal={held.Id.Value[..8]} result=held state=Verified", StringComparison.Ordinal) &&
            line.Contains("acceptance_width_1_reached", StringComparison.Ordinal) &&
            line.Contains($"goal:{admitted.Id.Value[..8]}", StringComparison.Ordinal));
    }

    [Xunit.Fact]
    public void CensusUnavailable_NewAttempt_HoldsWithoutLaunching()
    {
        using var fixture = new AdmissionFixture();
        var goal = fixture.CreateGoal();
        PassVerification(fixture.Kernel, goal, goal.Tasks.Single());
        fixture.Driver.BeginTick(fixture.Kernel, 1);
        using var failingProbe = GateLoadContextProbe.PushLiveGateOccupantProbe(
            () => throw new IOException("fixture census unreadable"));

        var result = fixture.Driver.AdvanceOnce(goal, Width(1));

        Assert.Equal(GoalLifecycleState.Verified, Held(result).State);
        Assert.Equal("live acceptance census unavailable: fixture_census_unreadable; retry on next conduct tick",
            Held(result).Reason);
        Assert.Empty(fixture.Attempts(goal));
        Assert.Equal(0, fixture.LaunchCount(goal));
    }

    [Xunit.Fact]
    public void FreeSlot_YoungerVisitedFirst_SeniorReceivesSlot()
    {
        using var fixture = new AdmissionFixture();
        var (senior, younger) = fixture.CreateVerifiedPair();
        fixture.Driver.BeginTick(fixture.Kernel, 1);

        var held = Held(fixture.Driver.AdvanceOnce(younger, Width(1)));
        Assert.Equal(GoalLifecycleState.Verified, held.State);
        Assert.Equal(GoalStatus.Verified, younger.Status);
        Assert.Equal(0, fixture.LaunchCount(younger));
        Assert.Empty(fixture.Attempts(younger));

        var admitted = Held(fixture.Driver.AdvanceOnce(senior, Width(1)));
        Assert.Equal(GoalLifecycleState.Verifying, admitted.State);
        Assert.Equal(1, fixture.LaunchCount(senior));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(senior)).Outcome);
    }

    [Xunit.Fact]
    public void FreeSlot_SkippedGoal_ReasonNamesSeniorNotWidth()
    {
        using var fixture = new AdmissionFixture();
        var (senior, younger) = fixture.CreateVerifiedPair();
        fixture.Driver.BeginTick(fixture.Kernel, 1);

        var held = Held(fixture.Driver.AdvanceOnce(younger, Width(1)));
        var decision = Assert.IsType<PolicyDecisionRecord>(held.Decision);
        Assert.Equal("Hold", decision.Action);
        Assert.Equal(6, decision.Rung);
        Assert.Equal("acceptance-width-admission", decision.DiscriminatingEvidence);
        Assert.Contains(senior.Id.Value, decision.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("acceptance width", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(decision.Reason, held.Reason);
    }

    [Xunit.Fact]
    public void FreeSlot_SeniorWithLiveAttempt_AdmitsYounger()
    {
        using var fixture = new AdmissionFixture();
        var (senior, younger) = fixture.CreateVerifiedPair();
        var policy = Width(2);
        fixture.Driver.BeginTick(fixture.Kernel, 1);
        Assert.Equal(GoalLifecycleState.Verified, Held(fixture.Driver.AdvanceOnce(younger, policy)).State);

        // Record the launch before the goal lifecycle observes it so the senior stays in the Verified set.
        var candidate = Assert.IsType<ConductorParallelAcceptanceCandidate>(
            fixture.Driver.TryBuildParallelAcceptanceCandidate(senior, policy, slotIndex: 0, out _));
        var started = fixture.Coordinator.Evaluate(candidate, policy, (_, _, _, _, _) =>
            throw new InvalidOperationException("Expected the fixture to launch an owned process."));
        Assert.Equal(ConductorParallelAcceptanceAttemptDecisionKind.Started, started.Kind);
        Assert.Single(fixture.Coordinator.GetCapacityReservingAttempts([senior.Id.Value]));
        Assert.Equal(GoalStatus.Verified, senior.Status);

        var admitted = Held(fixture.Driver.AdvanceOnce(younger, policy));
        Assert.Equal(GoalLifecycleState.Verifying, admitted.State);
        Assert.Equal(1, fixture.LaunchCount(younger));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(younger)).Outcome);
    }

    [Xunit.Fact]
    public void FreeSlot_SeniorWithOperatorOwnedRepairHold_AdmitsYounger()
    {
        using var fixture = new AdmissionFixture(goal => (RepairBranch(goal), RepairMain));
        var (senior, younger) = fixture.CreateVerifiedPair();
        var policy = Width(1);
        fixture.Driver.BeginTick(fixture.Kernel, 1);
        Assert.Equal(GoalLifecycleState.Verified, Held(fixture.Driver.AdvanceOnce(younger, policy)).State);

        fixture.SeedOperatorOwnedRepairHold(senior);
        Assert.Null(fixture.Driver.TryBuildParallelAcceptanceCandidate(senior, policy, slotIndex: 0, out var decline));
        Assert.Equal(SoloHoldReasons.RepairEvidenceRequired, decline);
        Assert.Equal(GoalStatus.Verified, senior.Status);

        var admitted = Held(fixture.Driver.AdvanceOnce(younger, policy));
        Assert.Equal(GoalLifecycleState.Verifying, admitted.State);
        Assert.Equal(1, fixture.LaunchCount(younger));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(younger)).Outcome);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void FreeSlot_SeniorOutOfScopeOrEscalated_AdmitsYounger(bool runOnlyYounger)
    {
        using var fixture = new AdmissionFixture();
        var senior = fixture.CreateGoal();
        var younger = fixture.CreateGoal();
        var verifiedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        PassVerificationAt(fixture.Kernel, senior, senior.Tasks.Single(), verifiedAt);
        Assert.Equal(GoalStatus.Verified, senior.Status);
        if (!runOnlyYounger)
        {
            fixture.Kernel.RecordGoalPolicyDecision(senior.Id, "Operator review is required.",
                new ConductorTickOutcomePayload("Escalated", "Verified", nameof(ConductorEscalationKind.AcceptanceVerificationFailed)));
        }

        var refreshed = false;
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, goal) =>
        {
            Assert.Equal(younger.Id, goal.Id);
            Assert.NotEqual(GoalStatus.Verified, goal.Status);
            PassVerificationAt(kernel, goal, goal.Tasks.Single(), verifiedAt.AddMinutes(1));
            refreshed = true;
            return null;
        });

        var result = loop.Run(fixture.Kernel, fixture.Driver, Width(1), NoStopPath(),
            maxIterations: 1, onlyGoalId: runOnlyYounger ? younger.Id.Value : null);

        Assert.True(refreshed);
        Assert.Equal(runOnlyYounger ? 0 : 1, result.Escalated);
        Assert.Equal(GoalStatus.Verified, senior.Status);
        Assert.Equal(0, fixture.LaunchCount(senior));
        Assert.Empty(fixture.Attempts(senior));
        Assert.Equal(GoalStatus.Verifying, younger.Status);
        Assert.Equal(1, fixture.LaunchCount(younger));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
            Assert.Single(fixture.Attempts(younger)).Outcome);
    }

    private static readonly string RepairMain = new('a', 40);

    private static string RepairBranch(Goal goal) => goal.Id.Value.PadRight(40, '0');

    private static ConductorAutonomyPolicy Width(int width)
        => ConductorAutonomyPolicy.Conservative with { AcceptanceWidth = width };

    private static ConductorAdvanceOutcome.Held Held(ConductorAdvanceResult result)
        => Assert.IsType<ConductorAdvanceOutcome.Held>(result.Outcome);

    [Xunit.Fact]
    public void DocsCompletion_SixForeignProjectPids_AdmitsAtWidthOne()
    {
        var ownDirectory = Path.Combine(Path.GetTempPath(), $"mcg-own-{Guid.NewGuid():N}");
        var foreignDirectory = Path.Combine(Path.GetTempPath(), $"mcg-foreign-{Guid.NewGuid():N}");
        AssertProjectOwnerCompletionTick(ownDirectory, foreignDirectory, expectLaunch: true);
    }

    [Xunit.Theory]
    [Xunit.InlineData(true)]
    [Xunit.InlineData(false)]
    public void DocsCompletion_SixOwnOrUnknownProjectPids_HoldsAtWidthOne(bool ownOwner)
    {
        var ownDirectory = Path.Combine(Path.GetTempPath(), $"mcg-own-{Guid.NewGuid():N}");
        var recordedOwner = ownOwner ? ownDirectory.ToUpperInvariant() + Path.DirectorySeparatorChar : null;
        AssertProjectOwnerCompletionTick(ownDirectory, recordedOwner, expectLaunch: false);
    }

    private static void AssertProjectOwnerCompletionTick(
        string ownDirectory, string? recordedOwner, bool expectLaunch)
    {
        using var fixture = new AdmissionFixture();
        using var owner = GateHeartbeatOwner.Push(ownDirectory);
        using var probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() =>
            Enumerable.Range(4701, 6).Select(pid => new GateLoadContextProbe.LiveGateOccupant(
                pid, null, pid - 4701, TimeSpan.Zero,
                RunClass: GateHeartbeatRunClass.Acceptance, RunId: "foreign-train-run",
                OwnerStateDirectory: recordedOwner)).ToArray());
        var goal = fixture.CreateGoal();
        var refreshed = false;
        BatchTickSummary? tick = null;
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, current) =>
        {
            Assert.Equal(goal.Id, current.Id);
            PassVerification(kernel, current, current.Tasks.Single());
            Assert.Equal(GoalStatus.Verified, current.Status);
            refreshed = true;
            return null;
        });

        loop.Run(fixture.Kernel, fixture.Driver, Width(1), NoStopPath(),
            maxIterations: 1, onlyGoalId: goal.Id.Value, onTick: current => tick = current);

        Assert.True(refreshed);
        Assert.NotNull(tick);
        Assert.Equal(expectLaunch ? 1 : 0, fixture.LaunchCount(goal));
        if (expectLaunch)
        {
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
                Assert.Single(fixture.Attempts(goal)).Outcome);
            Assert.Equal(GoalStatus.Verifying, goal.Status);
        }
        else
        {
            Assert.Empty(fixture.Attempts(goal));
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Contains(tick.ProgressLines!, line =>
                line.Contains("acceptance_width_1_reached", StringComparison.Ordinal) &&
                line.Contains("pid:4701", StringComparison.Ordinal));
        }
    }

    private static string WidthReason(Goal occupant)
        => $"acceptance width 1 reached; live acceptance occupants goal:{occupant.Id.Value[..8]}; retry on next conduct tick";

    private static void AssertCompletionTick(int width, bool withOccupant, bool expectLaunch)
    {
        using var fixture = new AdmissionFixture();
        var occupant = withOccupant ? fixture.StartOccupant() : null;
        var goal = fixture.CreateGoal();
        var refreshed = false;
        BatchTickSummary? tick = null;
        var loop = new ConductorBatchLoop(refreshGoalDispatchesBeforeAdvance: (kernel, current) =>
        {
            Assert.Equal(goal.Id, current.Id);
            Assert.NotEqual(GoalStatus.Verified, current.Status);
            PassVerification(kernel, current, current.Tasks.Single());
            Assert.Equal(GoalStatus.Verified, current.Status);
            refreshed = true;
            return null;
        });

        loop.Run(fixture.Kernel, fixture.Driver, Width(width), NoStopPath(),
            maxIterations: 1, onlyGoalId: goal.Id.Value, onTick: current => tick = current);

        Assert.True(refreshed);
        Assert.NotNull(tick);
        if (expectLaunch)
        {
            Assert.Equal(1, fixture.LaunchCount(goal));
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
                Assert.Single(fixture.Attempts(goal)).Outcome);
            Assert.Equal(GoalStatus.Verifying, goal.Status);
            Assert.Contains(tick.ProgressLines!, line =>
                line.Contains($"GOAL goal={goal.Id.Value[..8]} result=held state=Verifying", StringComparison.Ordinal) &&
                line.Contains("Acceptance_verification_running_in_background", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(0, fixture.LaunchCount(goal));
            Assert.Empty(fixture.Attempts(goal));
            Assert.Equal(GoalStatus.Verified, goal.Status);
            Assert.Contains(tick.ProgressLines!, line =>
                line.Contains($"GOAL goal={goal.Id.Value[..8]} result=held state=Verified", StringComparison.Ordinal) &&
                line.Contains("acceptance_width_1_reached", StringComparison.Ordinal) &&
                line.Contains($"goal:{occupant!.Id.Value[..8]}", StringComparison.Ordinal));
            // The driver exposes the unsanitized reason through the same decision on another advance.
            Assert.Equal(WidthReason(occupant!), Held(fixture.Driver.AdvanceOnce(goal, Width(width))).Reason);
        }

        if (occupant is not null)
        {
            Assert.Equal(1, fixture.LaunchCount(occupant));
            Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running,
                Assert.Single(fixture.Attempts(occupant)).Outcome);
        }
    }

    [Xunit.Fact]
    public void FullWidth_HoldsBeforeResolvingHeads()
    {
        using var fixture = new AdmissionFixture();
        var occupant = fixture.StartOccupant();
        var waiter = fixture.CreateGoal();
        PassVerification(fixture.Kernel, waiter, waiter.Tasks.Single());
        fixture.Driver.BeginTick(fixture.Kernel, 1);

        var held = Held(fixture.Driver.AdvanceOnce(waiter, Width(1)));

        Assert.Equal(GoalLifecycleState.Verified, held.State);
        Assert.Equal(WidthReason(occupant), held.Reason);
        Assert.Equal(0, fixture.HeadResolutionCount(waiter));
        Assert.Equal(0, fixture.RebaseCount(waiter));
        Assert.Equal(0, fixture.LaunchCount(waiter));
        Assert.Empty(fixture.Attempts(waiter));
    }

    [Xunit.Fact]
    public void FreeWidth_OnlySeniorIntegratesAndLaunchesOnce()
    {
        using var fixture = new AdmissionFixture();
        var (senior, younger) = fixture.CreateVerifiedPair();
        fixture.Driver.BeginTick(fixture.Kernel, 1);

        Assert.Equal(GoalLifecycleState.Verified, Held(fixture.Driver.AdvanceOnce(younger, Width(1))).State);
        Assert.Equal(0, fixture.HeadResolutionCount(younger));
        Assert.Equal(0, fixture.RebaseCount(younger));
        Assert.Equal(0, fixture.LaunchCount(younger));

        Assert.Equal(GoalLifecycleState.Verifying, Held(fixture.Driver.AdvanceOnce(senior, Width(1))).State);
        Assert.True(fixture.HeadResolutionCount(senior) > 0);
        Assert.Equal(1, fixture.RebaseCount(senior));
        Assert.Equal(1, fixture.LaunchCount(senior));
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Running, Assert.Single(fixture.Attempts(senior)).Outcome);
    }

    [Xunit.Fact]
    public void LiveAttempt_ObservesSameAttemptWithoutReintegrating()
    {
        using var fixture = new AdmissionFixture();
        var goal = fixture.StartOccupant();
        var attempt = Assert.Single(fixture.Attempts(goal));
        var resolutions = fixture.HeadResolutionCount(goal);

        var held = Held(fixture.Driver.AdvanceOnce(goal, Width(1)));

        Assert.Equal(GoalLifecycleState.Verifying, held.State);
        Assert.Equal($"Acceptance verification running in background; attempt={attempt.AttemptId}.", held.Reason);
        Assert.True(fixture.HeadResolutionCount(goal) > resolutions);
        Assert.Equal(1, fixture.RebaseCount(goal));
        Assert.Equal(1, fixture.LaunchCount(goal));
        Assert.Equal(attempt.AttemptId, Assert.Single(fixture.Attempts(goal)).AttemptId);
    }

    private sealed class AdmissionFixture : IDisposable
    {
        private readonly string _attemptRoot = CreateTempDirectory("mcg-fallback-width-admission");
        private readonly IDisposable _probe = GateLoadContextProbe.PushLiveGateOccupantProbe(() => []);
        private readonly Dictionary<string, int> _launchCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _headResolutions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _rebases = new(StringComparer.Ordinal);
        private int _nextProcessId = 9800;

        internal AgentOrchestratorKernel Kernel { get; } = new();
        internal ConductorParallelAcceptanceAttemptCoordinator Coordinator { get; }
        internal ConductorDriver Driver { get; }

        internal AdmissionFixture(Func<Goal, (string? BranchHeadSha, string? MainHeadSha)>? resolveAcceptanceHeads = null)
        {
            Coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                _attemptRoot, Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                isProcessAlive: _ => true,
                launchOwnedProcess: launch =>
                {
                    var id = launch.Attempt.GoalId;
                    _launchCounts[id] = _launchCounts.GetValueOrDefault(id) + 1;
                    return new ConductorParallelAcceptanceOwnedProcessLaunchResult(++_nextProcessId);
                });
            Driver = MakeDriver(
                getFacts: _ => new GoalLifecycleFacts(WorkspaceExists: true),
                runAcceptanceWithSlot: (_, _) => AcceptanceVerificationSummary.PassedWithNoUnmetCriteria,
                getLandingFileScopes: _ => ["docs/test-audit/critical-lanes-2026-10.md"],
                parallelAcceptanceAttemptCoordinator: Coordinator,
                rebaseOntoMain: goal =>
                {
                    _rebases[goal.Id.Value] = RebaseCount(goal) + 1;
                    return DefaultRebaseSuccess();
                },
                resolveAcceptanceHeads: goal =>
                {
                    _headResolutions[goal.Id.Value] = HeadResolutionCount(goal) + 1;
                    return resolveAcceptanceHeads?.Invoke(goal) ?? (null, null);
                });
        }

        internal Goal CreateGoal() => GoalLifecycleCommands.CreateAndActivateSimpleGoal(
            Kernel, DefaultAgents(), "Update docs/test-audit/critical-lanes-2026-10.md");

        internal (Goal Senior, Goal Younger) CreateVerifiedPair()
        {
            var senior = CreateGoal();
            var younger = CreateGoal();
            var verifiedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            PassVerificationAt(Kernel, senior, senior.Tasks.Single(), verifiedAt);
            PassVerificationAt(Kernel, younger, younger.Tasks.Single(), verifiedAt.AddMinutes(1));
            Assert.Equal(GoalStatus.Verified, senior.Status);
            Assert.Equal(GoalStatus.Verified, younger.Status);
            return (senior, younger);
        }

        internal void SeedOperatorOwnedRepairHold(Goal goal)
        {
            var workspace = OrchestratorWorkspace.ForProject("fallback-width-admission", Path.Combine(_attemptRoot, "repo"),
                dataRootDirectory: Path.Combine(_attemptRoot, "data"));
            Directory.CreateDirectory(workspace.OrchestratorDirectory);
            var store = new SoloBaselineRepairStore(Path.Combine(workspace.OrchestratorDirectory, SoloBaselineRepairStore.FileName));
            var finding = SoloRepairReplaySupport.Finding() with
            {
                Candidate = RepairBranch(goal), Main = RepairMain, Baseline = RepairMain, Inherited = false,
                Proof = null, Reason = "Unresolved verifier evidence"
            };
            store.Retain(goal.Id.Value, [finding]);
            var pair = new SoloRepairAttributionPair(goal.Id.Value, SoloBaselineRepairStore.AttributionFindingKey(finding),
                RepairBranch(goal), RepairMain);
            var clock = new SoloRepairCheckTestDatabase.ManualClock();
            var wait = new SoloRepairAttributionEvent.WaitObserved(pair, Guid.NewGuid(), finding.Reason!);
            Assert.Equal(SoloRepairAttributionState.AttributionWaiting, SoloBaselineRepairTransitions.Apply(store, wait, clock).State);
            clock.Advance(TimeSpan.FromDays(1));
            Assert.Equal(SoloRepairAttributionState.AttributionEscalated,
                SoloBaselineRepairTransitions.Apply(store, wait with { Tick = Guid.NewGuid() }, clock).State);

            static GateReadyCandidateRevisionPair ReadRevisions(Goal current) => new(RepairBranch(current), RepairMain);
            var repair = new SoloBaselineRepairCoordinator(workspace, Kernel, new ConductorDriverFixture.FakeAcceptanceVerifier(),
                ReadRevisions, _ => null, () => throw new InvalidOperationException("Unexpected repair routing."),
                _ => new(WorkspaceExists: true), (_, _, _, _) => LandingEscalationWriteResult.CompletedWithoutExternalSinks,
                (_, _) => throw new InvalidOperationException("Unexpected repair verification."),
                readRecheckScope: (_, _, _) => SoloRepairRecheckScope.Unknown);
            var field = typeof(ConductorDriver).GetField(nameof(ConductorDriver._soloBaselineRepair),
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field.SetValue(Driver, repair);
            Driver.CohortAttributionRevisionReader = ReadRevisions;
        }

        internal Goal StartOccupant()
        {
            var goal = CreateGoal();
            PassVerification(Kernel, goal, goal.Tasks.Single());
            Driver.BeginTick(Kernel, 0);
            Assert.Equal(GoalLifecycleState.Verifying, Held(Driver.AdvanceOnce(goal, Width(1))).State);
            Assert.Single(Coordinator.GetCapacityReservingAttempts([goal.Id.Value]));
            return goal;
        }

        internal int HeadResolutionCount(Goal goal) => _headResolutions.GetValueOrDefault(goal.Id.Value);
        internal int RebaseCount(Goal goal) => _rebases.GetValueOrDefault(goal.Id.Value);

        internal int LaunchCount(Goal goal) => _launchCounts.GetValueOrDefault(goal.Id.Value);

        internal IReadOnlyList<ConductorParallelAcceptanceAttempt> Attempts(Goal goal)
            => Coordinator.GetUnreconciledAttempts([goal.Id.Value]);

        public void Dispose()
        {
            _probe.Dispose();
            TryDeleteDirectory(_attemptRoot);
        }
    }
}
