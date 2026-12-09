using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace Mcg.TestAnalyzers;

internal readonly struct Provenance
{
    internal Provenance(ClockValue clock) : this(clock, ImmutableHashSet<SyntaxNode>.Empty, ImmutableHashSet<SyntaxNode>.Empty)
    {
    }

    private Provenance(ClockValue clock, ImmutableHashSet<SyntaxNode> delays, ImmutableHashSet<SyntaxNode> booleanWaits)
    {
        Clock = clock;
        Delays = delays;
        BooleanWaits = booleanWaits;
    }

    internal static readonly Provenance Empty = new(ClockValue.None);

    internal ClockValue Clock { get; }
    internal ImmutableHashSet<SyntaxNode> Delays { get; }
    internal ImmutableHashSet<SyntaxNode> BooleanWaits { get; }

    internal static Provenance Delay(SyntaxNode operation) => new(
        ClockValue.None, ImmutableHashSet.Create(operation), ImmutableHashSet<SyntaxNode>.Empty);

    internal static Provenance BooleanWait(SyntaxNode operation) => new(
        ClockValue.None, ImmutableHashSet<SyntaxNode>.Empty, ImmutableHashSet.Create(operation));

    internal Provenance Merge(Provenance other,
        ImmutableHashSet<SyntaxNode> pending, ImmutableHashSet<SyntaxNode> otherPending)
    {
        // A value witnesses a wait only if it still holds the result on every
        // incoming path where that wait needs checking. Paths without the wait
        // impose no requirement on this value.
        var witnesses = BooleanWaits.Intersect(other.BooleanWaits)
            .Union(BooleanWaits.Except(otherPending))
            .Union(other.BooleanWaits.Except(pending));
        return new Provenance(Clock | other.Clock, Delays.Union(other.Delays), witnesses);
    }

    internal bool SameAs(Provenance other) =>
        Clock == other.Clock && Delays.SetEquals(other.Delays) && BooleanWaits.SetEquals(other.BooleanWaits);
}

internal sealed class WallClockFlowState
{
    internal ImmutableDictionary<ISymbol, Provenance> Locals { get; private set; } =
        ImmutableDictionary.Create<ISymbol, Provenance>(SymbolEqualityComparer.Default);

    internal ImmutableDictionary<CaptureId, Provenance> Captures { get; private set; } =
        ImmutableDictionary<CaptureId, Provenance>.Empty;

    internal ImmutableHashSet<SyntaxNode> FixedWaits { get; set; } = ImmutableHashSet<SyntaxNode>.Empty;
    internal ImmutableHashSet<SyntaxNode> PendingBooleanWaits { get; set; } = ImmutableHashSet<SyntaxNode>.Empty;

    internal WallClockFlowState Clone() => new()
    {
        Locals = Locals,
        Captures = Captures,
        FixedWaits = FixedWaits,
        PendingBooleanWaits = PendingBooleanWaits
    };

    internal WallClockFlowState ForNestedBody() => new() { Locals = Locals };

    internal Provenance Get(ISymbol symbol) => Locals.TryGetValue(symbol, out var value) ? value : Provenance.Empty;
    internal Provenance Get(CaptureId id) => Captures.TryGetValue(id, out var value) ? value : Provenance.Empty;
    internal void Set(ISymbol symbol, Provenance value) => Locals = Store(Locals, symbol, value);
    internal void Set(CaptureId id, Provenance value) => Captures = Store(Captures, id, value);

    internal bool Merge(WallClockFlowState incoming)
    {
        var changed = false;
        var pending = PendingBooleanWaits;

        foreach (var symbol in Locals.Keys.Union(incoming.Locals.Keys, SymbolEqualityComparer.Default))
        {
            var before = Get(symbol);
            var merged = before.Merge(incoming.Get(symbol), pending, incoming.PendingBooleanWaits);
            if (before.SameAs(merged))
                continue;
            Set(symbol, merged);
            changed = true;
        }

        foreach (var capture in Captures.Keys.Union(incoming.Captures.Keys))
        {
            var before = Get(capture);
            var merged = before.Merge(incoming.Get(capture), pending, incoming.PendingBooleanWaits);
            if (before.SameAs(merged))
                continue;
            Set(capture, merged);
            changed = true;
        }

        var fixedWaits = FixedWaits.Union(incoming.FixedWaits);
        var pendingWaits = pending.Union(incoming.PendingBooleanWaits);
        changed |= fixedWaits.Count != FixedWaits.Count || pendingWaits.Count != pending.Count;
        FixedWaits = fixedWaits;
        PendingBooleanWaits = pendingWaits;
        return changed;
    }

    private static ImmutableDictionary<TKey, Provenance> Store<TKey>(
        ImmutableDictionary<TKey, Provenance> values, TKey key, Provenance value) where TKey : notnull
    {
        if (value.SameAs(Provenance.Empty))
            return values.Remove(key);
        return values.TryGetValue(key, out var old) && old.SameAs(value) ? values : values.SetItem(key, value);
    }
}
