using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: each fact owns its build root and scopes its process snapshot.
public sealed class GateBuildSlotWaitTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    private const int ReleasedSlotIndex = 0;
    private readonly RecordingTimeProvider _clock = new();
    private string AttemptRoot => Path.Combine(StorageRoot.RootPath, "attempts");
    private string StateDirectory => Path.Combine(StorageRoot.RootPath, ".orchestrator");
    private string EventPath => Path.Combine(StateDirectory, "conduct-events.jsonl");
    private BuildPermitWaitQueue Queue => new(StorageRoot, _clock);
    private BuildPermitClaimant Repair => new("repair-check:queued", BuildPermitClaimantKind.BackgroundRepair,
        Environment.ProcessId, OwnerBound: false);

    [Fact]
    public void WaitingGateTakesFreedStableSlotAheadOfQueuedRepairCheck()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();

        AssertHeld(coordinator, candidate);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Queue.Register(Repair);
        slots.Release(ReleasedSlotIndex);

        var repair = AcquireRepairSlot();
        using var unexpectedRepairLease = (repair as DotnetBuildLeaseAcquisition.Acquired)?.Lease;
        Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(repair);
        Assert.Equal([GateBuildSlotWait.TicketKey(candidate.Goal.Id), Repair.Key], Queue.Snapshot().Select(t => t.Key));

        int? acquiredSlot = null;
        var gate = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, (c, _, lease, _, _) =>
        {
            acquiredSlot = lease?.Environment.BuildPermitIndex;
            return Passed(c);
        });
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, gate.Attempt.Outcome);
        Assert.Equal(0, acquiredSlot);
        Assert.Equal(Repair.Key, Assert.Single(Queue.Snapshot()).Key);
    }

    [Fact]
    public void HeldSlotsAcrossTicksCreateNoAttemptArtifacts()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();
        var ticketPath = TicketPath(candidate);
        var start = _clock.GetUtcNow();

        for (var tick = 0; tick < 4; tick++)
        {
            AssertHeld(coordinator, candidate);
            Assert.Equal(GoalStatus.Verified, candidate.Goal.Status);
            Assert.Null(coordinator.TryReadLatest(candidate.Goal.Id.Value));
            Assert.False(Directory.Exists(GoalAttemptDirectory(candidate)));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(ticketPath)!, "*.json"));
            var ticket = Assert.Single(Queue.Snapshot());
            Assert.Equal(GateBuildSlotWait.TicketKey(candidate.Goal.Id), ticket.Key);
            Assert.Equal(start, ticket.FirstWaitedAt);
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        AssertTransition(Assert.Single(WaitEvents(candidate)), "enter", "slots-unavailable");
        slots.Release(ReleasedSlotIndex);
        var launched = Evaluate(coordinator, candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, launched.Attempt.Outcome);
        Assert.Equal(launched.Attempt.MetadataPath, Assert.Single(AttemptFiles(candidate)));
        Assert.Collection(WaitEvents(candidate),
            evt => AssertTransition(evt, "enter", "slots-unavailable"),
            evt => AssertTransition(evt, "exit", "slot-free"));
    }

    [Fact]
    public void WaitBoundExpiryFallsThroughToExistingBusyFault()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();

        AssertHeld(coordinator, candidate);
        _clock.Advance(TimeSpan.FromMinutes(3));
        AssertHeld(coordinator, candidate);
        _clock.Advance(GateBuildSlotWait.DefaultMaxWait - TimeSpan.FromMinutes(3));
        Assert.False(Directory.Exists(GoalAttemptDirectory(candidate)));

        var firstBusy = Evaluate(coordinator, candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot, firstBusy.Attempt.Outcome);
        Assert.Equal(firstBusy.Attempt.MetadataPath, Assert.Single(AttemptFiles(candidate)));
        coordinator.MarkReconciled(firstBusy.Attempt);

        var retry = Evaluate(coordinator, candidate);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot, retry.Attempt.Outcome);
        Assert.NotEqual(firstBusy.Attempt.AttemptId, retry.Attempt.AttemptId);
        Assert.Equal(2, AttemptFiles(candidate).Length);
        Assert.Collection(WaitEvents(candidate),
            evt => AssertTransition(evt, "enter", "slots-unavailable"),
            evt => AssertTransition(evt, "exit", "wait-bound"));
    }

    [Fact]
    public async Task TicketRemovedOnLaunchAndWhenGoalLeavesVerified()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var kernel = new AgentOrchestratorKernel();
        var launching = CreateCandidate(kernel);
        var parked = CreateCandidate(kernel);
        var state = new SqliteOrchestratorStateRepository(Path.Combine(StateDirectory, "state.db"));
        await state.SaveAsync(kernel, TestContext.Current.CancellationToken);
        var coordinator = CreateCoordinator();

        AssertHeld(coordinator, launching);
        Assert.True(File.Exists(TicketPath(launching)));
        slots.Release(ReleasedSlotIndex);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, Evaluate(coordinator, launching).Attempt.Outcome);
        Assert.False(File.Exists(TicketPath(launching)));

        using var replacement = HoldSlot(ReleasedSlotIndex);
        AssertHeld(coordinator, parked);
        Queue.Register(Repair);
        Assert.True(File.Exists(TicketPath(parked)));
        kernel.ParkGoal(parked.Goal.Id, "Operator parked the gate");
        Assert.Equal(GoalStatus.Parked, parked.Goal.Status);
        await state.SaveAsync(kernel, TestContext.Current.CancellationToken);
        coordinator.GetAllCapacityReservingAttempts();

        Assert.False(File.Exists(TicketPath(parked)));
        Assert.Collection(WaitEvents(parked),
            evt => AssertTransition(evt, "enter", "slots-unavailable"),
            evt => AssertTransition(evt, "exit", "ineligible"));
        replacement.Dispose();
        using var lease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(AcquireRepairSlot()).Lease;
        Assert.Equal(0, lease.Environment.BuildPermitIndex);
    }

    [Fact]
    public async Task FailedOwnedLaunchReleasesTicketForQueuedRepair()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var kernel = new AgentOrchestratorKernel();
        var candidate = CreateCandidate(kernel);
        var state = new SqliteOrchestratorStateRepository(Path.Combine(StateDirectory, "state.db"));
        await state.SaveAsync(kernel, TestContext.Current.CancellationToken);
        var ticketPresentAtLaunch = false;
        var launchFailure = new InvalidOperationException("Injected owned-process launch failure");
        var coordinator = CreateCoordinator(launchOwnedProcess: _ =>
        {
            ticketPresentAtLaunch = File.Exists(TicketPath(candidate));
            throw launchFailure;
        });

        AssertHeld(coordinator, candidate);
        Queue.Register(Repair);
        slots.Release(ReleasedSlotIndex);

        var failed = Evaluate(coordinator, candidate).Attempt;
        Assert.True(ticketPresentAtLaunch);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.LaunchFailed, failed.Outcome);
        Assert.Equal(launchFailure.Message, failed.Detail);

        kernel.ParkGoal(candidate.Goal.Id, "Operator parked the gate");
        await state.SaveAsync(kernel, TestContext.Current.CancellationToken);
        coordinator.GetAllCapacityReservingAttempts();

        Assert.False(File.Exists(TicketPath(candidate)));
        using var lease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(AcquireRepairSlot()).Lease;
        Assert.Equal(0, lease.Environment.BuildPermitIndex);
    }

    [Fact]
    public void CapacityHoldDoesNotCountAsMissedActivationAdmission()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        using var probe = new ActivationAdmissionProbeScope(new MemoryStream());
        ActivationAdmissionProbeScope.Current.Value = probe;
        var tracker = new ActivationAdmissionProbeTracker();
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();

        probe.Waiting(census => census.Count([candidate.Goal], new Dictionary<string, ParallelLandingOutcome>()));
        ActivationAdmissionProbeScope.RecordSolo(candidate.Goal.Id, new(ConductorBatchLoop.SoloAcceptanceAdmissionKind.Admissible));
        AssertHeld(coordinator, candidate);

        var held = probe.Take(tick: 1);
        Assert.Equal("none", held.Phase);
        Assert.Equal(0, held.Waiting);
        tracker.Observe(held.Format(), _clock.GetUtcNow());
        Assert.Null(tracker.NextDeadline);

        slots.Release(ReleasedSlotIndex);
        var launched = Evaluate(coordinator, candidate);
        var admitted = probe.Take(tick: 2);
        Assert.Equal("admitted", admitted.Phase);
        Assert.Equal(launched.Attempt.AttemptId, admitted.Attempt);
    }

    [Fact]
    public void SerialFallbackLaunchesWhileStableSlotsAreHeld()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();
        var ran = false;

        var result = coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, (c, _, lease, _, _) =>
        {
            Assert.Null(lease);
            ran = true;
            return Passed(c);
        }, AcceptanceStableSlotExhaustionPolicy.DegradeToSerial);

        Assert.True(ran);
        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Passed, result.Attempt.Outcome);
        Assert.Empty(WaitEvents(candidate));
        Assert.False(File.Exists(TicketPath(candidate)));
    }

    [Fact]
    public void AttemptCreationFailureReleasesTicketForQueuedRepair()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator();

        AssertHeld(coordinator, candidate);
        Queue.Register(Repair);
        var attemptDirectory = Directory.CreateDirectory(GoalAttemptDirectory(candidate));
        File.WriteAllText(Path.Combine(attemptDirectory.FullName, "attempt-sequence.txt"), "2147483647");
        slots.Release(ReleasedSlotIndex);

        Assert.Throws<OverflowException>(() => Evaluate(coordinator, candidate));
        Assert.False(File.Exists(TicketPath(candidate)));
        using var repairLease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(AcquireRepairSlot()).Lease;
        Assert.Equal(0, repairLease.Environment.BuildPermitIndex);
    }

    [Fact]
    public void OwnedProcessFailureBeforeAcquisitionReleasesTicketForQueuedRepair()
    {
        using var snapshot = IsolateProcessSnapshot();
        using var slots = new HeldSlots(HoldSlot);
        var candidate = CreateCandidate(new AgentOrchestratorKernel());
        var coordinator = CreateCoordinator(launchOwnedProcess: _ => new(Environment.ProcessId));

        AssertHeld(coordinator, candidate);
        Queue.Register(Repair);
        slots.Release(ReleasedSlotIndex);

        var launched = Evaluate(coordinator, candidate);
        Assert.True(File.Exists(TicketPath(candidate)));
        coordinator.CompleteOwnedProcessFailureForTests(launched.Attempt, new InvalidOperationException("Child setup failed"));

        Assert.Equal(ConductorParallelAcceptanceAttemptOutcome.Failed,
            coordinator.TryReadLatest(candidate.Goal.Id.Value)?.Outcome);
        Assert.False(File.Exists(TicketPath(candidate)));
        using var repairLease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(AcquireRepairSlot()).Lease;
        Assert.Equal(0, repairLease.Environment.BuildPermitIndex);
    }

    private ConductorParallelAcceptanceAttemptCoordinator CreateCoordinator(
        Func<ConductorParallelAcceptanceOwnedProcessLaunch, ConductorParallelAcceptanceOwnedProcessLaunchResult>?
            launchOwnedProcess = null)
    {
        var events = new ConductEventLogWriter(EventPath);
        return new(AttemptRoot, TrunkBranchName.Default,
            launchOwnedProcess: launchOwnedProcess, runInline: launchOwnedProcess is null,
            timeProvider: _clock, buildPermitBusyTimeout: TimeSpan.FromSeconds(1),
            buildPermitSleep: _clock.Advance, buildStorageRoot: StorageRoot, conductEventLogWriter: events,
            gateBuildSlotWait: new GateBuildSlotWait(StorageRoot, _clock, events, stateDirectory: StateDirectory));
    }

    private static ConductorParallelAcceptanceCandidate CreateCandidate(AgentOrchestratorKernel kernel)
    {
        var goal = kernel.CreateGoal("Check gate build-slot waiting");
        goal.SetStatus(GoalStatus.Verified);
        return ConductorParallelAcceptanceCandidate.Create(goal, 0, ["src/Gate.cs"], "branch", "main");
    }

    private static IDisposable IsolateProcessSnapshot() =>
        DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() => new(new Dictionary<int, string>()));

    private DotnetBuildEnvironmentLease HoldSlot(int slot) => Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
        DotnetBuildEnvironmentManager.TryAcquireLeaseExecutionLock(
            DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: StorageRoot), TimeSpan.Zero,
            timeProvider: _clock, sleep: _clock.Advance)).Lease;

    private DotnetBuildLeaseAcquisition AcquireRepairSlot() =>
        DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(
            TimeSpan.Zero, timeProvider: _clock, sleep: _clock.Advance, storageRoot: StorageRoot, claimant: Repair);

    private static void AssertHeld(ConductorParallelAcceptanceAttemptCoordinator coordinator,
        ConductorParallelAcceptanceCandidate candidate)
    {
        var hold = Assert.Throws<GateAwaitingBuildSlotException>(() => Evaluate(coordinator, candidate));
        Assert.Equal("awaiting-build-slot", hold.Message);
    }

    private static ConductorParallelAcceptanceAttemptDecision Evaluate(
        ConductorParallelAcceptanceAttemptCoordinator coordinator, ConductorParallelAcceptanceCandidate candidate) =>
        coordinator.Evaluate(candidate, ConductorAutonomyPolicy.Conservative, (c, _, _, _, _) => Passed(c));

    private static ConductorParallelAcceptanceRunResult Passed(ConductorParallelAcceptanceCandidate candidate) =>
        ConductorParallelAcceptanceRunResult.Accepted(candidate, AcceptanceVerificationSummary.PassedWithNoUnmetCriteria);

    private string TicketPath(ConductorParallelAcceptanceCandidate candidate) =>
        Queue.TicketPath(GateBuildSlotWait.TicketKey(candidate.Goal.Id));

    private string GoalAttemptDirectory(ConductorParallelAcceptanceCandidate candidate) =>
        Path.Combine(AttemptRoot, candidate.Goal.Id.Value);

    private string[] AttemptFiles(ConductorParallelAcceptanceCandidate candidate) =>
        Directory.GetFiles(GoalAttemptDirectory(candidate), "*.attempt.json");

    private ConductEventRecord[] WaitEvents(ConductorParallelAcceptanceCandidate candidate)
    {
        if (!File.Exists(EventPath))
            return [];

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return File.ReadLines(EventPath)
            .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, options)!)
            .Where(evt => evt.EventKind == GateBuildSlotWait.EventKind && evt.GoalId == candidate.Goal.Id.Value)
            .ToArray();
    }

    private static void AssertTransition(ConductEventRecord evt, string transition, string reason) =>
        Assert.Equal($"state=awaiting-build-slot transition={transition} reason={reason}", evt.Detail);

    private sealed class HeldSlots : IDisposable
    {
        private readonly List<DotnetBuildEnvironmentLease> _leases = [];

        public HeldSlots(Func<int, DotnetBuildEnvironmentLease> acquire)
        {
            try
            {
                for (var slot = 0; slot < DotnetBuildEnvironmentManager.BuildConcurrencySlotCount; slot++)
                    _leases.Add(acquire(slot));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Release(int slot) => _leases[slot].Dispose();

        public void Dispose()
        {
            foreach (var lease in _leases)
                lease.Dispose();
        }
    }
}
