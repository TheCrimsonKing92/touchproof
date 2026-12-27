using Mcg.AgentOrchestrator.Core;
using static Mcg.AgentOrchestrator.Infrastructure.MergeTrainReceiptTransitions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Owns receipt observation and selection; storage, git and identity validation stay with the driver.
internal static class PassedMergeTrainReceiptSelector
{
    internal enum DeclineReason
    {
        UnresolvedMain, TooFewMembers, EarlierSelectionKept, StaleMain, StaleMember,
        SuppressedPair, IdentityCheckFailed, MemberNotReady, RefusedCarryHold,
        MemberDecidedThisTick, SeniorityBlock, DrainAdmissionOnly,
        Landed, LandingNotCompleted, NotSelected, MissingMember
    }

    internal sealed record Decline(DeclineReason Reason, string Facts)
    {
        internal PassDecision ForPass(Guid pass)
        {
            var (kind, owner, wake) = Classify(Reason);
            var reason = $"{Reason} {Facts}";
            return new(pass, kind, reason[..Math.Min(512, reason.Length)], owner, wake);
        }
    }

    private static (DecisionKind Kind, string Owner, string Wake) Classify(DeclineReason reason) => reason switch
    {
        DeclineReason.Landed => (DecisionKind.LandNow, "receipt-admission", "none"),
        DeclineReason.UnresolvedMain => (DecisionKind.Defer, "integration-branch", "main-resolves"),
        DeclineReason.EarlierSelectionKept => (DecisionKind.Defer, "receipt-admission", "kept-selection-resolves"),
        DeclineReason.SuppressedPair => (DecisionKind.Defer, "pair-suppression-guard", "pair-guard-retires"),
        DeclineReason.MemberNotReady => (DecisionKind.Defer, "member-readiness", "member-ready-or-hold-release"),
        DeclineReason.RefusedCarryHold => (DecisionKind.Defer, "refused-carry-hold", "hold-release"),
        DeclineReason.MemberDecidedThisTick => (DecisionKind.Defer, "receipt-admission", "next-pass"),
        DeclineReason.SeniorityBlock => (DecisionKind.Defer, "bypass-seniority", "senior-resolves"),
        DeclineReason.NotSelected => (DecisionKind.Defer, "receipt-admission", "next-eligible-selection"),
        DeclineReason.LandingNotCompleted => (DecisionKind.Defer, "merge-train-landing", "next-pass"),
        DeclineReason.TooFewMembers or DeclineReason.StaleMain or DeclineReason.StaleMember or
            DeclineReason.IdentityCheckFailed => (DecisionKind.Retire, "merge-train-gate", "replacement-receipt"),
        DeclineReason.MissingMember => (DecisionKind.Retire, "membership-reconciliation", "membership-reconciled"),
        DeclineReason.DrainAdmissionOnly => (DecisionKind.Suppressed, "drain", "drain-exit"),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown receipt disposition.")
    };

    internal enum OmissionReason
    {
        SelectionExcluded,
        RebaseConflict,
        StaleBinding,
        MaterializationFailure,
        RedNewestMember,
        RedAttributedMember
    }

    internal static IReadOnlyList<(GoalId GoalId, OmissionReason Reason)> Omissions(
        ConductorMergeTrainSelection selection, MergeTrainReceipt receipt,
        IReadOnlyList<MergeTrainEjection> ejections)
    {
        var selected = selection.Members.Select(member => member.GoalId).ToHashSet();
        var reasons = ejections.GroupBy(ejection => ejection.GoalId)
            .ToDictionary(group => group.Key, group => group.Last().Reason);
        // Bisection shrinks the gated identity. Attempt ejections retain its original members.
        return receipt.Identity.Members.Select(member => member.GoalId)
            .Concat(ejections.Select(ejection => ejection.GoalId)).Distinct()
            .Where(goalId => !selected.Contains(goalId))
            .Select(goalId => (goalId, reasons.TryGetValue(goalId, out var reason) &&
                Enum.TryParse<OmissionReason>(reason.ToString(), out var typed) && Enum.IsDefined(typed)
                    ? typed : OmissionReason.SelectionExcluded)).ToArray();
    }

