using Mcg.AgentOrchestrator.Infrastructure;

public sealed class BuildSlotGridThreeSlotTests : DotnetBuildEnvironmentManagerRootedTestBase
{
    [Fact]
    public void ExistingTwoSlotGridExpandsWithoutDisplacingItsHolder()
    {
        Assert.Equal(3, DotnetBuildEnvironmentManager.BuildConcurrencySlotCount);
        Assert.Equal(3, DotnetBuildEnvironmentManager.ArtifactRootCapacity);
        using var grid = new IsolatedBuildSlotGridScope(StorageRoot);
        var slot0 = DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: StorageRoot);
        var slot1 = DotnetBuildEnvironmentManager.CreateStableSlotAttempt(1, storageRoot: StorageRoot);
        using var original = DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(slot0, timeout: TimeSpan.Zero);
        using (DotnetBuildEnvironmentManager.AcquireLeaseExecutionPermit(slot1, timeout: TimeSpan.Zero)) { }
        Assert.False(File.Exists(DotnetBuildEnvironmentManager.BuildSlotExecutionLockPath(2, StorageRoot)));

        using var next = Acquire();
        using var expanded = Acquire();

        Assert.True(original.IsExecutionLockHeld);
        var leases = new[] { original, next, expanded };
        Assert.Equal(new int?[] { 0, 1, 2 }, leases.Select(lease => lease.Environment.BuildPermitIndex).Order());
        Assert.Equal(3, leases.Select(lease => lease.Environment.ArtifactsPath).Distinct().Count());
        Assert.Throws<DotnetBuildSlotsBusyException>(() => Acquire());
    }

    private DotnetBuildEnvironmentLease Acquire() =>
        DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(TimeSpan.Zero, storageRoot: StorageRoot);
}
