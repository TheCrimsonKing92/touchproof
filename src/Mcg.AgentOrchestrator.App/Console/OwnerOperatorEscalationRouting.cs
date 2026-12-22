namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed record OwnerOperatorEscalationRouting(DateTimeOffset Now, TimeSpan Bound, bool ConductorStopped)
{
    internal bool Shows(DateTimeOffset occurredAt, bool handled) =>
        !handled && (ConductorStopped || Now - occurredAt >= Bound);
}
