using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class AcceptanceHalfHostLaneEnvironment
{
    internal static void Apply(IDictionary<string, string?> environment, ConductorAutonomyPolicy policy)
    {
        if (policy.AcceptanceHalfHostLaneConcurrency)
            environment[AcceptanceShardConcurrencyBudget.HalfHostLaneVariable] = "1";
    }
}
