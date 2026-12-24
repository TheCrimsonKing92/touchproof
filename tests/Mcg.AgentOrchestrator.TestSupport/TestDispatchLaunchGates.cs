using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

internal sealed class TestDispatchLaunchGates : IDispatchLaunchGate
{
    internal static IDispatchLaunchGate AllowAll { get; } = new TestDispatchLaunchGates();

    private TestDispatchLaunchGates() { }

    public DispatchLaunchDecision Evaluate(
        AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch) =>
        DispatchLaunchDecision.Allow;
}
