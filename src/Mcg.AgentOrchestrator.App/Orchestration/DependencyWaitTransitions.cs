using System.Collections.Immutable;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class DependencyWaitTransitions
{
    internal static readonly TimeSpan AgeBudget = TimeSpan.FromHours(24);
    internal const string TerminalReasonPrefix = "dependency-terminal-without-landing";
    internal const string AgedOutMarker = "dependency-wait-aged-out";

    internal enum Stage { Absent, Waiting, Released, Escalated, EdgeDropped, AgedOut }
    internal enum Result { Applied, Replay, Rejected }

    internal sealed record Binding(GoalId Dependent, string DependencyIds);
    internal sealed record Wait(Binding Binding, Stage Stage, DateTimeOffset Since, string Reason);

    // Current is the persisted blocker. The ledger retains ended bindings across successive model events.
    internal sealed record State(Wait? Current, ImmutableDictionary<Binding, Wait> Terminal)
    {
        internal static State Absent { get; } = new(null, ImmutableDictionary<Binding, Wait>.Empty);

        internal static State FromPersisted(GoalId dependent, GoalLandingBlocker? blocker)
        {
            if (blocker is null || !ConductorLandingBlockerRecorder.IsDependencyWaitKind(blocker.Kind))
                return Absent;

            var dependencyIds = blocker.Kind[ConductorLandingBlockerRecorder.DependencyWaitStagePrefix.Length..
                ^(ConductorLandingBlockerRecorder.DependencyWaitSlug.Length + 1)];
            var stage = blocker.Detail.StartsWith(TerminalReasonPrefix + ":", StringComparison.Ordinal)
                ? Stage.Escalated
                : blocker.Detail.StartsWith(
                    $"dependency escalated: {dependencyIds[..Math.Min(8, dependencyIds.Length)]} {AgedOutMarker} ",
                    StringComparison.Ordinal)
                    ? Stage.AgedOut
                    : Stage.Waiting;
            return new(new(new(dependent, dependencyIds), stage, blocker.Since, blocker.Detail), Absent.Terminal);
        }
    }

    internal abstract record Event
    {
        internal sealed record DependencyObserved(Binding Binding, string Reason, bool RequiresPerson = false,
            bool TrackWait = true, ConductorHoldOwner Owner = ConductorHoldOwner.None) : Event;
        internal sealed record DependencyLanded : Event;
        internal sealed record DependencyFailedOrRetired(Binding Binding, string Status) : Event;
        internal sealed record DependencyCancelledOrSuperseded(Binding Binding, string Status) : Event;
        internal sealed record OwningTick(Binding Binding, string BlockerContext) : Event;
        internal sealed record Restart : Event;
    }

    internal abstract record Effect
    {
        internal sealed record ObserveWait(Wait Wait) : Effect;
        internal sealed record ClearWait(Wait Expected) : Effect;
        internal sealed record DropEdge(GoalId Dependency, string Status) : Effect;
    }

    internal sealed record Decision(Result Result, State State, Stage Stage, string? HoldReason,
        bool RequiresPerson, Effect? Effect = null, ConductorHoldOwner Owner = ConductorHoldOwner.None);

    internal static Decision Apply(State state, Event change, DateTimeOffset now)
    {
        var current = state.Current;
        return change switch
        {
            Event.DependencyLanded when current is null => new(Result.Replay, state, Stage.Absent, null, false),
            Event.DependencyLanded => new(Result.Applied, RetireCurrent(),
                current!.Stage == Stage.Waiting ? Stage.Released : current.Stage, null, false, new Effect.ClearWait(current)),
            Event.Restart => CurrentDecision(),
            Event.DependencyObserved observed => Observe(observed),
            Event.DependencyFailedOrRetired terminal => Terminal(terminal.Binding, terminal.Status, canDrop: false),
            Event.DependencyCancelledOrSuperseded terminal => Terminal(terminal.Binding, terminal.Status, canDrop: true),
            Event.OwningTick tick => Tick(tick),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        State RetireCurrent()
        {
            if (current is null)
                return state;

            var ended = current.Stage == Stage.Waiting ? current with { Stage = Stage.Released } : current;
            return new(null, state.Terminal.SetItem(ended.Binding, ended));
        }

        Decision CurrentDecision() => new(Result.Replay, state, current?.Stage ?? Stage.Absent, current?.Reason,
            current is { Stage: Stage.Escalated or Stage.AgedOut });

        Wait? EndedBinding(Binding binding) =>
            current is { Stage: not Stage.Waiting } && current.Binding == binding
                ? current
                : state.Terminal.GetValueOrDefault(binding);

        Decision Observe(Event.DependencyObserved observed)
        {
            if (EndedBinding(observed.Binding) is { } ended)
                return new(Result.Rejected, state, ended.Stage, ended.Reason, true);

            if (current?.Binding == observed.Binding)
                return new(Result.Replay, state, Stage.Waiting, observed.Reason, observed.RequiresPerson,
                    Owner: observed.Owner);

            if (!observed.TrackWait)
                return current is null
                    ? new(Result.Replay, state, Stage.Absent, observed.Reason, observed.RequiresPerson, Owner: observed.Owner)
                    : new(Result.Applied, RetireCurrent(), Stage.Released, observed.Reason, observed.RequiresPerson,
                        new Effect.ClearWait(current), observed.Owner);

            return Record(new(observed.Binding, Stage.Waiting, now, observed.Reason), observed.RequiresPerson,
                observed.Owner);
        }

        Decision Terminal(Binding binding, string status, bool canDrop)
        {
            var reason = $"{TerminalReasonPrefix}: {binding.DependencyIds[..8]} state={status}";
            if (EndedBinding(binding) is { } ended)
                return new(Result.Replay, state, ended.Stage, ended.Reason, true);

            if (canDrop && current is not { Stage: Stage.Waiting })
            {
                var dropped = new Wait(binding, Stage.EdgeDropped, now, reason);
                return new(Result.Applied, state with { Terminal = state.Terminal.Add(binding, dropped) }, Stage.EdgeDropped,
                    reason, true, new Effect.DropEdge(new GoalId(binding.DependencyIds), status));
            }

            var since = current?.Binding == binding ? current.Since : now;
            return Record(new(binding, Stage.Escalated, since, reason), requiresPerson: true);
        }

        Decision Tick(Event.OwningTick tick)
        {
            if (EndedBinding(tick.Binding) is { } ended)
                return new(Result.Rejected, state, ended.Stage, ended.Reason, true);

            if (current is null || current.Binding != tick.Binding)
                return new(Result.Rejected, state, current?.Stage ?? Stage.Absent,
                    current?.Reason ?? $"waiting on dependency {tick.Binding.DependencyIds[..8]}", true);

            if (now - current.Since < AgeBudget)
                return CurrentDecision();

            var reason = $"dependency escalated: {tick.Binding.DependencyIds[..8]} {AgedOutMarker} " +
                $"after {AgeBudget.TotalHours:0}h; dependency={tick.Binding.DependencyIds}; {tick.BlockerContext}";
            return Record(current with { Stage = Stage.AgedOut, Reason = reason }, requiresPerson: true);
        }

        Decision Record(Wait wait, bool requiresPerson, ConductorHoldOwner owner = default)
        {
            var next = current?.Binding == wait.Binding ? state : RetireCurrent();
            return new(Result.Applied, next with { Current = wait }, wait.Stage, wait.Reason, requiresPerson,
                new Effect.ObserveWait(wait), owner);
        }
    }
}
