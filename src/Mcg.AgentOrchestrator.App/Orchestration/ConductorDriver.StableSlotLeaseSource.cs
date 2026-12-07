using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal Func<string, CancellationToken, DotnetBuildEnvironmentLease>? CohortPartitionStableSlotLeaseSource { get; set; }
}
