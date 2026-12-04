using System.Collections.Immutable;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class BoardFillItemRoundHistory
{
    private long _groupedRounds;

    internal long GroupedRounds => Interlocked.Read(ref _groupedRounds);

    internal Snapshot Build(ReadOnlySpan<BoardFillDraftRound> insertionOrder) =>
        Extend(Snapshot.Empty, insertionOrder);

    internal Snapshot Extend(Snapshot previous, ReadOnlySpan<BoardFillDraftRound> appendedInInsertionOrder)
    {
        var byItem = previous.ByItem.ToBuilder();
        var grouped = 0;
        foreach (var round in appendedInInsertionOrder)
        {
            var rounds = byItem.TryGetValue(round.BacklogItemId, out var existing)
                ? existing : ImmutableStack<BoardFillDraftRound>.Empty;
            byItem[round.BacklogItemId] = rounds.Push(round);
            grouped++;
        }

        var snapshot = new Snapshot(byItem.ToImmutable());
        Interlocked.Add(ref _groupedRounds, grouped);
        return snapshot;
    }

    internal sealed record Snapshot(ImmutableDictionary<string, ImmutableStack<BoardFillDraftRound>> ByItem)
    {
        internal static Snapshot Empty { get; } = new(
            ImmutableDictionary.Create<string, ImmutableStack<BoardFillDraftRound>>(StringComparer.Ordinal));

        internal ImmutableStack<BoardFillDraftRound>? ForItem(string itemId) => ByItem.GetValueOrDefault(itemId);
    }
}
