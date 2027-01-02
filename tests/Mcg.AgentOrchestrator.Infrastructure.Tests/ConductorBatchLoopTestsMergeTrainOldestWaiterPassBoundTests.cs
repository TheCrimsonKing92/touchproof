using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorBatchLoop;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class ConductorBatchLoopTestsMergeTrainOldestWaiterPassBoundTests(ITestOutputHelper output)
    : ConductorBatchLoopTests(output)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void FreeSlot_GoesToProtectedNormalHeadBeforeAnyTrain(int repetition)
    {
        using var fixture = new Fixture();
        fixture.Tick();
        Assert.Equal(GoalPriority.Normal, fixture.Goals[0].Priority);
        Assert.Empty(fixture.Trains);
        Assert.Equal(fixture.Goals[0].Id, fixture.Solos[0]);
        Assert.Contains(fixture.Lines, line => line.Contains("result=train-declined") &&
            line.Contains("oldest=" + fixture.Goals[0].Id.Value[..8]));
        _ = repetition; // Each run starts with its own fairness history.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreedSlot_UsesSameRuleOnFirstTickAfterRelaunch(bool relaunch)
    {
        using var fixture = new Fixture();
        fixture.Occupied = true;
        fixture.Tick();
        Assert.Empty(fixture.Trains);
        Assert.Empty(fixture.Solos);
        fixture.Occupied = false;
        if (relaunch)
        {
            fixture.Loop = new();
        }
        fixture.Tick();
        Assert.Empty(fixture.Trains);
        Assert.Equal(fixture.Goals[0].Id, fixture.Solos[0]);
    }

    [Fact]
    public void TrainContainingNormalHead_IsAdmitted()
    {
        using var fixture = new Fixture(protectedHead: false);
        fixture.Tick();
        Assert.Equal(fixture.Goals.Select(goal => goal.Id), Assert.Single(fixture.Trains));
        Assert.Empty(fixture.Solos);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=train-declined"));
    }

    [Fact]
    public void OccupiedSlot_LeavesTrainAndSoloAdmissionClosed()
    {
        using var fixture = new Fixture();
        fixture.Occupied = true;
        fixture.Tick();
        Assert.Empty(fixture.Trains);
        Assert.Empty(fixture.Solos);
        Assert.Contains(fixture.Lines, line => line.Contains("acceptance_width_1_reached"));
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=train-skipped") || line.Contains("result=train-declined"));
    }

    [Fact]
    public void SpareCapacity_AdmitsTrainAndProtectedHeadTogether()
    {
        using var fixture = new Fixture();
        fixture.Tick(width: 2);
        Assert.Equal(fixture.Goals.Skip(1).Select(goal => goal.Id), Assert.Single(fixture.Trains));
        Assert.Contains(fixture.Goals[0].Id, fixture.Solos);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=train-declined"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VerifyingHeadWithoutAttempt_LeavesTrainPriorityUnchanged(bool trainsEnabled)
    {
        using var fixture = new Fixture(trainsEnabled: trainsEnabled);
        var head = fixture.Goals[0];
        Assert.True(fixture.Kernel.BeginGoalAcceptanceVerification(head.Id, "verification without an acceptance attempt"));
        Assert.Equal(GoalStatus.Verifying, head.Status);
        Assert.False(fixture.HasAttempt(head));
        Assert.Equal(trainsEnabled, fixture.Driver.MergeTrainsEnabled);

        fixture.Tick();

        if (trainsEnabled)
        {
            Assert.Equal(fixture.Goals.Skip(1).Select(goal => goal.Id), Assert.Single(fixture.Trains));
            Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=train-declined"));
        }
        else
        {
            Assert.Empty(fixture.Trains);
            Assert.Equal(head.Id, fixture.Solos[0]);
            Assert.True(fixture.HasAttempt(head));
        }
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void RepeatedTicks_EmitSkipAndDeclineOnlyOncePerObservation()
    {
        using var fixture = new Fixture(extraProtectedGoal: true);
        for (var tick = 0; tick < 3; tick++)
        {
            var before = fixture.SlotReads;
            fixture.Tick();
            Assert.True(fixture.SlotReads > before, "Each tick must reevaluate acceptance admission.");
        }
        foreach (var goal in new[] { fixture.Goals[0], fixture.Goals[3] })
            Assert.Single(fixture.Lines, line => line.Contains("result=train-skipped") &&
                line.Contains("reason=OwnerProtectedPath") && line.Contains("goal=" + goal.Id.Value[..8]));
        Assert.Single(fixture.Lines, line => line.Contains("result=train-declined"));
        Assert.Empty(fixture.Trains);
        Assert.NotEmpty(fixture.Solos);
    }

    [Fact]
    public void PendingHeadFacts_AllowReadyPeersToTrain()
    {
        using var fixture = new Fixture();
        using var repository = new AdditiveConflictGitFixture(goalId: fixture.Goals[0].Id);
        foreach (var peer in fixture.Goals.Skip(1))
            AdditiveConflictGitFixture.Git(repository.Repository, "update-ref", $"refs/heads/{GoalWorktrees.BranchName(peer.Id)}", repository.OriginalHead);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var reader = new AdmissionFactsTickReader(repository.Repository, "main", (inputs, _) => inputs.Select(input =>
            AdmissionFactsTestData.Fact(input) with { Scope = new(true, fixture.Paths[input.GoalId]) }).ToArray());
        reader.Begin(fixture.Goals.Skip(1), _ => []);
        AdmissionFactsTestData.Wait(reader.Derivation.Completion, "Peer admission facts did not finish.");
        reader.Derivation.BeforeDerive = (input, _) =>
        {
            if (input.GoalId != fixture.Goals[0].Id) return;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(60)), "Pending head derivation was not released.");
        };
        fixture.Driver.AdmissionFacts.Reader = reader;
        try
        {
            reader.Begin(fixture.Goals, _ => []);
            Assert.True(entered.Wait(TimeSpan.FromSeconds(60)), "Head derivation did not enter its pending state.");
            fixture.Tick();
            Assert.Equal(fixture.Goals.Skip(1).Select(goal => goal.Id), Assert.Single(fixture.Trains));
            Assert.DoesNotContain(fixture.Goals[0].Id, fixture.Solos);
            Assert.Contains(fixture.Lines, line => line.Contains("reason=admission-facts-pending goal=" + fixture.Goals[0].Id.Value[..8]));
            Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=train-declined"));
        }
        finally
        {
            release.Set();
            reader.Derivation.Stop();
            AdmissionFactsTestData.Wait(reader.Derivation.Completion, "Pending head derivation did not stop.");
        }
    }

    [Theory]
    [InlineData((int)SoloAcceptanceAdmissionKind.WorkspaceProbeBackoff)]
    [InlineData((int)SoloAcceptanceAdmissionKind.ResourceConflict)]
    [InlineData((int)SoloAcceptanceAdmissionKind.CandidateUnavailable)]
    public void UnavailableSoloHead_DoesNotReserveSlot(int kind)
    {
        using var fixture = new Fixture();
        Assert.False(MergeTrainOldestWaiterPassBound.ShouldDecline(fixture.Goals[0],
            fixture.Goals.Skip(1).Select(goal => goal.Id).ToArray(), false, true, new([]), (_, _) => new((SoloAcceptanceAdmissionKind)kind)));
    }

    [Fact]
    public void HandledOrInflightHead_DoesNotProbeSoloAdmission()
    {
        using var fixture = new Fixture();
        var probes = 0;
        foreach (var state in new[] { (Handled: true, Eligible: true), (Handled: false, Eligible: false) })
            Assert.False(MergeTrainOldestWaiterPassBound.ShouldDecline(fixture.Goals[0],
                fixture.Goals.Skip(1).Select(goal => goal.Id).ToArray(), state.Handled, state.Eligible, new([]),
                (_, _) => { probes++; return new(SoloAcceptanceAdmissionKind.Admissible); }));
        Assert.Equal(0, probes);
    }

    [Fact]
    public void PassedPairReservation_AdmitsBeforeOlderFindingFreeGoal()
    {
        using var fixture = new Fixture(trainsEnabled: false, goalCount: 2);
        var older = fixture.Goals[0];
        var reserved = fixture.Goals[1];
        Assert.All(fixture.Goals, goal => Assert.Equal(GoalStatus.Verified, goal.Status));
        fixture.RecordPassedFinding(reserved);

        fixture.Tick();

        Assert.Equal(reserved.Id, Assert.Single(fixture.Solos));
        Assert.False(fixture.HasAttempt(older));
        Assert.Contains(fixture.Lines, line => IsReservationHold(line, older, reserved, 1));
    }

    [Fact]
    public void PassedPairReservation_PrecedesCompetingMergeTrain()
    {
        using var fixture = new Fixture(protectedHead: false);
        var reserved = fixture.Goals[2];
        fixture.RecordPassedFinding(reserved);

        fixture.Tick();

        Assert.Equal(reserved.Id, Assert.Single(fixture.Solos));
        Assert.Empty(fixture.Trains);
        Assert.All(fixture.Goals[..2], goal =>
            Assert.Contains(fixture.Lines, line => IsReservationHold(line, goal, reserved, 1)));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void PassedPairReservation_ExpiresAfterThreeTicksAndAdmitsHeldGoal()
    {
        using var fixture = new Fixture(trainsEnabled: false, goalCount: 2);
        var older = fixture.Goals[0];
        var reserved = fixture.Goals[1];
        fixture.RecordPassedFinding(reserved);
        fixture.Occupied = true;

        for (var age = 1; age <= 3; age++)
        {
            fixture.Lines.Clear();
            fixture.Tick();
            Assert.Empty(fixture.Solos);
            Assert.Contains(fixture.Lines, line => IsReservationHold(line, older, reserved, age));
            if (age == 1)
            {
                fixture.Occupied = false;
                fixture.BlockedCandidate = reserved.Id;
            }
        }
        Assert.Contains(fixture.Lines, line => line.Contains("result=released reason=expired") &&
            line.Contains($"reserved={reserved.Id.Value[..8]} age=3"));

        fixture.Lines.Clear();
        fixture.BlockedCandidate = null;
        fixture.Tick();

        Assert.Equal(older.Id, fixture.Solos[0]);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=held reason=solo-repair-passed-pair-reservation"));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void PassedPairReservation_ReleasesImmediatelyWhenMainMoves()
    {
        using var fixture = new Fixture(trainsEnabled: false, goalCount: 2);
        var older = fixture.Goals[0];
        var reserved = fixture.Goals[1];
        fixture.RecordPassedFinding(reserved);
        fixture.Occupied = true;
        fixture.Tick();
        Assert.Empty(fixture.Solos);
        Assert.Contains(fixture.Lines, line => IsReservationHold(line, older, reserved, 1));

        fixture.Lines.Clear();
        fixture.Occupied = false;
        fixture.Main = new string('c', 40);
        fixture.Tick();

        Assert.Equal(older.Id, fixture.Solos[0]);
        Assert.Contains(fixture.Lines, line => line.Contains("result=released reason=evidence-not-current") &&
            line.Contains($"reserved={reserved.Id.Value[..8]} age=1"));
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=held reason=solo-repair-passed-pair-reservation"));
    }

    [Fact]
    public void StateMachineDocModelsPassedPairReservation()
    {
        var document = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var m3Inventory = Section("### M3 inventory", "### M4 inventory");
        var m4Inventory = Section("### M4 inventory", "## M1.");
        var m3 = Section("## M3.", "## M4.");
        var m4 = Section("## M4.", "## Gaps");

        Assert.Contains("`SoloRepairPassedPairReservation`", m3Inventory);
        Assert.Contains("`SoloRepairPassedPairReservation`", m4Inventory);
        AssertRow(m3, "Eligible goal", "PassedPairReserved", "SoloRepairPassedPairReservation.Observe");
        AssertRow(m3, "PassedPairReserved", "admitted", "SoloRepairPassedPairReservation.Consume");
        AssertRow(m3, "PassedPairReserved", "no longer current", "SoloRepairPassedPairReservation.Revalidate");
        AssertRow(m3, "PassedPairReserved", "expired", "SoloRepairPassedPairReservation.EndTick");
        AssertRow(m4, "PassedPairPeerHeld", "Pass ends", "ConductorBatchLoop.AdmitSoloAcceptance");
        AssertRow(m4, "PassedPairPeerHeld", "No reservation held", "SoloRepairPassedPairReservation.EndTick");

        string Section(string heading, string next)
        {
            var start = document.IndexOf(heading, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing {heading}");
            var end = document.IndexOf(next, start, StringComparison.Ordinal);
            Assert.True(end > start, $"Missing {next} after {heading}");
            return document[start..end];
        }

        static void AssertRow(string section, string state, string exit, string writer) =>
            Assert.Contains(section.Split('\n'), row => row.StartsWith('|') &&
                row.Contains(state) && row.Contains(exit) && row.Contains(writer) && row.Contains("3-tick"));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void ExpirySeatsFourthGoal()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4);
        var reserved = fixture.Goals[3];
        ExpireReservation(fixture, reserved);

        fixture.Tick();

        var train = Assert.Single(fixture.Trains);
        Assert.Contains(reserved.Id, train);
        Assert.Contains(fixture.Goals[0].Id, train);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=not-seated"));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void ExpiryLogsExclusionOnce()
    {
        using var fixture = new Fixture();
        var reserved = fixture.Goals[0];
        ExpireReservation(fixture, reserved);

        fixture.Tick();

        var line = Assert.Single(fixture.Lines, entry => entry.Contains("result=not-seated"));
        Assert.Contains($"reserved={reserved.Id.Value[..8]} filter=OwnerProtectedPath", line);
        Assert.DoesNotContain(reserved.Id, fixture.Trains.SelectMany(train => train));
        fixture.Lines.Clear();
        fixture.Tick();
        Assert.DoesNotContain(fixture.Lines, entry => entry.Contains("result=not-seated"));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void ExpiryLogsBypassSeniorityOnce()
    {
        using var fixture = new Fixture(protectedHead: false);
        var reserved = fixture.Goals[2];
        ExpireReservation(fixture, reserved);
        var senior = fixture.Goals[0].Id;
        fixture.Loop.BypassSeniority.RecordRepairPendingOldest(senior);
        fixture.Loop.BypassSeniority.RecordAdmission(fixture.Goals[1].Id, senior, 0, []);

        fixture.Tick();

        Assert.Empty(fixture.Trains);
        var line = Assert.Single(fixture.Lines, entry => entry.Contains("result=not-seated"));
        Assert.Contains($"reserved={reserved.Id.Value[..8]} filter=bypass-seniority", line);
        fixture.Lines.Clear();
        fixture.Tick();
        Assert.DoesNotContain(fixture.Lines, entry => entry.Contains("result=not-seated"));
    }

    private const string ReleaseLine = "result=released reason=repeated-unseated";

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void RepeatedUnseatedExpiries_ReleaseReservationOnce()
    {
        using var fixture = new Fixture(protectedHead: false, extraProtectedGoal: true);
        RepeatExclusions(fixture, SoloRepairPassedPairReservation.PassedPairReservationExpiryBound);
        AssertReleasedAtCapacity(fixture);
        AssertReleasedAtCapacity(fixture);
        var line = Assert.Single(fixture.Lines, entry => entry.Contains(ReleaseLine));
        Assert.Contains($"reserved={fixture.Goals[3].Id.Value[..8]} filter=OwnerProtectedPath", line);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void RelaunchedReservation_KeepsReleaseWithoutSecondLine()
    {
        using var fixture = new Fixture(protectedHead: false, extraProtectedGoal: true);
        RepeatExclusions(fixture, SoloRepairPassedPairReservation.PassedPairReservationExpiryBound);
        AssertReleasedAtCapacity(fixture);
        Assert.Single(fixture.Lines, entry => entry.Contains(ReleaseLine));
        fixture.Lines.Clear();
        fixture.Relaunch();
        AssertReleasedAtCapacity(fixture);
        AssertReleasedAtCapacity(fixture);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains(ReleaseLine));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void Acquisition_QueuesReleaseWithoutMarkingItReported()
    {
        using var fixture = new Fixture();
        var goal = fixture.Goals[0];
        fixture.RecordPassedFinding(goal);
        SeedRelease(fixture, goal);
        var reservation = fixture.Loop.PassedPairReservation;
        var reader = MergeTrainAcceptanceStore.OpenReadOnly(fixture.StorePath);
        var before = File.ReadAllBytes(fixture.StorePath);
        var releases = new List<(GoalId Goal, string Filter)>();

        reservation.ObserveAcquisition(fixture.Driver, null, [goal], (_, _) => true,
            fixture.Lines.Add, reader.ReadReservationStreak, releases);

        Assert.Null(reservation.GoalId);
        Assert.Equal((goal.Id, "OwnerProtectedPath"), Assert.Single(releases));
        Assert.Equal(before, File.ReadAllBytes(fixture.StorePath));
        Assert.False(fixture.Store.ReadReservationStreak(goal.Id).Reported);
    }

    private static void RepeatExclusions(Fixture fixture, int count)
    {
        // Keep the oldest waiter on the train so its solo priority cannot veto the train.
        var goal = fixture.Goals[3];
        for (var cycle = 1; cycle <= count; cycle++)
        {
            fixture.Trains.Clear();
            fixture.Main = new string((char)('a' + cycle), 40);
            ExpireReservation(fixture, goal);
            // The train takes the only slot before the loop refreshes capacity for solo admission.
            fixture.OccupySlotOnTrain = true;
            fixture.Tick();
            fixture.Occupied = false;
            Assert.DoesNotContain(goal.Id, fixture.Solos);
            Assert.DoesNotContain(goal.Id, Assert.Single(fixture.Trains));
            Assert.Single(fixture.Lines, line => line.Contains("result=not-seated") && line.Contains("filter=OwnerProtectedPath"));
            Assert.Equal(cycle, fixture.Store.ReadReservationStreak(goal.Id).Count);
        }
    }

    private static void AssertReleasedAtCapacity(Fixture fixture)
    {
        fixture.Main = new string((char)(fixture.Main[0] + 1), 40);
        var goal = fixture.Goals[3];
        fixture.RecordPassedFinding(goal);
        // Keep the episode alive across observations. A successful solo admission resets it.
        fixture.Occupied = true;
        var start = fixture.Lines.Count;
        fixture.Tick();
        var progress = fixture.Lines.Skip(start).ToArray();
        Assert.Null(fixture.Loop.PassedPairReservation.GoalId);
        Assert.DoesNotContain(progress, line => line.Contains("reason=solo-repair-passed-pair-reservation"));
        Assert.Contains(progress, line => line.Contains("acceptance_width_1_reached"));
        Assert.Equal(SoloRepairPassedPairReservation.PassedPairReservationExpiryBound,
            fixture.Store.ReadReservationStreak(goal.Id).Count);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void StreakBelowBound_LeavesReservationUnchanged()
    {
        using var fixture = new Fixture(protectedHead: false, extraProtectedGoal: true);
        RepeatExclusions(fixture, SoloRepairPassedPairReservation.PassedPairReservationExpiryBound - 1);
        AssertCanReserve(fixture, fixture.Goals[3]);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void TrainSeat_ResetsStreakAndAllowsReservation()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4);
        var goal = fixture.Goals[0];
        fixture.RecordPassedFinding(goal);
        SeedRelease(fixture, goal);
        fixture.Tick();
        Assert.Contains(goal.Id, Assert.Single(fixture.Trains));
        Assert.Equal(0, fixture.Store.ReadReservationStreak(goal.Id).Count);
        AssertCanReserve(fixture, goal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void SoloAdmission_ResetsStreakAndAllowsReservation()
    {
        using var fixture = new Fixture(trainsEnabled: false, goalCount: 2);
        var goal = fixture.Goals[0];
        fixture.RecordPassedFinding(goal);
        SeedRelease(fixture, goal);
        fixture.Tick();
        Assert.Contains(goal.Id, fixture.Solos);
        Assert.Equal(0, fixture.Store.ReadReservationStreak(goal.Id).Count);
        AssertCanReserve(fixture, goal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void EnvironmentHoldBeforeTrainStart_PreservesReleasedStreak()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4) { EnvironmentHoldOnTrain = true };
        var goal = fixture.Goals[0];
        fixture.RecordPassedFinding(goal);
        SeedRelease(fixture, goal);
        fixture.Tick();

        Assert.Contains(goal.Id, Assert.Single(fixture.Trains));
        Assert.DoesNotContain(goal.Id, fixture.Solos);
        Assert.Equal(SoloRepairPassedPairReservation.PassedPairReservationExpiryBound,
            fixture.Store.ReadReservationStreak(goal.Id).Count);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void PreStartHold_KeepsExpiredSeatPendingAndPreservesStreak()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4) { EnvironmentHoldOnTrain = true };
        var goal = ExpireWithStreak(fixture);
        fixture.Tick();
        Assert.Contains(goal.Id, Assert.Single(fixture.Trains));
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=not-seated"));
        Assert.Equal(1, fixture.Store.ReadReservationStreak(goal.Id).Count);

        var reservation = fixture.Loop.PassedPairReservation;
        Assert.NotNull(reservation.BeginGroupedPass(fixture.Driver, true, 5, fixture.Lines));
        fixture.EnvironmentHoldOnTrain = false;
        fixture.Trains.Clear();
        fixture.Tick();
        AssertSeated(fixture, goal);
        Assert.Null(reservation.BeginGroupedPass(fixture.Driver, true, 6, fixture.Lines));
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void InFlightGate_ResolvesExpiredSeatAndResetsStreak()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4) { InFlightOnTrain = true };
        var goal = ExpireWithStreak(fixture);
        fixture.Tick();
        AssertSeated(fixture, goal);
        fixture.BlockedCandidate = goal.Id;
        fixture.Tick();
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=not-seated"));
        Assert.Equal(0, fixture.Store.ReadReservationStreak(goal.Id).Count);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void FinishedGateWithReceipt_ResolvesExpiredSeatAndResetsStreak()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4) { RecordTrainReceipt = true };
        var goal = ExpireWithStreak(fixture);
        fixture.Tick();
        AssertSeated(fixture, goal);
    }

    [Fact(Timeout = TestHangGuard.WholeTestMilliseconds)]
    [Trait("Category", "CrossTick")]
    public void StartedGateWithoutMembers_ResolvesExpiredSeatWithExclusion()
    {
        using var fixture = new Fixture(protectedHead: false, goalCount: 4);
        var goal = ExpireWithStreak(fixture);
        var reservation = fixture.Loop.PassedPairReservation;
        Assert.NotNull(reservation.BeginGroupedPass(fixture.Driver, true, 4, fixture.Lines));
        var run = new ConductorMergeTrainRunResult(null, new Dictionary<string, ConductorAdvanceResult>(), [], "empty");
        reservation.RecordTrainResult(fixture.Driver, new([]), run);
        Assert.NotNull(reservation.BeginGroupedPass(fixture.Driver, true, 5, fixture.Lines));
        reservation.RecordTrainResult(fixture.Driver, new([]), run with { GateStarted = true });
        Assert.Null(reservation.CurrentSeat);
        Assert.Contains(fixture.Lines, line => line.Contains("filter=train-run-no-members"));
        Assert.Equal(2, fixture.Store.ReadReservationStreak(goal.Id).Count);
    }

    private static Goal ExpireWithStreak(Fixture fixture)
    {
        var goal = fixture.Goals[3];
        ExpireReservation(fixture, goal);
        fixture.Store.ReservationStreakWriter!.Increment(goal.Id, "OwnerProtectedPath");
        return goal;
    }

    private static void AssertSeated(Fixture fixture, Goal goal)
    {
        Assert.Contains(goal.Id, Assert.Single(fixture.Trains));
        Assert.Null(fixture.Loop.PassedPairReservation.CurrentSeat);
        Assert.Equal(0, fixture.Store.ReadReservationStreak(goal.Id).Count);
        Assert.DoesNotContain(fixture.Lines, line => line.Contains("result=not-seated"));
    }

    private static void SeedRelease(Fixture fixture, Goal goal)
    {
        for (var i = 0; i < SoloRepairPassedPairReservation.PassedPairReservationExpiryBound; i++)
            fixture.Store.ReservationStreakWriter!.Increment(goal.Id, "OwnerProtectedPath");
    }

    private static void AssertCanReserve(Fixture fixture, Goal goal)
    {
        fixture.Main = new string('f', 40);
        fixture.RecordPassedFinding(goal);
        fixture.Lines.Clear();
        fixture.Occupied = true;
        fixture.Tick();
        Assert.Equal(goal.Id, fixture.Loop.PassedPairReservation.GoalId);
        Assert.Contains(fixture.Lines, line => IsReservationHold(line, fixture.Goals[1], goal, 1));
    }

    private static void ExpireReservation(Fixture fixture, Goal reserved)
    {
        fixture.RecordPassedFinding(reserved);
        fixture.Occupied = true;
        var peer = fixture.Goals.First(goal => goal.Id != reserved.Id);
        for (var age = 1; age <= 3; age++)
        {
            fixture.Lines.Clear();
            fixture.Tick();
            Assert.Empty(fixture.Trains);
            Assert.Contains(fixture.Lines, line => IsReservationHold(line, peer, reserved, age));
            fixture.Occupied = false;
            fixture.BlockedCandidate = reserved.Id;
        }
        Assert.Contains(fixture.Lines, line => line.Contains("result=released reason=expired") &&
            line.Contains($"reserved={reserved.Id.Value[..8]} age=3"));
        fixture.Lines.Clear();
        fixture.BlockedCandidate = null;
    }

    private static bool IsReservationHold(string line, Goal goal, Goal reserved, int age) =>
        line.Contains($"result=held reason=solo-repair-passed-pair-reservation goal={goal.Id.Value[..8]} " +
            $"reserved={reserved.Id.Value[..8]} age={age}/3");

    [Fact]
    public void Recorder_EmitsChangesRecurrencesAndNewInstanceObservations()
    {
        var recorder = new MergeTrainOldestWaiterPassBound();
        var goal = new GoalId(new string('a', 32));
        var peer = new GoalId(new string('b', 32));
        var other = new GoalId(new string('c', 32));
        var lines = new List<string>();
        Dictionary<GoalId, ConductorMergeTrainSkipReason> skips = new() { [goal] = ConductorMergeTrainSkipReason.OwnerProtectedPath };
        recorder.RecordSkips(skips, 1, lines.Add);
        recorder.RecordSkips(skips, 2, lines.Add);
        Assert.Single(lines);
        skips[goal] = ConductorMergeTrainSkipReason.MainRevisionMismatch;
        recorder.RecordSkips(skips, 3, lines.Add);
        Assert.Equal(2, lines.Count);
        recorder.RecordSkips(new Dictionary<GoalId, ConductorMergeTrainSkipReason>(), 4, lines.Add);
        recorder.RecordSkips(skips, 5, lines.Add);
        Assert.Equal(3, lines.Count);
        recorder.RecordDecline(goal, [peer], 1, lines.Add);
        recorder.RecordDecline(goal, [peer], 2, lines.Add);
        Assert.Equal(4, lines.Count);
        recorder.RecordDecline(goal, [peer, other], 3, lines.Add);
        recorder.RecordDecline(other, [peer], 4, lines.Add);
        Assert.Equal(6, lines.Count);
        recorder.RecordDecline(null, [], 5, lines.Add);
        recorder.RecordDecline(other, [peer], 6, lines.Add);
        Assert.Equal(7, lines.Count);
        var relaunched = new MergeTrainOldestWaiterPassBound();
        relaunched.RecordSkips(skips, 1, lines.Add);
        relaunched.RecordDecline(other, [peer], 1, lines.Add);
        Assert.Equal(9, lines.Count);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly AgentOrchestratorKernel Kernel = new();
        internal readonly Goal[] Goals;
        internal readonly Dictionary<GoalId, IReadOnlyList<string>> Paths;
        internal readonly List<GoalId[]> Trains = [];
        internal readonly List<GoalId> Solos = [];
        internal readonly List<string> Lines = [];
        internal readonly ConductorDriver Driver;
        internal ConductorBatchLoop Loop = new();
        internal bool Occupied;
        internal bool OccupySlotOnTrain;
        internal bool EnvironmentHoldOnTrain;
        internal bool InFlightOnTrain;
        internal bool RecordTrainReceipt;
        internal GoalId? BlockedCandidate;
        internal string Main = new('a', 40);
        internal int SlotReads;
        private readonly string _root = CreateTempDirectory("train-head-admission");
        private readonly IDisposable _isolated = ParallelAcceptanceSupport.IsolatedDotnetRootScope();
        private readonly IDisposable _census;
        private SoloBaselineRepairStore? _repairStore;

        internal Fixture(bool protectedHead = true, bool extraProtectedGoal = false, bool trainsEnabled = true, int goalCount = 3)
        {
            _census = GateLoadContextProbe.PushLiveGateOccupantProbe(() => Occupied
                ? [new(123456, "external-acceptance", 0, TimeSpan.Zero, RunClass: GateHeartbeatRunClass.Acceptance)] : []);
            Goals = Enumerable.Range(0, extraProtectedGoal ? 4 : goalCount).Select(index =>
            {
                var goal = GoalLifecycleCommands.CreateAndActivateSimpleGoal(Kernel, DefaultAgents(), $"Waiter {index}");
                PassVerificationAt(Kernel, goal, goal.Tasks.Single(), DateTimeOffset.Parse("2026-10-01T00:00:00Z").AddMinutes(index));
                return goal;
            }).ToArray();
            Paths = Goals.Select((goal, index) => (goal.Id, Paths: (IReadOnlyList<string>)
                ((index == 0 && protectedHead) || (index == 3 && extraProtectedGoal) ? ["config/acceptance-manifest.json"] :
                    [$"tests/{new[] { "Mcg.AgentOrchestrator.TestSupport", "Mcg.AgentOrchestrator.Core.Tests", "Mcg.AgentOrchestrator.Infrastructure.Tests", "Mcg.TestAnalyzers.Tests" }[index]}/Waiter.cs"])))
                .ToDictionary(item => item.Id, item => item.Paths);
            foreach (var goal in Goals)
            {
                Kernel.RecordGoalRefinement(goal.Id, new RefinedSpec(goal.Objective, ["The full acceptance gate passes"],
                    VerificationClass.TestVerifiable, [], []) { AcceptanceGateOwnedAcceptanceCriteria = ["The full acceptance gate passes"] });
                Kernel.MapCriterionEvidenceOwner(goal.Id, 0, 1, CriterionEvidenceOwner.Acceptance, "test",
                    CriterionEvidenceScopes.FullAcceptanceGate, expectedCandidateSha: Branch(goal.Id));
            }
            Driver = MakeDriver(getFacts: _ => new(WorkspaceExists: true), classifyRisk: _ => ChangeRiskTier.DocsOnly,
                isVerificationGateSatisfied: _ => true, getLandingFileScopes: goal => goal.Id == BlockedCandidate
                    ? throw new InvalidOperationException("Reserved candidate preparation is unavailable.") : Paths[goal.Id],
                resolveAcceptanceHeads: goal => (Branch(goal.Id), Main),
                getAcceptanceSlotCount: _ => { SlotReads++; return 2; },
                gateReadyCandidateProjector: new(id => new(Branch(id), Main), id => new(true, Paths[id]), (_, _, _) => new(true)),
                parallelAcceptanceAttemptCoordinator: new(_root, TrunkBranchName.Default, runInline: true),
                runAcceptanceWithSlot: (goal, _) => { Solos.Add(goal.Id); return AcceptanceVerificationSummary.PassedWithNoUnmetCriteria; },
                mergeTrainsEnabled: trainsEnabled,
                runMergeTrain: (selection, _, policy) =>
                {
                    Trains.Add(selection.Members.Select(member => member.GoalId).ToArray());
                    if (OccupySlotOnTrain) Occupied = true;
                    if (EnvironmentHoldOnTrain)
                    {
                        const string reason = "Environment hold prevents grouped gate start.";
                        return new(null, selection.Members.ToDictionary(member => member.GoalId.Value, member =>
                            new ConductorAdvanceResult(member.GoalId.Value, member.GoalId.Value[..8], policy.Name,
                                new ConductorAdvanceOutcome.Held(GoalLifecycleState.Verifying, reason)
                                { Owner = ConductorHoldOwner.Environment })), [], reason);
                    }
                    if (InFlightOnTrain)
                    {
                        const string detail = "train gate in flight";
                        var decision = MergeTrainHoldPolicy.Evaluate(new(
                            MergeTrainHoldPolicy.CohortGateInFlight, "train-id", detail)).ToRecord();
                        var goals = selection.Members.Select(member => Kernel.GetGoal(member.GoalId)).ToArray();
                        return new(null, MergeTrainLandingCompletion.Hold(goals, policy, detail, decision), [], detail)
                            { GateStarted = true };
                    }
                    MergeTrainReceipt? receipt = null;
                    if (RecordTrainReceipt)
                    {
                        var members = selection.BindMembers().Select(member => member.WithRebasedHead(member.BranchRevision)).ToArray();
                        var identity = MergeTrainIdentity.Create(members, Main, new string('c', 40), "manifest");
                        receipt = new("passed", identity, MergeTrainGateOutcome.Passed, DateTimeOffset.UtcNow, 1, [], 0, []);
                    }
                    return new(receipt, selection.Members.ToDictionary(member => member.GoalId.Value, member =>
                        new ConductorAdvanceResult(member.GoalId.Value, member.GoalId.Value[..8], policy.Name,
                            new ConductorAdvanceOutcome.Executed(GoalLifecycleState.Verified, "admitted by train"))), [], "outcome=passed") { GateStarted = true };
                });
        }

        private static string Branch(GoalId id) => id.Value.PadRight(40, 'b');

        internal MergeTrainAcceptanceStore Store { get; private set; } = null!;

        internal string StorePath => Path.Combine(_root, "merge-train-acceptance.db");

        internal void Relaunch()
        {
            Store = new MergeTrainAcceptanceStore(StorePath);
            Loop = new() { PassedPairReservation = new((_, subject) => ReadPassedPair(subject), _ => Store) };
        }

        internal void RecordPassedFinding(Goal goal)
        {
            if (_repairStore is null)
            {
                _repairStore = new SoloBaselineRepairStore(Path.Combine(_root, SoloBaselineRepairStore.FileName));
                Relaunch();
            }
            var finding = SoloRepairReplaySupport.Finding() with { Candidate = Branch(goal.Id), Main = Main, Baseline = Main };
            _repairStore.Retain(goal.Id.Value, [finding]);
            // The same test keeps its repair binding across main revisions.
            if (_repairStore.ReadGroup(finding.GroupKey) is null)
            {
                _repairStore.ReserveGroup(finding.GroupKey, "{}");
                _repairStore.AcknowledgeRepair(finding.GroupKey, GoalId.New().Value);
            }
            SoloRepairWorkflowTests.RecordPassedValidation(_repairStore, finding, Main);
            Assert.Equal(new GateReadyCandidateRevisionPair(Branch(goal.Id), Main), ReadPassedPair(goal));
        }

        private GateReadyCandidateRevisionPair? ReadPassedPair(Goal goal)
        {
            var store = _repairStore!;
            var findings = store.ReadFindings(goal.Id.Value);
            var pair = new GateReadyCandidateRevisionPair(Branch(goal.Id), Main);
            return findings.Count > 0 && store.IsEvidenceCurrent(goal.Id.Value, findings, pair.BranchRevision, pair.MainRevision)
                ? pair : null;
        }

        internal bool HasAttempt(Goal goal) => Directory.Exists(Path.Combine(_root, goal.Id.Value)) &&
            Directory.EnumerateFiles(Path.Combine(_root, goal.Id.Value), "*.attempt.json").Any();

        internal void Tick(int width = 1) => Loop.Run(Kernel, Driver,
            ConductorAutonomyPolicy.Permissive with { AcceptanceWidth = width }, NoStopPath(), maxIterations: 1,
            onTick: tick => Lines.AddRange(tick.ProgressLines ?? []));

        public void Dispose()
        {
            _census.Dispose();
            _isolated.Dispose();
            TryDeleteDirectory(_root);
        }
    }
}