    internal static IReadOnlyList<(ConductorMergeTrainSelection Selection, MergeTrainReceipt Receipt)> Find(
        IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> candidates,
        IReadOnlySet<string> ineligibleGoalIds,
        Action<MergeTrainReceipt, string> onStale,
        Action<MergeTrainReceipt, PassedMergeTrainReceiptHolds.Observation>? onBlocked,
        IReadOnlyList<Goal>? observationGoals,
        IReadOnlySet<GoalId>? receiptObservationGoalIds,
        Func<Goal, (string? BranchHeadSha, string? MainHeadSha)> resolveReceiptHeads,
        IReadOnlyCollection<Goal>? kernelGoals,
        Func<GoalId, IReadOnlyList<MergeTrainReceipt>> readPassedReceipts,
        Func<IReadOnlySet<string>> readSuppressedPairs,
        Func<ConductorMergeTrainSelection, MergeTrainReceipt, bool> hasCurrentIdentity, string integrationBranch,
        Action<MergeTrainReceipt, Decline>? onDeclined = null)
    {
        var ready = candidates
            .Where(candidate => candidate.ProjectionResult is GateReadyCandidateProjectionResult.Ready)
            .ToDictionary(candidate => candidate.GoalId,
                candidate => ((GateReadyCandidateProjectionResult.Ready)candidate.ProjectionResult).Projection);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var suppressed = readSuppressedPairs();
        var selections = new List<(ConductorMergeTrainSelection, MergeTrainReceipt)>();
        var resolveHeads = resolveReceiptHeads;
        var observationGoalIds = onBlocked is not null && observationGoals is not null
            ? candidates.Select(candidate => candidate.GoalId).Concat(observationGoals
                .Where(goal => receiptObservationGoalIds?.Contains(goal.Id) == true)
                .Select(goal => goal.Id)).Distinct()
            : candidates.Select(candidate => candidate.GoalId);
        foreach (var goalId in observationGoalIds)
        {
            ready.TryGetValue(goalId, out var first);
            if (first is null && onBlocked is null)
            {
                continue;
            }
            // Most eligible goals have no receipt. Do not resolve git heads until one exists.
            var receipts = readPassedReceipts(goalId);
            if (receipts.Count == 0)
            {
                continue;
            }
            var observationGoal = first is null ? observationGoals?.SingleOrDefault(goal => goal.Id == goalId) : null;
            var observedMain = first?.MainRevision ?? (observationGoal is null ? null :
                resolveHeads(observationGoal).MainHeadSha);
            if (observedMain is null)
            {
                // A peer may still resolve main and select this receipt.
                foreach (var waiting in receipts.Where(item => !seen.Contains(item.ReceiptId)))
                    onDeclined?.Invoke(waiting, new(DeclineReason.UnresolvedMain,
                        $"goal={goalId.Value[..8]} branch={integrationBranch}"));
                continue;
            }
            foreach (var receipt in receipts)
            {
                if (!seen.Add(receipt.ReceiptId)) continue;
                if (receipt.Identity.Members.Count < ConductorMergeTrainSelector.MinimumCompositionMembers)
                {
                    onDeclined?.Invoke(receipt, new(DeclineReason.TooFewMembers,
                        $"members={receipt.Identity.Members.Count} minimum={ConductorMergeTrainSelector.MinimumCompositionMembers}"));
                    continue;
                }
                var notReady = receipt.Identity.Members.Where(member =>
                        ineligibleGoalIds.Contains(member.GoalId.Value) || !ready.ContainsKey(member.GoalId))
                    .Select(member => member.GoalId).ToHashSet();
                if (notReady.Count > 0)
                {
                    if (onBlocked is not null)
                    {
                        var revisions = receipt.Identity.Members.ToDictionary(member => member.GoalId, member =>
                        {
                            if (ready.TryGetValue(member.GoalId, out var projection))
                            {
                                return projection.CandidateRevision;
                            }
                            var goal = kernelGoals
                                .SingleOrDefault(goal => goal.Id == member.GoalId);
                            return goal is null ? null : resolveHeads(goal).BranchHeadSha;
                        });
                        onBlocked(receipt, new(observedMain, revisions, notReady, integrationBranch));
                    }
                    continue;
                }
                if (selections.Count > 0)
                {
                    onDeclined?.Invoke(receipt, new(DeclineReason.EarlierSelectionKept,
                        $"kept={selections[0].Item2.ReceiptId}"));
                    // Keep observing blocked receipts, but preserve the first landable selection.
                    continue;
                }
                if (!string.Equals(receipt.Identity.ObservedMainRevision, observedMain,
                        StringComparison.Ordinal))
                {
                    onDeclined?.Invoke(receipt, new(DeclineReason.StaleMain,
                        $"branch={integrationBranch} expected={receipt.Identity.ObservedMainRevision} current={observedMain}"));
                    onStale(receipt, integrationBranch);
                    continue;
                }
                var movedMember = receipt.Identity.Members.FirstOrDefault(member =>
                    !string.Equals(member.CandidateRevision, ready[member.GoalId].CandidateRevision,
                        StringComparison.Ordinal));
                if (movedMember is not null)
                {
                    onDeclined?.Invoke(receipt, new(DeclineReason.StaleMember,
                        $"member={movedMember.GoalId.Value[..8]} expected={movedMember.CandidateRevision} current={ready[movedMember.GoalId].CandidateRevision}"));
                    onStale(receipt, $"member:{movedMember.GoalId.Value[..8]}");
                    continue;
                }
                var members = receipt.Identity.Members.Select(member => ready[member.GoalId]).ToArray();
                if (suppressed.Count > 0)
                {
                    var pair = members.SelectMany((member, index) => members.Skip(index + 1)
                        .Select(peer => (Member: member, Peer: peer)))
                        .FirstOrDefault(p => suppressed.Contains(GroupedPairFingerprint.Compute(p.Member, p.Peer)));
                    if (pair.Member is not null)
                    {
                        onDeclined?.Invoke(receipt, new(DeclineReason.SuppressedPair,
                            $"pair={pair.Member.GoalId.Value[..8]},{pair.Peer.GoalId.Value[..8]}"));
                        continue;
                    }
                }
                var selection = new ConductorMergeTrainSelection(members);
                if (!hasCurrentIdentity(selection, receipt))
                {
                    onDeclined?.Invoke(receipt, new(DeclineReason.IdentityCheckFailed,
                        $"members={string.Join(",", members.Select(m => $"{m.GoalId.Value[..8]}:{m.CandidateRevision}"))} main={observedMain}"));
                    continue;
                }
                selections.Add((selection, receipt));
                // Landing this train moves main; every other receipt must be checked next tick.
                if (onBlocked is null)
                {
                    return selections;
                }
            }
        }
        return selections;
    }
}
