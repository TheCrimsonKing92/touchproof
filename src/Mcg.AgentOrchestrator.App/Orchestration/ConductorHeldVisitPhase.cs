namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum ConductorHeldVisitPhase
{
    Observed,
    WaitingForChange,
    RecheckDue
}

[Flags]
internal enum ConductorHeldVisitEvent
{
    None = 0,
    TickBoundary = 1 << 0,
    InputsChanged = 1 << 1,
    OperatorIntentActionable = 1 << 2,
    DeadlineReached = 1 << 3,
    ForcedWalk = 1 << 4,
    HeldRecorded = 1 << 5,
    FullWalkCompleted = 1 << 6
}

internal static class ConductorHeldVisitTransitions
{
    internal static ConductorHeldVisitPhase Next(ConductorHeldVisitPhase phase, ConductorHeldVisitEvent events) =>
        (phase, events) switch
        {
            (ConductorHeldVisitPhase.Observed, ConductorHeldVisitEvent.HeldRecorded) =>
                ConductorHeldVisitPhase.WaitingForChange,
            (ConductorHeldVisitPhase.Observed, _) => ConductorHeldVisitPhase.Observed,
            (ConductorHeldVisitPhase.WaitingForChange or ConductorHeldVisitPhase.RecheckDue,
                ConductorHeldVisitEvent.FullWalkCompleted) => ConductorHeldVisitPhase.Observed,
            (ConductorHeldVisitPhase.WaitingForChange, ConductorHeldVisitEvent.None or ConductorHeldVisitEvent.TickBoundary) =>
                ConductorHeldVisitPhase.WaitingForChange,
            _ => ConductorHeldVisitPhase.RecheckDue
        };

    internal static bool AuthorizesReuse(ConductorHeldVisitPhase phase, ConductorHeldVisitEvent events) =>
        events.HasFlag(ConductorHeldVisitEvent.TickBoundary) &&
        phase == ConductorHeldVisitPhase.WaitingForChange &&
        Next(phase, events) == ConductorHeldVisitPhase.WaitingForChange;
}
