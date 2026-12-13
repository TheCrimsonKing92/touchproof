using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel safe: each test owns its storage root and process snapshots are scoped to this context.
public sealed class BuildPermitBackgroundRepairPrecedenceTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    private readonly RecordingTimeProvider _clock = new();

    [Fact]
    public void EarlierRepairTicketWaitsBehindLaterGate()
    {
        var queue = new BuildPermitWaitQueue(StorageRoot, _clock);
        var repair = Claim("repair", BuildPermitClaimantKind.BackgroundRepair);
        var gate = Claim("gate", BuildPermitClaimantKind.Gate);
        queue.Register(repair);
        _clock.Advance(TimeSpan.FromSeconds(1));
        queue.Register(gate);

        Assert.Equal([gate.Key, repair.Key], queue.Snapshot().Select(ticket => ticket.Key));
        Assert.True(queue.Admit(gate, unheldPermitCount: 1));
        Assert.False(queue.Admit(repair, unheldPermitCount: 1));
        Assert.False(queue.Admit(repair, unheldPermitCount: 2));

        queue.Remove(gate);
        Assert.True(queue.Admit(repair, unheldPermitCount: 1));
    }

    [Fact]
    public void RepairTicketPastFiveMinutesSortsBehindEveryOtherKind()
    {
        var queue = new BuildPermitWaitQueue(StorageRoot, _clock);
        var repair = Claim("repair", BuildPermitClaimantKind.BackgroundRepair);
        var original = queue.Register(repair);
        _clock.Advance(TimeSpan.FromMinutes(3));
        queue.Register(repair);
        _clock.Advance(TimeSpan.FromMinutes(3));
        queue.Register(Claim("gate", BuildPermitClaimantKind.Gate));
        queue.Register(Claim("evidence", BuildPermitClaimantKind.FocusedEvidence));
        queue.Register(Claim("worker", BuildPermitClaimantKind.WorkerBuild));

        var ordered = queue.Snapshot();
        Assert.Equal(4, ordered.Count);
        Assert.Equal(repair.Key, ordered[^1].Key);
        Assert.Equal(original.FirstWaitedAt, ordered[^1].FirstWaitedAt);
        Assert.False(queue.Admit(repair, unheldPermitCount: 4));
    }

    [Fact]
    public void FreedStableSlotGoesToWaitingGateWhileRepairStaysQueued()
    {
        using var snapshot = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(
            () => new(new Dictionary<int, string>()));
        var queue = new BuildPermitWaitQueue(StorageRoot, _clock);
        var (repair, holderLabel) = SoloRepairCheckAttemptCoordinator.RepairCheckSlotClaim("test-request");
        var gate = Claim("gate", BuildPermitClaimantKind.Gate);
        var wait = TimeSpan.FromSeconds(1);

        using var remainingHolder = Hold(1);
        using var thirdHolder = Hold(2);
        using (Hold(0))
        {
            AssertBusy(AcquireSlot(wait, repair, holderLabel));
            Assert.Equal(repair.Key, Assert.Single(queue.Snapshot()).Key);
            AssertBusy(AcquireSlot(wait, gate));
            Assert.Equal([gate.Key, repair.Key], queue.Snapshot().Select(ticket => ticket.Key));
        }

        AssertBusy(AcquireSlot(TimeSpan.Zero, repair, holderLabel));
        Assert.True(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(0, StorageRoot));

        using var gateLease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(AcquireSlot(TimeSpan.Zero, gate)).Lease;
        Assert.Equal(0, gateLease.Environment.BuildPermitIndex);
        Assert.Equal(repair.Key, Assert.Single(queue.Snapshot()).Key);
        Assert.False(DotnetBuildEnvironmentManager.IsStableSlotExecutionLeaseAvailable(1, StorageRoot));
    }

    [Fact]
    public void RepairCheckPermitClaimNamesRequestKeyOnBusySlot()
    {
        using var snapshot = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(
            () => new(new Dictionary<int, string>()));
        const string requestKey = "7b464b86-finding-ff81f5e4";
        var (claimant, holderLabel) = SoloRepairCheckAttemptCoordinator.RepairCheckSlotClaim(requestKey);
        Assert.Equal(BuildPermitClaimantKind.BackgroundRepair, claimant.Kind);
        Assert.Equal("solo-repair-check:" + requestKey, holderLabel);

        using var lease = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
            AcquireSlot(TimeSpan.Zero, claimant, holderLabel, slotCount: 1)).Lease;
        var busy = AssertBusy(AcquireSlot(TimeSpan.Zero, Claim("gate", BuildPermitClaimantKind.Gate), slotCount: 1));
        Assert.Equal(holderLabel, Assert.Single(busy.BusySlots).HolderLabel);
        var diagnostic = DotnetBuildEnvironmentManager.FormatSlotsBusyMessage(busy);
        Assert.Contains("holder-solo-repair-check:" + requestKey, diagnostic);
        Assert.DoesNotContain("holder-unknown", diagnostic);
    }

    [Fact]
    public void PromotedGateStillPrecedesEvidenceWithRepairWaiting()
    {
        var queue = new BuildPermitWaitQueue(StorageRoot, _clock);
        var repair = Claim("repair", BuildPermitClaimantKind.BackgroundRepair);
        var worker = Claim("worker", BuildPermitClaimantKind.WorkerBuild);
        var evidence = Claim("evidence", BuildPermitClaimantKind.FocusedEvidence);
        var gate = Claim("gate", BuildPermitClaimantKind.Gate);
        queue.Register(repair);
        queue.Register(worker);
        _clock.Advance(TimeSpan.FromSeconds(1));
        queue.Register(evidence);
        _clock.Advance(TimeSpan.FromSeconds(1));
        queue.Register(gate);
        Assert.Equal([worker.Key, gate.Key, evidence.Key, repair.Key], queue.Snapshot().Select(ticket => ticket.Key));

        _clock.Advance(TimeSpan.FromMinutes(3));
        queue.Register(repair);
        queue.Register(worker);
        queue.Register(evidence);
        queue.Register(gate);
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal([gate.Key, evidence.Key, worker.Key, repair.Key], queue.Snapshot().Select(ticket => ticket.Key));
        Assert.True(queue.Admit(gate, unheldPermitCount: 1));
        Assert.False(queue.Admit(evidence, unheldPermitCount: 1));
    }

    private DotnetBuildEnvironmentLease Hold(int slot) => Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
        DotnetBuildEnvironmentManager.TryAcquireLeaseExecutionLock(
            DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: StorageRoot), TimeSpan.Zero)).Lease;

    private DotnetBuildLeaseAcquisition AcquireSlot(
        TimeSpan timeout, BuildPermitClaimant claimant, string? holderLabel = null,
        int slotCount = DotnetBuildEnvironmentManager.StableSlotCount) =>
        DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(
            timeout, slotCount: slotCount, timeProvider: _clock, sleep: _clock.Advance,
            storageRoot: StorageRoot, holderLabel: holderLabel, claimant: claimant);

    private static DotnetBuildLeaseAcquisition.SlotsBusy AssertBusy(DotnetBuildLeaseAcquisition result)
    {
        using var unexpectedLease = (result as DotnetBuildLeaseAcquisition.Acquired)?.Lease;
        return Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(result);
    }

    private static BuildPermitClaimant Claim(string key, BuildPermitClaimantKind kind) =>
        new(key, kind, Environment.ProcessId, OwnerBound: false);
}
