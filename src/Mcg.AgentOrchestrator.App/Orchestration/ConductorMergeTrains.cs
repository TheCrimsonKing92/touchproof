using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record ConductorMergeTrainSelection(IReadOnlyList<GateReadyCandidateProjection> Members)
{
    internal IReadOnlyList<MergeTrainMemberBinding> BindMembers(Func<GoalId, int?>? briefVersion = null) => Members.Select(member =>
        new MergeTrainMemberBinding(
            member.GoalId,
            member.BranchRevision,
            member.CandidateRevision,
            member.LandingPaths,
            member.ResourceKeys,
            member.ChangeRiskTier,
            member.AutoPromotionDisposition,
            member.MergeEvidence.Status.ToString(),
            member.MergeEvidence.Reason.ToString(), BriefVersion: briefVersion?.Invoke(member.GoalId),
            OwnChangeIdentity: member.OwnChangeIdentity)).ToArray();
}

internal sealed record ConductorMergeTrainRunResult(
    MergeTrainReceipt? Receipt,
    IReadOnlyDictionary<string, ConductorAdvanceResult> MemberResults,
    IReadOnlyList<MergeTrainEjection> Ejections,
    string Detail,
    GroupedLandingOutcome? LandingOutcome = null)
{
    internal bool GateStarted { get; init; }

    // The last recorded gate receipt is separate from the passed receipt eligible for landing.
    internal MergeTrainReceipt? RecordedReceipt { get; init; } = Receipt;
}

internal static class ConductorMergeTrainSelector
{
    // New grouped admission starts at two members and prefers three when compatible.
    internal const int MinimumCompositionMembers = 2;
    internal const int MinimumMembers = 2;
    internal const int MaximumMembers = 3;

    internal static ConductorMergeTrainSelection? Select(
        IReadOnlyList<ConductorSpeculativeAcceptanceCandidate> orderedCandidates,
        IReadOnlySet<string>? suppressedPairFingerprints = null,
        IReadOnlySet<string>? ineligibleGoalIds = null,
        IReadOnlySet<string>? trainImplicatedMemberKeys = null,
        Action<GoalId, ConductorMergeTrainSkipReason>? onSkipped = null,
        Action<GoalId, string>? onLeftOut = null)
    {
        ArgumentNullException.ThrowIfNull(orderedCandidates);
        var selected = new List<GateReadyCandidateProjection>(MaximumMembers);
        for (var i = 0; i < orderedCandidates.Count; i++)
        {
            var candidate = orderedCandidates[i];
            if (candidate.ProjectionResult is GateReadyCandidateProjectionResult.Excluded excluded)
            {
                onLeftOut?.Invoke(candidate.GoalId, $"excluded:{excluded.Reason}");
                continue;
            }
            var projection = ((GateReadyCandidateProjectionResult.Ready)candidate.ProjectionResult).Projection;
            if (SkipReason(candidate.GoalId, projection, selected, suppressedPairFingerprints,
                    ineligibleGoalIds, trainImplicatedMemberKeys) is { } reason)
            {
                onSkipped?.Invoke(candidate.GoalId, reason);
                onLeftOut?.Invoke(candidate.GoalId, reason.ToString());
                continue;
            }
            selected.Add(projection);
            if (selected.Count == MaximumMembers)
            {
                if (onLeftOut is not null)
                    for (var remaining = i + 1; remaining < orderedCandidates.Count; remaining++)
                        onLeftOut(orderedCandidates[remaining].GoalId, "member-cap");
                break;
            }
        }
        return selected.Count >= MinimumMembers
            ? new ConductorMergeTrainSelection(Array.AsReadOnly(selected.ToArray()))
            : null;
    }

    private static ConductorMergeTrainSkipReason? SkipReason(
        GoalId goalId, GateReadyCandidateProjection projection,
        IReadOnlyList<GateReadyCandidateProjection> selected,
        IReadOnlySet<string>? suppressedPairFingerprints, IReadOnlySet<string>? ineligibleGoalIds,
        IReadOnlySet<string>? trainImplicatedMemberKeys)
    {
        if (ineligibleGoalIds?.Contains(goalId.Value) == true)
            return ConductorMergeTrainSkipReason.IneligibleCriterionEvidence;
        if (trainImplicatedMemberKeys is { Count: > 0 } implicated &&
            (implicated.Contains(ConductorAcceptanceCohortAttributedMembers.Key(goalId, projection.CandidateRevision)) ||
             (projection.OwnChangeIdentity is { } identity &&
              implicated.Contains(ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(goalId, identity)))))
            return ConductorMergeTrainSkipReason.TrainImplicatedMember;
        if (projection.GoalId != goalId) return ConductorMergeTrainSkipReason.ProjectionGoalMismatch;
        if (projection.LandingPaths.Count == 0) return ConductorMergeTrainSkipReason.NoLandingPaths;
        if (projection.ResourceKeys.Count == 0) return ConductorMergeTrainSkipReason.NoResourceKeys;
        if (GoalAcceptanceVerifier.ClassifyDotnetShardDisposition(projection.LandingPaths) == DotnetShardDisposition.DocsTreeOnlyCandidate)
            return ConductorMergeTrainSkipReason.DocsTreeOnly;
        if (OwnerProtectedLandingPaths.Contains(projection.LandingPaths)) return ConductorMergeTrainSkipReason.OwnerProtectedPath;
        if (selected.Count > 0 && !projection.MainRevision.Equals(selected[0].MainRevision, StringComparison.Ordinal))
            return ConductorMergeTrainSkipReason.MainRevisionMismatch;
        foreach (var existing in selected)
        {
            if (Overlaps(existing, projection)) return ConductorMergeTrainSkipReason.OverlapsSelectedMember;
            if (suppressedPairFingerprints is { Count: > 0 } suppressed &&
                suppressed.Contains(GroupedPairFingerprint.Compute(existing, projection)))
                return ConductorMergeTrainSkipReason.SuppressedPair;
        }
        return null;
    }

    private static bool Overlaps(GateReadyCandidateProjection left, GateReadyCandidateProjection right) =>
        left.ResourceKeys.Intersect(right.ResourceKeys, StringComparer.OrdinalIgnoreCase).Any() ||
        left.LandingPaths.Any(leftPath => right.LandingPaths.Any(rightPath =>
            RepositoryPathOverlap.Overlaps(leftPath, rightPath)));
}
