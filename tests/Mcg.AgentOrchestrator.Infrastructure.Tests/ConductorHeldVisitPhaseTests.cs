using Mcg.AgentOrchestrator.App.Orchestration;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorHeldVisitEvent;
using static Mcg.AgentOrchestrator.App.Orchestration.ConductorHeldVisitPhase;

public sealed class ConductorHeldVisitPhaseTests
{
    public static TheoryData<int, int, int, bool> Transitions
    {
        get
        {
            var cases = new TheoryData<int, int, int, bool>();
            void Add(ConductorHeldVisitEvent events, ConductorHeldVisitPhase afterObserved,
                ConductorHeldVisitPhase afterWaiting, ConductorHeldVisitPhase afterRecheck, bool reuse = false)
            {
                cases.Add((int)Observed, (int)events, (int)afterObserved, false);
                cases.Add((int)WaitingForChange, (int)events, (int)afterWaiting, reuse);
                cases.Add((int)RecheckDue, (int)events, (int)afterRecheck, false);
            }

            Add(None, Observed, WaitingForChange, RecheckDue);
            Add(TickBoundary, Observed, WaitingForChange, RecheckDue, reuse: true);
            Add(InputsChanged, Observed, RecheckDue, RecheckDue);
            Add(OperatorIntentActionable, Observed, RecheckDue, RecheckDue);
            Add(DeadlineReached, Observed, RecheckDue, RecheckDue);
            Add(ForcedWalk, Observed, RecheckDue, RecheckDue);
            Add(HeldRecorded, WaitingForChange, RecheckDue, RecheckDue);
            Add(FullWalkCompleted, Observed, Observed, Observed);
            Add(TickBoundary | InputsChanged, Observed, RecheckDue, RecheckDue);
            Add(TickBoundary | OperatorIntentActionable, Observed, RecheckDue, RecheckDue);
            Add(TickBoundary | DeadlineReached, Observed, RecheckDue, RecheckDue);
            Add(TickBoundary | ForcedWalk, Observed, RecheckDue, RecheckDue);
            Add(TickBoundary | InputsChanged | OperatorIntentActionable | DeadlineReached | ForcedWalk,
                Observed, RecheckDue, RecheckDue);
            Add(FullWalkCompleted | InputsChanged, Observed, RecheckDue, RecheckDue);
            Add(FullWalkCompleted | HeldRecorded, Observed, RecheckDue, RecheckDue);
            Add(TickBoundary | (ConductorHeldVisitEvent)128, Observed, RecheckDue, RecheckDue);
            cases.Add(99, (int)TickBoundary, (int)RecheckDue, false);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Transitions))]
    public void AppliesTransitionAndAuthorizesOnlyAnUnchangedTick(int phase, int events, int next, bool reuse)
    {
        var current = (ConductorHeldVisitPhase)phase;
        var signals = (ConductorHeldVisitEvent)events;

        Assert.Equal((ConductorHeldVisitPhase)next, ConductorHeldVisitTransitions.Next(current, signals));
        Assert.Equal(reuse, ConductorHeldVisitTransitions.AuthorizesReuse(current, signals));
    }
}
