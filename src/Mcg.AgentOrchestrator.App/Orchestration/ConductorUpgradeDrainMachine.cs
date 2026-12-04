namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorUpgradeDrainMachine
{
    internal enum State { UpgradePending, Draining, Applied, Escalated }

    internal sealed record RunningWork(string Kind, string GoalId, int? TaskNumber, string? GateAttemptId = null);

    internal sealed record Transition(
        State? From, State To, int Tick, TimeSpan Elapsed, int ActiveDispatches, int LiveGates,
        IReadOnlyList<RunningWork> Outstanding);

    internal ConductorUpgradeDrainMachine(string goalId, TimeSpan bound, int tick, TimeSpan elapsed = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(bound, TimeSpan.Zero);
        GoalId = goalId;
        Bound = bound;
        Entry = new(null, State.UpgradePending, tick, elapsed, 0, 0, []);
    }

    internal string GoalId { get; }
    internal TimeSpan Bound { get; }
    internal Transition Entry { get; }
    internal State Current { get; private set; } = State.UpgradePending;

    internal IReadOnlyList<Transition> Observe(
        int tick, int inFlightDispatches, int liveGates, TimeSpan elapsed, IReadOnlyList<RunningWork> running)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inFlightDispatches);
        ArgumentOutOfRangeException.ThrowIfNegative(liveGates);
        var quiet = inFlightDispatches == 0 && liveGates == 0;
        Transition MoveTo(State next)
        {
            var transition = new Transition(Current, next, tick, elapsed, inFlightDispatches, liveGates,
                next == State.Escalated ? running.ToArray() : []);
            Current = next;
            return transition;
        }

        switch (Current)
        {
            case State.UpgradePending:
                if (quiet) return [MoveTo(State.Applied)];
                var started = MoveTo(State.Draining);
                return elapsed >= Bound ? [started, MoveTo(State.Escalated)] : [started];
            case State.Draining:
                if (quiet) return [MoveTo(State.Applied)];
                return elapsed >= Bound ? [MoveTo(State.Escalated)] : [];
            case State.Applied:
            case State.Escalated:
                return [];
            default:
                throw new InvalidOperationException($"Unknown upgrade drain state: {Current}.");
        }
    }
}
