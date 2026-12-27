using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Local reservations are owned by one batch loop. The store retains receipt generation deadlines.
internal sealed class PassedMergeTrainReceiptHolds
{
    internal const int PassedTrainReceiptHoldTickLimit = HoldTickLimit;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly HoldLedger _ledger = new();
    private readonly Dictionary<string, (Generation Generation, PassedMergeTrainReceiptSelector.Decline Decline)> _passDecisions = [];
    private Guid _pass;

    internal PassedMergeTrainReceiptHolds(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        PendingLandings = new(utcNow);
    }

    internal PendingMergeTrainLandingHolds PendingLandings { get; }

    internal sealed record Observation(
        string MainRevision,
        IReadOnlyDictionary<GoalId, string?> CandidateRevisions,
        IReadOnlySet<GoalId> NotReadyGoalIds, string IntegrationBranch,
        IReadOnlyDictionary<GoalId, string>? LandingHeldRequestIds = null);

    internal sealed record Decision(
        int HeldTicks = 0,
        GoalId? BlockedMember = null,
        IReadOnlyList<GoalId>? HeldGoalIds = null,
        bool Released = false,
        string? Moved = null,
        string? ReleaseReason = null,
        string? HoldRequestId = null);

    internal IReadOnlySet<GoalId> HeldGoalIds => _ledger.HeldGoalIds.Concat(PendingLandings.HeldGoalIds).ToHashSet();

    internal void BeginDrainPass() => _pass = Guid.NewGuid();

    internal IReadOnlyList<MergeTrainReceipt> BeginPass()
    {
        _pass = Guid.NewGuid();
        _ledger.ApplyToAll(new MergeTrainReceiptTransitions.BeginPass(), _utcNow());
        return PendingLandings.BeginPass();
    }

    internal Decision Observe(MergeTrainReceipt receipt, Observation observation, MergeTrainAcceptanceStore? store = null)
    {
        var generation = MergeTrainAcceptanceStore.GenerationOf(receipt);
        var state = _ledger.Read(generation);
        var moved = !string.Equals(receipt.Identity.ObservedMainRevision, observation.MainRevision,
            StringComparison.Ordinal) ? observation.IntegrationBranch : null;
        var unknownRevision = false;
        foreach (var member in receipt.Identity.Members)
        {
            if (!observation.CandidateRevisions.TryGetValue(member.GoalId, out var revision) || revision is null)
            {
                unknownRevision = true;
            }
            else if (moved is null && !string.Equals(member.CandidateRevision, revision, StringComparison.Ordinal))
            {
                moved = $"member:{member.GoalId.Value[..8]}";
            }
        }
        string? request = null;
        GoalId? operatorHeld = null;
        foreach (var member in receipt.Identity.Members)
        {
            if (observation.NotReadyGoalIds.Contains(member.GoalId) &&
                observation.LandingHeldRequestIds?.TryGetValue(member.GoalId, out var requestId) == true)
            {
                operatorHeld = member.GoalId;
                request = requestId;
                break;
            }
        }

        var now = _utcNow();
        var knownBinding = moved is null && !unknownRevision;
        var decision = Apply(state, new MergeTrainReceiptTransitions.Observe(knownBinding, operatorHeld is not null), now);
        if (decision.Result != Result.Applied) return new();
        var members = receipt.Identity.Members.Select(member => member.GoalId).ToArray();
        if (!knownBinding)
        {
            _ledger.Update(generation, decision, members);
            return new(Moved: state.Stage == Stage.MemberHeld ? moved : null);
        }
        if (state.Stage == Stage.Released)
        {
            _ledger.Update(generation, decision, members);
            return new();
        }
        if (decision.State.Stage == Stage.Released)
        {
            store?.ObserveMemberWait(receipt, released: true);
            _ledger.Update(generation, decision, members);
            return new(BlockedMember: operatorHeld, Released: true,
                ReleaseReason: decision.Reason == "landing-held" ? decision.Reason : null, HoldRequestId: request);
        }
        if (store?.ObserveMemberWait(receipt, released: false) == false)
        {
            _ledger.Update(generation, Apply(decision.State, new Retire(), now), members);
            return new();
        }
        _ledger.Update(generation, decision, members);
        var blocked = receipt.Identity.Members.First(member => observation.NotReadyGoalIds.Contains(member.GoalId));
        // A criterion evidence gap can block grouped admission while leaving solo admission
        // eligible, so every member needs the receipt hold until it is released or stale.
        return new(decision.State.HeldTicks, blocked.GoalId, members);
    }

