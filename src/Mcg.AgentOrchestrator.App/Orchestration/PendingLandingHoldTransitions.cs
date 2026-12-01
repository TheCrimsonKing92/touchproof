using System.Collections.Immutable;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PendingLandingHoldTransitions
{
    internal const int HoldBudgetMinutes = 30;
    internal static readonly TimeSpan HoldBudget = TimeSpan.FromMinutes(HoldBudgetMinutes);

    internal enum Stage { Absent, Pending, Expired, Released }
    internal enum Disposition { Reserved, Consumed, Dropped }
    internal enum Result { Applied, Replay, Rejected }

    internal sealed record Binding(string ReceiptId, string Identity)
    {
        internal static Binding Of(MergeTrainReceipt receipt) => new(receipt.ReceiptId, receipt.Identity.Value);
    }

    internal sealed record Hold(MergeTrainReceipt Receipt, DateTimeOffset FirstHeldAt, Stage Stage)
    {
        internal Binding Binding => Binding.Of(Receipt);
    }

    internal sealed record Reservation(PendingLandingAdmissionHold.Decision Proposal, Binding Binding,
        bool MemberHeldSource, long Pass, Disposition Disposition);

    internal sealed record State(
        ImmutableDictionary<string, Hold> Held,
        ImmutableHashSet<Binding> Observed,
        ImmutableDictionary<Binding, Stage> Terminal,
        ImmutableDictionary<GoalId, Reservation> Reservations,
        long Pass,
        bool PassOpen)
    {
        internal static State Absent { get; } = new(
            ImmutableDictionary<string, Hold>.Empty, ImmutableHashSet<Binding>.Empty,
            ImmutableDictionary<Binding, Stage>.Empty, ImmutableDictionary<GoalId, Reservation>.Empty, 0, false);

        internal IEnumerable<MergeTrainReceipt> Active => Held.Values
            .Where(hold => hold.Stage == Stage.Pending).Select(hold => hold.Receipt);
    }

    internal sealed record Decision(Result Result, State State, string Reason,
        ImmutableArray<MergeTrainReceipt> Expired = default, Reservation? Consumed = null);

    internal abstract record Event;
    internal sealed record RetryableLandingObserved(MergeTrainReceipt Receipt) : Event;
    internal sealed record ExistingHoldObserved(MergeTrainReceipt Receipt) : Event;
    internal sealed record BindingChanged(Binding Binding) : Event;
    internal sealed record ReceiptNoLongerObserved(Binding? Binding = null) : Event;
    internal sealed record MainMovedByLanding : Event;
    internal sealed record OwningTick : Event;
    internal sealed record ReservationProposed(PendingLandingAdmissionHold.Decision Proposal, bool MemberHeldSource) : Event;
    internal sealed record ReservationApplied(GoalId GoalId) : Event;
    internal sealed record PassEnded : Event;
    internal sealed record Restart : Event;

    internal static Decision Apply(State state, Event change, DateTimeOffset now)
    {
        var next = state;
        Decision Applied(string reason) => new(Result.Applied, next, reason);
        Decision Replay(string reason) => new(Result.Replay, next, reason);
        Decision Reject(string reason) => new(Result.Rejected, state, reason);

        bool PastDeadline(Hold hold) => now - hold.FirstHeldAt >= HoldBudget;
        bool CanReserve(Binding binding) =>
            state.Held.TryGetValue(binding.ReceiptId, out var hold) && hold.Binding == binding &&
            hold.Stage == Stage.Pending && state.Observed.Contains(binding) && !PastDeadline(hold);

        void DropReservations(Binding? binding = null, bool preserveMemberHeld = false)
        {
            foreach (var (goal, reservation) in next.Reservations)
            {
                if (reservation.Disposition == Disposition.Reserved &&
                    (binding is null || reservation.Binding == binding) &&
                    (!preserveMemberHeld || !reservation.MemberHeldSource))
                    next = next with
                    {
                        Reservations = next.Reservations.SetItem(goal, reservation with { Disposition = Disposition.Dropped })
                    };
            }
        }

        void Release(Binding binding)
        {
            if (next.Held.TryGetValue(binding.ReceiptId, out var hold) && hold.Binding == binding)
                next = next with { Held = next.Held.Remove(binding.ReceiptId), Observed = next.Observed.Remove(binding) };
            if (!next.Terminal.ContainsKey(binding))
                next = next with { Terminal = next.Terminal.Add(binding, Stage.Released) };
            DropReservations(binding);
        }

        void RetireExpired()
        {
            next = next with
            {
                Held = next.Held.RemoveRange(next.Held.Values
                    .Where(hold => hold.Stage == Stage.Expired).Select(hold => hold.Receipt.ReceiptId))
            };
        }

        Decision Observe(MergeTrainReceipt receipt, bool startsHold)
        {
            const string cannotObserve = "The binding cannot be observed as a pending landing.";
            var binding = Binding.Of(receipt);
            if (!state.PassOpen || receipt.Outcome != MergeTrainGateOutcome.Passed)
                return Reject(cannotObserve);

            if (state.Held.TryGetValue(binding.ReceiptId, out var held) && held.Binding != binding)
                Release(held.Binding);

            // A terminal observation can invalidate the prior binding even though it cannot start a hold.
            if (next.Terminal.ContainsKey(binding))
                return new(Result.Rejected, next, cannotObserve);

            if (held?.Binding == binding)
            {
                // Replay the existing lifetime while recording that this pass saw it.
                next = state with { Observed = state.Observed.Add(binding) };
                return Replay("The existing pending landing budget is unchanged.");
            }
            if (startsHold)
            {
                next = next with
                {
                    Held = next.Held.Add(binding.ReceiptId, new(receipt, now, Stage.Pending)),
                    Observed = next.Observed.Add(binding)
                };
                return Applied("Pending landing started.");
            }
            return next == state ? Replay("There is no existing pending landing.") : Applied("Prior binding released.");
        }

        switch (change)
        {
            case RetryableLandingObserved retry:
                return Observe(retry.Receipt, startsHold: true);
            case ExistingHoldObserved existing:
                return Observe(existing.Receipt, startsHold: false);
            case BindingChanged changed:
                Release(changed.Binding);
                return next == state ? Replay("Binding already ended.") : Applied("Binding changed.");
            case ReceiptNoLongerObserved { Binding: { } binding }:
                Release(binding);
                return next == state ? Replay("Binding already ended.") : Applied("Receipt released.");
            case ReceiptNoLongerObserved:
                foreach (var hold in state.Held.Values.Where(hold => hold.Stage == Stage.Pending &&
                             !state.Observed.Contains(hold.Binding)))
                    Release(hold.Binding);
                return next == state ? Replay("No unobserved hold.") : Applied("Unobserved holds released.");
            case MainMovedByLanding:
                foreach (var hold in state.Held.Values)
                    Release(hold.Binding);
                DropReservations();
                return next == state ? Replay("No holds to clear.") : Applied("Main moved.");
            case OwningTick:
            {
                // An interrupted pass can leave an outstanding reservation or expiry behind.
                RetireExpired();
                next = next with
                {
                    Observed = state.Observed.Clear(),
                    Reservations = state.Reservations.RemoveRange(state.Reservations
                        .Where(pair => pair.Value.Disposition != Disposition.Reserved).Select(pair => pair.Key)),
                    Pass = state.Pass + 1,
                    PassOpen = true
                };
                DropReservations();
                var expired = ImmutableArray.CreateBuilder<MergeTrainReceipt>();
                foreach (var hold in next.Held.Values.Where(PastDeadline).OrderBy(hold => hold.Receipt.ReceiptId, StringComparer.Ordinal))
                {
                    next = next with
                    {
                        Held = next.Held.SetItem(hold.Receipt.ReceiptId, hold with { Stage = Stage.Expired }),
                        Terminal = next.Terminal.Add(hold.Binding, Stage.Expired)
                    };
                    expired.Add(hold.Receipt);
                }
                return new(Result.Applied, next, "Owning tick started.", expired.ToImmutable());
            }
            case ReservationProposed proposed:
            {
                var binding = Binding.Of(proposed.Proposal.Receipt);
                if (!state.PassOpen || proposed.Proposal.Receipt.Outcome != MergeTrainGateOutcome.Passed ||
                    (!proposed.MemberHeldSource && !CanReserve(binding)))
                    return Reject("The binding cannot reserve a peer.");

                var goal = proposed.Proposal.GoalId;
                if (state.Reservations.TryGetValue(goal, out var reservation) && reservation.Pass == state.Pass &&
                    reservation.Disposition != Disposition.Dropped)
                {
                    return reservation.Binding == binding && reservation.MemberHeldSource == proposed.MemberHeldSource
                        ? Replay("This pass already accepted the reservation.")
                        : Reject("This pass already has a reservation for the peer.");
                }
                next = state with
                {
                    Reservations = state.Reservations.SetItem(goal,
                        new(proposed.Proposal, binding, proposed.MemberHeldSource, state.Pass, Disposition.Reserved))
                };
                return Applied("Peer reserved.");
            }
            case ReservationApplied applied:
            {
                if (!state.PassOpen || !state.Reservations.TryGetValue(applied.GoalId, out var reservation) ||
                    reservation.Pass != state.Pass || reservation.Disposition == Disposition.Dropped)
                    return Reject("No outstanding reservation for this peer.");
                if (reservation.Disposition == Disposition.Consumed)
                    return Replay("Reservation already applied.");
                if (!reservation.MemberHeldSource && !CanReserve(reservation.Binding))
                {
                    DropReservations(reservation.Binding, preserveMemberHeld: true);
                    return Applied("Pending landing reservation authority ended.");
                }
                var consumed = reservation with { Disposition = Disposition.Consumed };
                next = state with { Reservations = state.Reservations.SetItem(applied.GoalId, consumed) };
                return new(Result.Applied, next, "Reservation consumed.", Consumed: consumed);
            }
            case PassEnded:
                if (!state.PassOpen) return Replay("Pass already closed.");
                RetireExpired();
                DropReservations();
                next = next with { PassOpen = false };
                return Applied("Pass closed.");
            case Restart:
                return new(Result.Applied, State.Absent, "Process-local holds and reservations reset.");
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, "Unknown pending landing hold event.");
        }
    }
}
