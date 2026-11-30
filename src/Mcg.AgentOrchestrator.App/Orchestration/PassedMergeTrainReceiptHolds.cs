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

    internal void BeginPass()
    {
        _pass = Guid.NewGuid();
        _ledger.ApplyToAll(new MergeTrainReceiptTransitions.BeginPass(), _utcNow());
        PendingLandings.BeginPass();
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
        if (moved is not null && state.Stage != Stage.MemberHeld)
            store?.InvalidateStaleReceipt(receipt, moved);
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
        PendingLandings.EndPass();
        _ledger.ApplyToAll(new MergeTrainReceiptTransitions.EndPass(), _utcNow());
    }

    internal void Reconcile(MergeTrainAcceptanceStore store, IReadOnlyList<MergeTrainReceipt> pending)
    {
        var active = _ledger.Active.Concat(pending.Select(MergeTrainAcceptanceStore.GenerationOf)).ToHashSet();
        var stillWaiting = store.ReconcilePassedReceipts(_pass, active);
        _ledger.RetireDisposed(generation => !stillWaiting.Contains(generation), _utcNow());
    }

    internal bool ReportStaleOnce(HashSet<string> reported, MergeTrainReceipt receipt) =>
        HoldLedger.ReportStaleOnce(reported, StaleKey(receipt), _utcNow());

    internal void RetireStaleReport(HashSet<string> reported, MergeTrainReceipt receipt) =>
        HoldLedger.RetireStaleReport(reported, StaleKey(receipt), _utcNow());

    private static string StaleKey(MergeTrainReceipt receipt) => $"{receipt.ReceiptId}:{receipt.CompletedAt.UtcTicks}";
}
