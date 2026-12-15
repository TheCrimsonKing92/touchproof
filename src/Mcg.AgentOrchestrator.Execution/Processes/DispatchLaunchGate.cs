using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public interface IDispatchLaunchGate
{
    DispatchLaunchDecision Evaluate(AgentOrchestratorKernel kernel, GoalId goalId, TaskId taskId, TaskDispatchRecord dispatch);
}

public sealed record DispatchLaunchDecision(DispatchLaunchRefusal? Refusal)
{
    public static DispatchLaunchDecision Allow { get; } = new(Refusal: null);
}

public record DispatchLaunchRefusal(string ReasonCode, string Reason)
{
    public const string GateMissingReasonCode = "launch-gate-missing";
}

public sealed class DispatchLaunchRefusedException(DispatchLaunchRefusal refusal) : InvalidOperationException(refusal.Reason)
{
    public DispatchLaunchRefusal Refusal { get; } = refusal;
}
