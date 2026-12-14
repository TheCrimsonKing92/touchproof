using Check = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

// Local admission protects checks that configured remote executors cannot serve.
// Capacity and outcome recording belong to the coordinator, not this ordering policy.
internal static class LocalAdmissionOrder
{
    internal static bool IsLocalBound(Check check, IReadOnlyList<string>? remoteEligibleKeys) =>
        remoteEligibleKeys is not null && (check.RequiresBuildSystemChange ||
            RemoteLaneResourceEligibility.ExclusionReason(check.ExclusiveResourceKeys,
                check.RequiresBuildSystemChange, remoteEligibleKeys) is not null);

    internal static IEnumerable<(Check Check, int Index)> Order(
        IReadOnlyList<Check> checks, IReadOnlyList<string>? remoteEligibleKeys,
        IReadOnlyCollection<string>? priorFailureLanes = null)
    {
        var ordered = checks.Select((check, index) => (Check: check, Index: index))
            .OrderByDescending(shard => IsLocalBound(shard.Check, remoteEligibleKeys))
            .ThenByDescending(shard => AcceptanceLaneDurationStore.ResolveSortSeconds(shard.Check))
            .ThenBy(shard => shard.Index);
        if (priorFailureLanes is not { Count: > 0 })
            return ordered;

        var admission = ordered.ToList();
        var match = admission.FindIndex(shard => priorFailureLanes.Contains(shard.Check.Name, StringComparer.Ordinal));
        if (match <= 0)
            return admission;

        var promoted = admission[match];
        var localBound = IsLocalBound(promoted.Check, remoteEligibleKeys);
        var groupStart = admission.FindIndex(shard => IsLocalBound(shard.Check, remoteEligibleKeys) == localBound);
        admission.RemoveAt(match);
        admission.Insert(groupStart, promoted);
        return admission;
    }
}
