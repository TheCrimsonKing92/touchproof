using Mcg.AgentOrchestrator.Infrastructure;

[Xunit.Collection(TestCollections.DotnetBuildEnvironmentManagerStaticHooks)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class DotnetBuildEnvironmentManagerTestsSlotsBusyLiveness : DotnetBuildEnvironmentManagerRootedTestBase
{
    [Fact]
    public void SlotsBusyReportsHeldPermitButOmitsReleasedMetadata()
    {
        var heldEnvironment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        var releasedEnvironment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 1);
        using var holder = DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(heldEnvironment);
        using (DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(releasedEnvironment))
        {
        }
        Assert.Contains(Environment.ProcessId.ToString(),
            File.ReadAllText(releasedEnvironment.ExecutionLockPath), StringComparison.Ordinal);
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            new ProcessCommandLineSnapshot(new Dictionary<int, string>()));
        {
            DotnetBuildSlotsBusyException? fault = null;
            var output = AsyncLocalConsoleRouter.Capture(() =>
                fault = Assert.Throws<DotnetBuildSlotsBusyException>(() =>
                    DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
                        heldEnvironment, timeout: TimeSpan.Zero)));

            Assert.NotNull(fault);
            Assert.Contains(fault.SlotsBusy.BusySlots,
                slot => slot.SlotIndex == 0 && slot.OwnerProcessId == Environment.ProcessId &&
                    slot.LeaseId == heldEnvironment.LeaseId);
            Assert.DoesNotContain(fault.SlotsBusy.BusySlots, slot => slot.SlotIndex == 1);
            Assert.Contains($"slot-0:pid-{Environment.ProcessId}", output, StringComparison.Ordinal);
            Assert.DoesNotContain("slot-1:", output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void FreeWorkerSlotAcquiresWithoutSleeping(int slot)
    {
        var environment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, slot);
        var clock = new RecordingTimeProvider();
        var sleeps = new List<TimeSpan>();
        using var worker = DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(environment,
            timeProvider: clock, sleep: duration => { sleeps.Add(duration); clock.Advance(duration); },
            timeout: TimeSpan.FromSeconds(1));

        Assert.Equal(slot, worker.Environment.BuildPermitIndex);
        Assert.True(worker.IsExecutionLockHeld);
        Assert.Empty(sleeps);
    }

    [Fact]
    public void SlotsBusyUsesNoneWhenNoExecutionLockIsHeld()
    {
        var environment = RootedDotnetBuildEnvironmentManager.CreateStableSlotAttempt(StorageRoot, 0);
        File.WriteAllText(environment.ExecutionLockPath, Environment.ProcessId.ToString());
        using var priority = new FileStream(environment.ExecutionLockPath + ".acceptance-priority.lock",
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        priority.Lock(0, 1);
        using var processCommandLineSnapshotScope = DotnetBuildEnvironmentManager.UseProcessCommandLineSnapshot(() =>
            new ProcessCommandLineSnapshot(new Dictionary<int, string>()));
        try
        {
            var output = AsyncLocalConsoleRouter.Capture(() =>
            {
                var fault = Assert.Throws<DotnetBuildSlotsBusyException>(() =>
                    DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(
                        environment, timeout: TimeSpan.Zero));
                Assert.Empty(fault.SlotsBusy.BusySlots);
            });
            Assert.Contains("busySlots=none", output, StringComparison.Ordinal);
        }
        finally
        {
            priority.Unlock(0, 1);
        }
    }
}
