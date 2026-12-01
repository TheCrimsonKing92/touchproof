using System.Globalization;
using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using static Mcg.AgentOrchestrator.App.Orchestration.PendingLandingHoldTransitions;

namespace Mcg.AgentOrchestrator.Infrastructure.Tests;

// Parallel-safe: the model uses immutable snapshots, a supplied clock and a read-only contract.
public sealed class PendingLandingHoldTransitionModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly MergeTrainReceipt Receipt = CreateReceipt("manifest");
    private static readonly GoalId Peer = new(new string('b', 32));
    private static readonly PendingLandingAdmissionHold.Decision Proposal = new(Peer, Receipt, "peer hold");

    [Fact]
    public void DocumentedStates_ReachNamedExitsWithinTheirBounds()
    {
        var doc = ReadM4();
        Assert.Equal(Enum.GetNames<Stage>(), ReadStates(doc, "Hold states are"));
        Assert.Equal(Enum.GetNames<Disposition>(), ReadStates(doc, "Reservation dispositions are"));
        var rows = doc.Split('\n').Where(line => line.StartsWith('|')).Skip(2).Select(line => line.Split('|')).ToArray();
        var m4Rows = rows.Where(fields => !fields[2].Contains("M3 passed-pair reservation", StringComparison.Ordinal)
            && fields[1].Trim() != "PassedPairPeerHeld").ToArray();
        Assert.NotEmpty(m4Rows);
        Assert.All(m4Rows, row => Assert.Equal("`PendingLandingHoldTransitions.Apply`", row[4].Trim()));
        Assert.DoesNotContain("Proposed", doc, StringComparison.OrdinalIgnoreCase);

        var minutes = ReadBound(m4Rows, "Pending", "Expired", "minutes");
        var ticks = ReadBound(m4Rows, "Expired", "Retired with Expired marker", "tick");
        var passes = ReadBound(m4Rows, "Reserved", "Dropped", "pass");
        Assert.Equal(passes, ReadBound(m4Rows, "Reserved", "Consumed", "pass"));
        Assert.Equal(minutes, ReadBound(m4Rows, "Process-local state", "Absent", "minutes"));
        Assert.Equal(HoldBudget, TimeSpan.FromMinutes(minutes));

        var boundedStates = ReadStates(doc, "", "have bounded exits");
        Assert.Equal([nameof(Stage.Pending), nameof(Stage.Expired), nameof(Disposition.Reserved)], boundedStates);
        foreach (var state in boundedStates)
        {
            switch (state)
            {
                case nameof(Stage.Pending):
                    CheckPendingExit(minutes);
                    break;
                case nameof(Stage.Expired):
                    CheckExpiredExit(minutes, ticks);
                    break;
                case nameof(Disposition.Reserved):
                    CheckReservedExits(passes);
                    break;
                default:
                    throw new InvalidOperationException($"Missing bounded exit scenario for {state}.");
            }
        }
    }

    [Fact]
    public void Expiry_RejectsM4ProposalsAndObservations_WhileM1HasItsOwnAuthority()
    {
        var pending = StartHold();
        var peer = new Goal(Peer, "Independent peer", [new(new TaskId("task"), "Verify peer", AgentRole.Developer)]);
        var ready = new GateReadyCandidateProjectionResult.Ready(new GateReadyCandidateProjection(
            Peer, GoalLifecycleState.Verified, GateReadyVerificationState.Satisfied,
            ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, ["src/peer.cs"], [],
            new GateReadyMergeEvidence(new string('d', 40), Receipt.Identity.ObservedMainRevision,
                GateReadyMergeStatus.Clean, GateReadyMergeReason.NoConflictsDetected)));
        Assert.Equal(Peer, Assert.Single(PendingLandingAdmissionHold.Evaluate([peer], [], pending.Active, _ => ready)).GoalId);

        var deadline = Start + HoldBudget;
        var expiry = Apply(pending, new OwningTick(), deadline);
        Assert.Equal(Receipt, Assert.Single(expiry.Expired));
        Assert.Empty(expiry.State.Reservations);
        Assert.Null(expiry.Consumed);
        Assert.Empty(PendingLandingAdmissionHold.Evaluate([peer], [], expiry.State.Active,
            _ => throw new InvalidOperationException("Expired hold reached peer projection.")));

        var retired = Apply(expiry.State, new PassEnded(), deadline).State;
        AssertTerminal(Apply(retired, new OwningTick(), deadline).State, Receipt, deadline);
        AssertTerminal(expiry.State, Receipt, deadline);
        var independentMemberHold = Apply(expiry.State, new ReservationProposed(Proposal, MemberHeldSource: true), deadline);
        Assert.Equal(Result.Applied, independentMemberHold.Result);
        Assert.Equal(Disposition.Consumed,
            Apply(independentMemberHold.State, new ReservationApplied(Peer), deadline).Consumed?.Disposition);
    }

    [Fact]
    public void DeadlineDuringPass_PreventsCreationOrConsumption()
    {
        var pending = StartHold();
        var deadline = Start + HoldBudget;
        var reserved = Reserve(pending, deadline.AddTicks(-1));

        AssertRejected(pending, new ReservationProposed(Proposal, MemberHeldSource: false), deadline);
        var atDeadline = Apply(reserved, new ReservationApplied(Peer), deadline);
        Assert.Null(atDeadline.Consumed);
        Assert.Equal(Disposition.Dropped, atDeadline.State.Reservations[Peer].Disposition);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindingChange_ReleasesOldPairAndDropsItsReservation(bool retryableObservation)
    {
        var reserved = Reserve(StartHold(), Start);
        var replacement = CreateReceipt("replacement manifest");
        Assert.Equal(Receipt.ReceiptId, replacement.ReceiptId);
        Assert.NotEqual(Receipt.Identity.Value, replacement.Identity.Value);

        var now = Start.AddMinutes(1);
        var observed = Apply(reserved, new ExistingHoldObserved(replacement), now);
        Assert.Equal(Result.Applied, observed.Result);
        Assert.Empty(observed.State.Held);
        Assert.Equal(Stage.Released, observed.State.Terminal[Binding.Of(Receipt)]);
        Assert.Equal(Disposition.Dropped, observed.State.Reservations[Peer].Disposition);
        AssertTerminal(observed.State, Receipt, now);

        var started = Apply(observed.State, new RetryableLandingObserved(replacement), now);
        Assert.Equal(Result.Applied, started.Result);
        Assert.Equal(now, started.State.Held[replacement.ReceiptId].FirstHeldAt);
        var stale = Apply(started.State, new BindingChanged(Binding.Of(Receipt)), now);
        Assert.Same(started.State, stale.State);
        Assert.Equal(replacement, Assert.Single(stale.State.Active));

        var replacementReservation = Apply(stale.State,
            new ReservationProposed(Proposal with { Receipt = replacement }, MemberHeldSource: false), now);
        Assert.Equal(Result.Applied, replacementReservation.Result);
        Assert.Equal(Disposition.Reserved, replacementReservation.State.Reservations[Peer].Disposition);

        Event terminalObservation = retryableObservation
            ? new RetryableLandingObserved(Receipt)
            : new ExistingHoldObserved(Receipt);
        var rejected = Apply(replacementReservation.State, terminalObservation, now);
        Assert.Equal(Result.Rejected, rejected.Result);
        Assert.Empty(rejected.State.Held);
        Assert.Empty(rejected.State.Observed);
        Assert.Equal(Stage.Released, rejected.State.Terminal[Binding.Of(Receipt)]);
        Assert.Equal(Stage.Released, rejected.State.Terminal[Binding.Of(replacement)]);
        Assert.Equal(Disposition.Dropped, rejected.State.Reservations[Peer].Disposition);
        AssertRejected(rejected.State, new ReservationApplied(Peer), now);
        AssertTerminal(rejected.State, Receipt, now);
    }

    [Theory]
    [InlineData("unobserved")]
    [InlineData("main moved")]
    [InlineData("released")]
    public void Release_TerminalBindingCannotBeRevived(string cause)
    {
        var pending = StartHold();
        var now = Start.AddMinutes(1);
        var released = cause switch
        {
            "unobserved" => Apply(Apply(pending, new OwningTick(), now).State, new ReceiptNoLongerObserved(), now),
            "main moved" => Apply(Reserve(pending, Start), new MainMovedByLanding(), now),
            _ => Apply(pending, new ReceiptNoLongerObserved(Binding.Of(Receipt)), now)
        };
        Assert.Equal(Result.Applied, released.Result);
        Assert.Equal(Stage.Released, released.State.Terminal[Binding.Of(Receipt)]);
        Assert.Empty(released.State.Held);
        Assert.Empty(released.State.Observed);
        if (cause == "main moved") Assert.Equal(Disposition.Dropped, released.State.Reservations[Peer].Disposition);
        AssertTerminal(released.State, Receipt, now);
    }

    [Fact]
    public void Restart_ClearsTerminalAndOutstandingState_AndStartsOneNewBudget()
    {
        var deadline = Start + HoldBudget;
        var expired = Apply(Reserve(StartHold(), Start), new OwningTick(), deadline).State;
        var withMemberReservation = Apply(expired, new ReservationProposed(Proposal, MemberHeldSource: true), deadline).State;
        Assert.Equal(Disposition.Reserved, withMemberReservation.Reservations[Peer].Disposition);
        AssertTerminal(expired, Receipt, deadline);

        var restarted = Apply(withMemberReservation, new Restart(), deadline);
        Assert.Equal(Result.Applied, restarted.Result);
        Assert.Same(State.Absent, restarted.State);
        var retried = StartHold(restarted.State, deadline);
        var newDeadline = deadline + HoldBudget;
        var before = Apply(retried, new OwningTick(), newDeadline.AddTicks(-1));
        Assert.Empty(before.Expired);
        var after = Apply(before.State, new OwningTick(), newDeadline);
        Assert.Equal(Receipt, Assert.Single(after.Expired));
        AssertTerminal(after.State, Receipt, newDeadline);
    }

    private static void CheckPendingExit(int minutes)
    {
        var pending = StartHold();
        var deadline = Start.AddMinutes(minutes);
        var before = Apply(Apply(pending, new PassEnded(), Start).State, new OwningTick(), deadline.AddTicks(-1));
        Assert.Empty(before.Expired);
        Assert.Empty(before.State.Observed);
        var retry = Apply(before.State, new RetryableLandingObserved(Receipt with
        {
            CompletedAt = deadline.AddTicks(-1),
            GateElapsedMilliseconds = 2
        }), deadline.AddTicks(-1));
        Assert.Equal(Result.Replay, retry.Result);
        Assert.Equal(Start, retry.State.Held[Receipt.ReceiptId].FirstHeldAt);
        Assert.Contains(Binding.Of(Receipt), retry.State.Observed);
        Assert.Empty(before.State.Observed);

        var expired = Apply(retry.State, new OwningTick(), deadline);
        Assert.Equal(Result.Applied, expired.Result);
        Assert.Equal(Receipt, Assert.Single(expired.Expired));
        Assert.Equal(Stage.Expired, expired.State.Held[Receipt.ReceiptId].Stage);
        Assert.Empty(expired.State.Observed);
        Assert.Empty(expired.State.Active);
    }

    private static void CheckExpiredExit(int minutes, int ticks)
    {
        var deadline = Start.AddMinutes(minutes);
        var expiry = Apply(StartHold(), new OwningTick(), deadline);
        Assert.Equal(Stage.Expired, expiry.State.Held[Receipt.ReceiptId].Stage);
        foreach (var exit in new Event[] { new PassEnded(), new OwningTick() })
        {
            var retired = Apply(expiry.State, exit, deadline);
            Assert.Equal(Result.Applied, retired.Result);
            Assert.InRange(retired.State.Pass - expiry.State.Pass, 0L, (long)ticks);
            Assert.Empty(retired.State.Held);
            Assert.Empty(retired.State.Observed);
            Assert.Equal(Stage.Expired, retired.State.Terminal[Binding.Of(Receipt)]);
            AssertTerminal(Apply(retired.State, new OwningTick(), deadline).State, Receipt, deadline);
        }
    }

    private static void CheckReservedExits(int passes)
    {
        var reserved = Reserve(StartHold(), Start);
        var replay = Apply(reserved, new ReservationProposed(Proposal, MemberHeldSource: false), Start);
        Assert.Equal(Result.Replay, replay.Result);
        Assert.Same(reserved, replay.State);

        var consumed = Apply(replay.State, new ReservationApplied(Peer), Start);
        Assert.Equal(Disposition.Consumed, consumed.Consumed?.Disposition);
        Assert.Equal(reserved.Pass, consumed.State.Pass);
        Assert.Null(Apply(consumed.State, new ReservationApplied(Peer), Start).Consumed);

        foreach (var exit in new Event[] { new PassEnded(), new OwningTick() })
        {
            var dropped = Apply(reserved, exit, Start);
            Assert.Equal(Disposition.Dropped, dropped.State.Reservations[Peer].Disposition);
            Assert.InRange(dropped.State.Pass - reserved.Pass, 0L, (long)passes);
            AssertRejected(dropped.State, new ReservationApplied(Peer), Start);
        }
        var next = Apply(Apply(reserved, new PassEnded(), Start).State, new OwningTick(), Start);
        var seen = Apply(next.State, new ExistingHoldObserved(Receipt), Start);
        Assert.Equal(next.State.Pass, Reserve(seen.State, Start).Reservations[Peer].Pass);
    }

    private static State StartHold() => StartHold(State.Absent, Start);

    private static State StartHold(State state, DateTimeOffset time)
    {
        var opened = Apply(state, new OwningTick(), time);
        var held = Apply(opened.State, new RetryableLandingObserved(Receipt), time);
        Assert.Equal(Result.Applied, held.Result);
        Assert.Equal(Stage.Pending, held.State.Held[Receipt.ReceiptId].Stage);
        return held.State;
    }

    private static State Reserve(State state, DateTimeOffset now)
    {
        var result = Apply(state, new ReservationProposed(Proposal, MemberHeldSource: false), now);
        Assert.Equal(Result.Applied, result.Result);
        Assert.Equal(Disposition.Reserved, result.State.Reservations[Peer].Disposition);
        Assert.Null(result.Consumed);
        return result.State;
    }

    private static void AssertTerminal(State state, MergeTrainReceipt receipt, DateTimeOffset now)
    {
        AssertRejected(state, new RetryableLandingObserved(receipt), now);
        AssertRejected(state, new ExistingHoldObserved(receipt), now);
        AssertRejected(state, new ReservationProposed(Proposal with { Receipt = receipt }, MemberHeldSource: false), now);
    }

    private static void AssertRejected(State state, Event change, DateTimeOffset now)
    {
        var decision = Apply(state, change, now);
        Assert.Equal(Result.Rejected, decision.Result);
        Assert.Same(state, decision.State);
        Assert.Null(decision.Consumed);
    }

    private static MergeTrainReceipt CreateReceipt(string manifest)
    {
        var revision = new string('a', 40);
        var member = new MergeTrainMemberBinding(new GoalId(new string('a', 32)), revision, revision, ["src/member.cs"], [],
            ChangeRiskTier.Behavior, ConductorTransitionDecision.Auto, "Clean", "NoConflictsDetected", revision);
        var other = member with { GoalId = new GoalId(new string('c', 32)) };
        var identity = MergeTrainIdentity.Create([member, other], new string('e', 40), revision, manifest);
        return new("receipt", identity, MergeTrainGateOutcome.Passed, Start, 1, [], 0, []);
    }

    private static string ReadM4()
    {
        var doc = File.ReadAllText(Path.Combine(VerifiedRepositoryRoot.Find(), "docs", "gate-admission-state-machines.md"));
        var start = doc.IndexOf("## M4.", StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing M4 model.");
        var end = doc.IndexOf("## M5.", start, StringComparison.Ordinal);
        Assert.True(end > start, "Missing end of M4 model.");
        return doc[start..end];
    }

    private static string[] ReadStates(string doc, string prefix, string suffix = "")
    {
        const string heading = "**States.** ";
        var line = Assert.Single(doc.Split('\n'), line => line.StartsWith(heading, StringComparison.Ordinal));
        var list = Regex.Match(line[heading.Length..],
            $@"(?:^|\. )({Regex.Escape(prefix)}[\w, ]+){Regex.Escape(suffix)}\.");
        Assert.True(list.Success, $"Missing M4 state classification {prefix}{suffix}.");
        return Regex.Split(list.Groups[1].Value[prefix.Length..].Trim(), ", | and ");
    }

    private static int ReadBound(string[][] rows, string from, string to, string unit)
    {
        var row = Assert.Single(rows, fields => fields[1].Trim() == from && fields[3].Trim() == to);
        var bound = Regex.Match(row[5], $@"\b(\d+) {unit}\b");
        Assert.True(bound.Success, $"Missing bound for {from} to {to}.");
        return int.Parse(bound.Groups[1].Value, CultureInfo.InvariantCulture);
    }
}
