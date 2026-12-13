using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

[Collection(TestCollections.DotnetBuildSlots)]
[Xunit.Trait("Isolation", "DotnetBuildSlots")]
public sealed class DotnetBuildEnvironmentManagerTestsWorkerHolderAttribution
{
    [Fact]
    public async Task HostBuildHolderIdentifiesGoalRoleAndTask()
    {
        using var fixture = new WorkerBuildRequestFixture(compilerMode: WorkerBuildRequestFixture.CompilerMode.Fake);
        using var firstIncumbent = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
            DotnetBuildEnvironmentManager.TryAcquireLeaseExecutionLock(
                DotnetBuildEnvironmentManager.CreateStableSlotAttempt(0, storageRoot: fixture.Storage), TimeSpan.Zero)).Lease;
        using var secondIncumbent = Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
            DotnetBuildEnvironmentManager.TryAcquireLeaseExecutionLock(
                DotnetBuildEnvironmentManager.CreateStableSlotAttempt(1, storageRoot: fixture.Storage), TimeSpan.Zero)).Lease;
        DotnetBuildLeaseAcquisition? observed = null;
        var invocation = await fixture.RunHelper(item =>
        {
            if (observed is not null || item.Observations.Last().Phase != WorkerBuildPhase.BuildSlotAcquired) return;
            var environment = DotnetBuildEnvironmentManager.CreateAttempt(fixture.GoalId, "holder-observer", storageRoot: fixture.Storage);
            observed = DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermit(environment, TimeSpan.Zero);
            if (observed is DotnetBuildLeaseAcquisition.Acquired acquired) acquired.Lease.Dispose();
        });
        Assert.Equal(WorkerBuildOutcome.Success, invocation.Outcome);
        var busy = Assert.IsType<DotnetBuildLeaseAcquisition.SlotsBusy>(observed);
        var slot = Assert.Single(busy.BusySlots.Where(s =>
            s.SlotIndex != firstIncumbent.Environment.BuildPermitIndex && s.SlotIndex != secondIncumbent.Environment.BuildPermitIndex));
        Assert.Equal($"worker-build:goal-{fixture.GoalId.Value[..8]}:role-Developer:task-{fixture.TaskId.Value[..8]}", slot.HolderLabel);
        Assert.DoesNotContain("holder-unknown", DotnetBuildEnvironmentManager.FormatBusySlots([slot]));
    }
}
