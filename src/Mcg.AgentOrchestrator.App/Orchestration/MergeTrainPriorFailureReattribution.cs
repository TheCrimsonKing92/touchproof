using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainPriorFailureReattribution
{
    internal sealed record Run(IReadOnlySet<GoalId> Members, IReadOnlySet<string> Classes);

    internal static GoalId? Decide(IReadOnlySet<string> currentClasses, GoalId? attributed,
        IReadOnlyCollection<GoalId> members, IEnumerable<Run> earlierRuns)
    {
        if (attributed is null) return null;
        HashSet<GoalId>? common = null;
        foreach (var run in earlierRuns)
        {
            if (!currentClasses.Overlaps(run.Classes)) continue;
            // Even after an empty intersection, a later run can preserve attribution.
            if (run.Members.Contains(attributed)) return attributed;
            common ??= members.ToHashSet();
            common.IntersectWith(run.Members);
        }
        if (common is null) return attributed;
        return common.Count == 1 ? common.Single() : null;
    }

    internal static MergeTrainMemberBinding? Apply(MergeTrainReceipt receipt, MergeTrainMemberBinding? attributed,
        IReadOnlyList<MergeTrainMemberBinding> members, Func<DateTimeOffset, IReadOnlyList<MergeTrainReceipt>> readReceiptsSince,
        Func<GoalId, AcceptanceFailureSummary?> latestFailure, ref IReadOnlyList<string> subjects, ref string source)
    {
        if (attributed is null || receipt.Outcome != MergeTrainGateOutcome.Failed ||
            receipt.FailedChecks.Contains(SourceSizeRatchetPreflight.CheckName, StringComparer.Ordinal)) return attributed;

        var failures = MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths);
        if (failures.Any(MergeTrainRedAttribution.IsMessageSubjectGuard)) return attributed;
        var classes = Classes(failures, MergeTrainRedAttribution.ReadConfirmedIdentities(receipt));
        if (classes.Count == 0) return attributed;

        var ids = members.Select(member => member.GoalId).ToArray();
        var history = EarlierRuns(receipt, ids, readReceiptsSince(DateTimeOffset.MinValue), latestFailure);
        var decision = Decide(classes, attributed.GoalId, ids, history);
        if (decision == attributed.GoalId) return attributed;
        if (decision is null) return null;

        source = "prior-failure";
        subjects = classes.Order(StringComparer.Ordinal).ToArray();
        return members.Single(member => member.GoalId == decision);
    }

    private static IEnumerable<Run> EarlierRuns(MergeTrainReceipt current, GoalId[] members,
        IReadOnlyList<MergeTrainReceipt> receipts, Func<GoalId, AcceptanceFailureSummary?> latestFailure)
    {
        foreach (var receipt in receipts)
        {
            if (receipt.Outcome != MergeTrainGateOutcome.Failed || receipt.CompletedAt >= current.CompletedAt ||
                receipt.ReceiptId == current.ReceiptId) continue;
            var failures = MergeTrainRedAttribution.ReadFatalFailures(receipt.GateTestResultPaths);
            if (failures.Count == 0) continue;
            yield return new(receipt.Identity.Members.Select(member => member.GoalId).ToHashSet(),
                Classes(failures, MergeTrainRedAttribution.ReadConfirmedIdentities(receipt)));
        }

        foreach (var id in members)
        {
            var failure = latestFailure(id);
            if (failure?.SoloFailureReceipt is not { CaptureError: null } solo) continue;
            var bytes = File.ReadAllBytes(solo.Evidence.Path);
            if (SoloAcceptanceFailureEvidenceWriter.Digest(bytes) != solo.Evidence.Sha256)
                throw new InvalidDataException($"Solo failure evidence digest mismatch for {id}.");
            var proof = JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(bytes);
            if (proof?.Checks is null || solo.GoalId != id.Value || proof.Identity != (solo with
                { Evidence = solo.Evidence with { Sha256 = "" } }))
                throw new InvalidDataException($"Invalid solo failure evidence for {id}.");

            var classes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var check in proof.Checks)
            {
                if (!failure.FailedChecks.Contains(check.Check.Name, StringComparer.Ordinal)) continue;
                var paths = check.Artifacts.Select(artifact => artifact.Path).ToArray();
                var confirmed = check.Check.FailingTestIdentities?.ToHashSet(StringComparer.Ordinal);
                classes.UnionWith(Classes(MergeTrainRedAttribution.ReadFatalFailures(paths), confirmed));
            }
            yield return new(new HashSet<GoalId> { id }, classes);
        }
    }

    private static HashSet<string> Classes(IReadOnlyList<AcceptanceTrxFailure> failures, IReadOnlySet<string>? confirmed) =>
        failures.Select(failure => failure.TestName).OfType<string>()
            .Where(name => confirmed is null || confirmed.Contains(AcceptanceTrxTestIdentityResolver.NormalizeSelector(name)))
            .Select(AcceptanceTestSourceResolver.ExtractClassName).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
}
