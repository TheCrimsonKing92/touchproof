using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TrainMemberAdmissionTransitions
{
    internal enum State { NoReceipt, ReceiptLandable, ReceiptHeldRepairable, BindingObsolete, ReleasedToFreshAdmission }

    internal sealed record Binding(string Train, string ReceiptId, DateTimeOffset CompletedAt,
        string CandidateRevision, string MainRevision, Wait? Wait, bool HasRefusedCarryMember = false);

    internal sealed record ReceiptFirst(string Train, string ReceiptId, string Owner, string Wake);
    internal sealed record Evaluation(State State, ReceiptFirst? First, IReadOnlyList<string> RetiredTrains)
    {
        internal bool FreshAdmissionAllowed => First is null;
    }

    // The selector owns train-wide eligibility. A local projection can veto, never grant, landing.
    internal static Evaluation Decide(IReadOnlyList<Binding> bindings, GateReadyCandidateRevisionPair? ready,
        bool grouped = false)
    {
        if (bindings.Count == 0) return new(State.NoReceipt, null, []);

        var retired = new List<string>();
        var blocking = new List<(Binding Binding, State State)>();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            var decision = binding.Wait?.LastDecision;
            if (decision?.Kind == DecisionKind.Retire)
            {
                retired.Add(binding.Train);
                continue;
            }

            // A refused member cannot join a new group. Its peers may regroup, but solo replay
            // still needs a recorded retirement or disappearance of this receipt.
            if (grouped && binding.HasRefusedCarryMember) continue;

            const string keptPrefix = nameof(PassedMergeTrainReceiptSelector.DeclineReason.EarlierSelectionKept) + " kept=";
            if (decision?.Reason.StartsWith(keptPrefix, StringComparison.Ordinal) == true)
                kept.Add(decision.Reason[keptPrefix.Length..]);

            var state = ready switch
            {
                null => State.ReceiptHeldRepairable,
                _ when ready.BranchRevision != binding.CandidateRevision || ready.MainRevision != binding.MainRevision
                    => State.BindingObsolete,
                _ when decision?.Kind == DecisionKind.LandNow => State.ReceiptLandable,
                _ => State.ReceiptHeldRepairable
            };
            blocking.Add((binding, state));
        }

        if (blocking.Count == 0) return new(State.ReleasedToFreshAdmission, null, retired);

        // Before arbitration, use the same oldest-first order as the passed receipt lookup.
        var winner = blocking.OrderBy(item => item.State == State.BindingObsolete)
            .ThenByDescending(item => kept.Contains(item.Binding.ReceiptId))
            .ThenByDescending(item => item.State == State.ReceiptLandable)
            .ThenBy(item => item.Binding.CompletedAt)
            .ThenBy(item => item.Binding.ReceiptId, StringComparer.Ordinal).First();
        var receipt = winner.Binding;
        var last = receipt.Wait?.LastDecision;
        return new(winner.State, new ReceiptFirst(receipt.Train, receipt.ReceiptId,
            last?.Owner ?? "receipt-admission", last?.Wake ?? "next-owning-pass"), retired);
    }
}
