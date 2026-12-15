using System.Text.Json;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Infrastructure;

public sealed class BuildSlotConfirmationAdmissionTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    [Theory]
    [InlineData(false, BuildSlotRequesterKind.WorkerBuild)]
    [InlineData(true, BuildSlotRequesterKind.WorkerBuild)]
    [InlineData(true, BuildSlotRequesterKind.FocusedEvidence)]
    public async Task ConfirmationAcquiresFreedSlotBeforeWorkerOrEvidence(bool workerFirst, BuildSlotRequesterKind workerKind)
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        using var first = Hold(0);
        using var second = Hold(1);
        using var third = Hold(2);
        using var stop = new CancellationTokenSource();
        using var confirmationGate = new PollGate(stop.Token);
        using var workerGate = new PollGate(stop.Token);
        var clock = new RecordingTimeProvider();
        var queue = new BuildPermitWaitQueue(StorageRoot, clock);
        var path = Path.Combine(StorageRoot.RootPath, ConductEventLogWriter.CurrentFileName);
        var writer = new ConductEventLogWriter(path);
        var confirmation = Claim("confirmation", BuildPermitClaimantKind.ConfirmationRerun);
        var worker = Claim("worker", workerKind == BuildSlotRequesterKind.WorkerBuild
            ? BuildPermitClaimantKind.WorkerBuild : BuildPermitClaimantKind.FocusedEvidence);
        Task<DotnetBuildEnvironmentLease>? confirmTask = null, workerTask = null;

        Task<DotnetBuildEnvironmentLease> StartConfirmation() => Task.Run(() =>
            Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
                DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(
                    cancellationToken: stop.Token, timeProvider: clock, sleep: confirmationGate.Pause,
                    storageRoot: StorageRoot, claimant: confirmation,
                    slotWait: BuildSlotWaitConductEvents.CreateObservation(writer, null, BuildSlotRequesterKind.ConfirmationRerun, confirmation.Key))).Lease);
        Task<DotnetBuildEnvironmentLease> StartWorker() => Task.Run(() =>
            Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
                DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(first.Environment,
                    TimeSpan.FromMinutes(10), stop.Token, timeProvider: clock, sleep: workerGate.Pause, claimant: worker,
                    slotWait: BuildSlotWaitConductEvents.CreateObservation(writer, null, workerKind, worker.Key))).Lease);

        try
        {
            if (workerFirst)
            {
                workerTask = StartWorker();
                await workerGate.Reached("initial worker polling");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                confirmTask = StartConfirmation();
                await confirmationGate.Reached("initial confirmation polling");
            }
            else
            {
                confirmTask = StartConfirmation();
                await confirmationGate.Reached("initial confirmation polling");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                workerTask = StartWorker();
                await workerGate.Reached("initial worker polling");
            }

            Assert.Equal(new[] { confirmation.Key, worker.Key }, queue.Snapshot().Select(ticket => ticket.Key));
            clock.Advance(TimeSpan.FromSeconds(1));
            first.Dispose();
            workerGate.Resume();
            await workerGate.Reached("worker defers despite the newly freed slot");
            confirmationGate.Resume();
            using (var acquired = await TestHangGuard.WaitAsync(confirmTask, "confirmation acquired the released slot"))
            {
                Assert.Equal(0, acquired.Environment.BuildPermitIndex);
                Assert.Equal(worker.Key, Assert.Single(queue.Snapshot()).Key);
            }

            workerGate.Resume();
            using var workerLease = await TestHangGuard.WaitAsync(workerTask, "worker acquired the slot after confirmation released it");
            Assert.Equal(0, workerLease.Environment.BuildPermitIndex);
            Assert.Empty(queue.Snapshot());
            var events = ReadEvents(path);
            Assert.Collection(events,
                entry => AssertWait(entry, "confirmation-rerun", workerFirst ? 1000 : 1001, "acquired"),
                entry => AssertWait(entry, BuildSlotWaitConductEvents.Name(workerKind), workerFirst ? 1001 : 1000, "acquired"));
        }
        finally
        {
            stop.Cancel();
            await ReleaseIfAcquired(confirmTask);
            await ReleaseIfAcquired(workerTask);
        }
    }

    [Fact]
    public void ConfirmationTimesOutAfterThirtyMinutesWithEverySlotHeld()
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        using var first = Hold(0);
        using var second = Hold(1);
        using var third = Hold(2);
        var clock = new RecordingTimeProvider();
        var path = Path.Combine(StorageRoot.RootPath, ConductEventLogWriter.CurrentFileName);
        const string key = "confirmation-rerun:timeout";
        string[] tests = ["Tests.Fixture.First", "Tests.Fixture.Second"];
        var polls = 0;

        var result = MainFullVerificationConfirmation.RunWithSlot(null, key, StorageRoot,
            tests.Select(test => new MainFullVerificationFailure(test)).ToArray(),
            (_, _, _) => throw new InvalidOperationException("Rerun started without a slot."),
            CancellationToken.None, new ConductEventLogWriter(path), clock, _ =>
            {
                Assert.Equal(1, ++polls);
                clock.Advance(TimeSpan.FromMinutes(30));
            });

        Assert.Equal(1, polls);
        Assert.Equal("incomplete", result.Outcome);
        const string detail = "slot-wait-timeout waitedMs=1800000 limitMs=1800000";
        Assert.Equal($"confirmation-unavailable: {tests[0]} ({detail}), {tests[1]} ({detail})", result.Detail);
        AssertWait(Assert.Single(ReadEvents(path)), "confirmation-rerun", 1800000, "timed-out");
        Assert.Empty(new BuildPermitWaitQueue(StorageRoot, clock).Snapshot());
    }

    [Fact]
    public void OvertakingStopsAtThirtyMinutesAndPreservesGateAndConfirmationFifo()
    {
        var clock = new RecordingTimeProvider();
        var queue = new BuildPermitWaitQueue(StorageRoot, clock);
        var worker = Claim("worker", BuildPermitClaimantKind.WorkerBuild);
        var gate = Claim("gate", BuildPermitClaimantKind.Gate);
        var evidence = Claim("evidence", BuildPermitClaimantKind.FocusedEvidence);
        var first = Claim("first", BuildPermitClaimantKind.ConfirmationRerun);
        var second = Claim("second", BuildPermitClaimantKind.ConfirmationRerun);
        var laterGate = Claim("later-gate", BuildPermitClaimantKind.Gate);
        var claims = new[] { worker, gate, evidence, first, second, laterGate };
        foreach (var claim in claims)
        {
            queue.Register(claim);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(new[] { gate.Key, first.Key, second.Key, worker.Key, laterGate.Key, evidence.Key },
            queue.Snapshot().Select(ticket => ticket.Key));

        for (var minute = 0; minute < 29; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            foreach (var claim in claims) queue.Register(claim);
        }
        clock.Advance(TimeSpan.FromSeconds(60 - claims.Length));
        Assert.Equal(new[] { gate.Key, worker.Key, first.Key, second.Key, laterGate.Key, evidence.Key },
            queue.Snapshot().Select(ticket => ticket.Key));
    }

    [Theory]
    [InlineData(BuildPermitClaimantKind.WorkerBuild)]
    [InlineData(BuildPermitClaimantKind.FocusedEvidence)]
    public void UtcRollbackDoesNotExtendConfirmationOvertaking(BuildPermitClaimantKind kind)
    {
        var clock = new AdjustableUtcClock();
        var writer = new BuildPermitWaitQueue(StorageRoot, clock, _ => true);
        var reader = new BuildPermitWaitQueue(StorageRoot, clock, _ => true);
        var waiting = Claim("waiting", kind);
        var confirmation = Claim("confirmation", BuildPermitClaimantKind.ConfirmationRerun);
        writer.Register(waiting);
        for (var minute = 1; minute < 30; minute++)
        {
            clock.ElapsedClock.Advance(TimeSpan.FromMinutes(1));
            if (minute == 20) clock.UtcOffset = TimeSpan.FromMinutes(-10);
            writer.Register(waiting);
        }
        reader.Register(confirmation);
        clock.ElapsedClock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.True(reader.Admit(confirmation, 1));
        Assert.False(reader.Admit(waiting, 1));

        clock.ElapsedClock.Advance(TimeSpan.FromTicks(1));
        Assert.True(reader.Admit(waiting, 1));
        Assert.False(reader.Admit(confirmation, 1));
    }

    [Fact]
    public void LegacyTicketRemainsValidAndProtectedAfterUtcRollsBackBeforeRegistration()
    {
        var clock = new AdjustableUtcClock();
        var queue = new BuildPermitWaitQueue(StorageRoot, clock, _ => true);
        var worker = Claim("legacy-worker", BuildPermitClaimantKind.WorkerBuild);
        var confirmation = Claim("confirmation", BuildPermitClaimantKind.ConfirmationRerun);
        var ticket = queue.Register(worker);
        File.WriteAllText(queue.TicketPath(worker.Key), JsonSerializer.Serialize(ticket));

        clock.UtcOffset = TimeSpan.FromMinutes(-10);
        queue.Register(worker);
        queue.Register(confirmation);
        Assert.Equal(ticket, queue.Snapshot()[0]);
        Assert.False(queue.Admit(confirmation, 1));
    }

    [Theory]
    [InlineData(999, false)]
    [InlineData(1000, true)]
    public void CancellationRemovesTicketAndRecordsOnlyQualifyingWaits(int milliseconds, bool recorded)
    {
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        using var first = Hold(0);
        using var second = Hold(1);
        using var third = Hold(2);
        using var stop = new CancellationTokenSource();
        var clock = new RecordingTimeProvider();
        var path = Path.Combine(StorageRoot.RootPath, ConductEventLogWriter.CurrentFileName);
        var claimant = Claim("confirmation", BuildPermitClaimantKind.ConfirmationRerun);

        Assert.Throws<OperationCanceledException>(() => DotnetBuildEnvironmentManager.TryAcquireFirstAvailableStableSlotExecutionLock(
            cancellationToken: stop.Token, timeProvider: clock,
            sleep: _ => { clock.Advance(TimeSpan.FromMilliseconds(milliseconds)); stop.Cancel(); },
            storageRoot: StorageRoot, claimant: claimant, slotWait: BuildSlotWaitConductEvents.CreateObservation(
                new ConductEventLogWriter(path), null, BuildSlotRequesterKind.ConfirmationRerun, claimant.Key)));
        Assert.Empty(new BuildPermitWaitQueue(StorageRoot, clock).Snapshot());
        if (recorded) AssertWait(Assert.Single(ReadEvents(path)), "confirmation-rerun", milliseconds, "cancelled");
        else Assert.False(File.Exists(path));
    }

    private DotnetBuildEnvironmentLease Hold(int slot) => DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
        DotnetBuildEnvironmentManager.CreateStableSlotAttempt(slot, storageRoot: StorageRoot), timeout: TimeSpan.Zero);

    private static BuildPermitClaimant Claim(string key, BuildPermitClaimantKind kind) =>
        new(key, kind, Environment.ProcessId, OwnerBound: true);

    private static ConductEventRecord[] ReadEvents(string path) => File.ReadLines(path)
        .Select(line => JsonSerializer.Deserialize<ConductEventRecord>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!)
        .Where(entry => entry.EventKind == BuildSlotWaitConductEvents.EventKind).ToArray();

    private static void AssertWait(ConductEventRecord entry, string kind, int duration, string outcome) =>
        Assert.Equal($"kind={kind} waitMs={duration} outcome={outcome} busyAtRequest=3 slotCount=3", entry.Detail);

    private static async Task ReleaseIfAcquired(Task<DotnetBuildEnvironmentLease>? task)
    {
        if (task is null) return;
        try { (await TestHangGuard.WaitAsync(task, "slot waiter exited during cleanup")).Dispose(); }
        catch (OperationCanceledException) { }
    }

    private sealed class AdjustableUtcClock : TimeProvider
    {
        internal RecordingTimeProvider ElapsedClock { get; } = new();
        internal TimeSpan UtcOffset { get; set; }
        public override DateTimeOffset GetUtcNow() => ElapsedClock.GetUtcNow() + UtcOffset;
        public override long TimestampFrequency => ElapsedClock.TimestampFrequency;
        public override long GetTimestamp() => ElapsedClock.GetTimestamp();
    }

    private sealed class PollGate(CancellationToken cancellationToken) : IDisposable
    {
        private readonly SemaphoreSlim _reached = new(0);
        private readonly SemaphoreSlim _resume = new(0);

        internal void Pause(TimeSpan _) { _reached.Release(); _resume.Wait(cancellationToken); }
        internal async Task Reached(string transition) =>
            Assert.True(await _reached.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken), $"No signal for {transition}.");
        internal void Resume() => _resume.Release();
        public void Dispose() { _reached.Dispose(); _resume.Dispose(); }
    }
}
