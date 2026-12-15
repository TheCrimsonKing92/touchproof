using Mcg.AgentOrchestrator.App.Application;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ProviderHoldDispatchLaunchGate(Func<ProviderAvailabilityResolver> resolveAvailability) : IDispatchLaunchGate
{
    internal static ProviderHoldDispatchLaunchGate ForWorkspace(
        OrchestratorWorkspace workspace,
        WorkerProfileCatalog? profiles,
        ProviderAvailabilityResolver? availability = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        return new(() => availability ??= ProviderAvailabilityResolver.ForWorkspace(
            workspace, profiles ?? WorkerProfileStore.Load(workspace.WorkerProfilePath), utcNow));
    }

    public DispatchLaunchDecision Evaluate(AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch)
    {
        if (resolveAvailability().RefreshUnavailableForProfile(dispatch.WorkerName) is not { } hold)
        {
            return DispatchLaunchDecision.Allow;
        }

        var diagnostic = GoalDispatchOperations.RecordProviderUnavailableBlock(
            kernel, kernel.GetGoal(goalId), kernel.GetTask(goalId, taskId), hold);
        return new DispatchLaunchDecision(new ProviderHoldLaunchRefusal(diagnostic));
    }
}

internal sealed record ProviderHoldLaunchRefusal(ReadyBlockedDiagnostic Diagnostic)
    : DispatchLaunchRefusal(ProviderUnavailableHold.ReasonCode, Diagnostic.ToLine());