    internal void EndPass()
    {
        PendingLandings.ReleaseUnobserved();
        _ledger.ApplyToAll(new MergeTrainReceiptTransitions.EndPass(), _utcNow());
    }

    internal void RecordSilent(MergeTrainReceipt receipt, PassedMergeTrainReceiptSelector.Decline decline) =>
        _passDecisions[receipt.Identity.Value] = (MergeTrainAcceptanceStore.GenerationOf(receipt), decline);

    internal bool HasDecision(MergeTrainReceipt receipt) =>
        _passDecisions.TryGetValue(receipt.Identity.Value, out var entry) &&
        entry.Generation == MergeTrainAcceptanceStore.GenerationOf(receipt);

    internal void DiscardPassDecisions() => _passDecisions.Clear();

    internal void RecordDecline(MergeTrainReceipt receipt, PassedMergeTrainReceiptSelector.Decline decline,
        int tick, Action<string> report)
    {
        RecordSilent(receipt, decline);
        report($"TRAIN_RECEIPT_DECLINED tick={tick} train={receipt.Identity.Value} receipt={receipt.ReceiptId} " +
            $"reason={decline.Reason} {decline.Facts}");
        foreach (var member in receipt.Identity.Members)
            report($"TRAIN_RECEIPT_MEMBER_REFUSED tick={tick} train={receipt.Identity.Value} receipt={receipt.ReceiptId} " +
                $"goal={member.GoalId.Value[..8]} reason={decline.Reason} {decline.Facts}");
    }

    internal void Reconcile(MergeTrainAcceptanceStore store, IReadOnlyList<MergeTrainReceipt> pending,
        HashSet<string> reported, Action<string>? reportExpiry = null, bool suppressed = false)
    {
        var active = _ledger.Active.Concat(pending.Select(MergeTrainAcceptanceStore.GenerationOf)).ToHashSet();
        var decisions = _passDecisions.ToDictionary(pair => pair.Key,
            pair => (pair.Value.Generation, pair.Value.Decline.ForPass(_pass)));
        var (stillWaiting, prepared, expired) = store.ReconcilePassedReceipts(_pass, active, decisions, suppressed);
        DiscardPassDecisions();
        var now = _utcNow();
        foreach (var (train, generation, members, decision) in expired)
        {
            var reason = decision.Reason;
            reportExpiry?.Invoke($"TRAIN_RECEIPT_EXPIRED train={train} receipt={generation.ReceiptId} " +
                $"invalidation=UnusedPassedExpired lastDecline={reason}");
            foreach (var member in members)
                reportExpiry?.Invoke($"TRAIN_RECEIPT_MEMBER_REFUSED train={train} receipt={generation.ReceiptId} " +
                    $"goal={member.Value[..8]} reason=UnusedPassedExpired lastDecline={reason}");
        }
        var retained = stillWaiting.Concat(prepared).ToHashSet();
        _ledger.RetireDisposed(generation => !stillWaiting.Contains(generation), now);
        // A prepared generation can still be offered for replay and observed as stale.
        HoldLedger.RetireStaleReports(reported, retained, now);
    }

    internal bool ReportStaleOnce(HashSet<string> reported, MergeTrainReceipt receipt) =>
        HoldLedger.ReportStaleOnce(reported, MergeTrainAcceptanceStore.GenerationOf(receipt), _utcNow());
}
