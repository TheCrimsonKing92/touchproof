using System.Reflection;
using System.Text.Json;
using Mcg.AgentOrchestrator.App.Cli;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

// Parallel-safe: every scenario owns its repository, storage roots and coordinator.
public sealed class AcceptanceCohortWorkflowTestsCapacityIsolation : AcceptanceCohortWorkflowBackgroundSupport
{
    [Fact]
    public void CohortStableSlotLease_RefusesToExceedTrustedHostGateCap()
    {
        var root = Path.Combine(Path.GetTempPath(), $"cohort-slot-cap-{Guid.NewGuid():N}");
        var storageRoot = new DotnetBuildStorageRoot(root);
        var leases = new List<DotnetBuildEnvironmentLease>();
        try
        {
            for (var slot = 0; slot < DotnetBuildEnvironmentManager.StableSlotCount; slot++)
            {
                leases.Add(Assert.IsType<DotnetBuildLeaseAcquisition.Acquired>(
                    DotnetBuildEnvironmentManager.TryAcquireStableSlotExecutionLock(
                        slot, TimeSpan.Zero, storageRoot: storageRoot)).Lease);
            }

            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.Combine(root, "attempts"), Mcg.AgentOrchestrator.Infrastructure.TrunkBranchName.Default,
                runInline: true, buildStorageRoot: storageRoot);

            Assert.Throws<DotnetBuildSlotsBusyException>(() =>
                coordinator.AcquireCohortStableSlotLease("cohort-v2-slot-cap", timeout: TimeSpan.Zero));
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
            DeleteDirectory(root);
        }
    }
}
