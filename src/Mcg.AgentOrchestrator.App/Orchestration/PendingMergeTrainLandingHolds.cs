using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.App.Orchestration.PendingLandingHoldTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Adopts transition snapshots for the owning admission loop.
internal sealed class PendingMergeTrainLandingHolds(Func<DateTimeOffset>? utcNow = null)
{
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private State _state = Apply(State.Absent, new Restart(), default).State;

    internal IEnumerable<MergeTrainReceipt> Active => _state.Active;

    internal IEnumerable<GoalId> HeldGoalIds => Active
        .SelectMany(receipt => receipt.Identity.Members).Select(member => member.GoalId);

    internal IReadOnlyList<MergeTrainReceipt> BeginPass() => Update(new OwningTick()).Expired;

    internal void ObserveExisting(MergeTrainReceipt receipt) => Update(new ExistingHoldObserved(receipt));

    internal void Observe(MergeTrainReceipt receipt)
    {
        if (receipt.Outcome != MergeTrainGateOutcome.Passed)
            throw new InvalidOperationException("Only a passed receipt can be waiting for landing.");
        Update(new RetryableLandingObserved(receipt));
    }

    internal void InvalidateBinding(MergeTrainReceipt receipt) => Update(new BindingChanged(Binding.Of(receipt)));

    internal void Release(MergeTrainReceipt receipt) => Update(new ReceiptNoLongerObserved(Binding.Of(receipt)));

    internal void Clear() => Update(new MainMovedByLanding());

    internal void ReleaseUnobserved() => Update(new ReceiptNoLongerObserved());

    internal IEnumerable<Reservation> ConsumeReservations(IEnumerable<PendingLandingAdmissionHold.Decision> proposals,
        IReadOnlyDictionary<string, MergeTrainReceipt> memberHolds)
    {
        foreach (var proposal in proposals)
        {
            var memberHeldSource = memberHolds.TryGetValue(proposal.Receipt.ReceiptId, out var memberHeld) &&
                Binding.Of(memberHeld) == Binding.Of(proposal.Receipt);
            if (Update(new ReservationProposed(proposal, memberHeldSource)).Result != Result.Rejected &&
                Update(new ReservationApplied(proposal.GoalId)).Consumed is { } consumed)
                yield return consumed;
        }
    }

    internal void EndPass() => Update(new PassEnded());

    private Decision Update(Event change)
    {
        var decision = Apply(_state, change, _utcNow());
        _state = decision.State;
        return decision;
    }
}
