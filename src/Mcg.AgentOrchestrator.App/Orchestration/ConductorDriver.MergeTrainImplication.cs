using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed partial class ConductorDriver
{
    internal MergeTrainAcceptanceStore? MergeTrainReceiptStore => _mergeTrainAcceptanceStore;

    internal IReadOnlySet<string> ReadTrainImplicatedMemberKeys() =>
        _mergeTrainAcceptanceStore?.ReadTrainImplicatedCandidateKeys(
            ExecutionDirectory is { } directory &&
            GitRevisionReader.Shared.TryResolve(directory, $"refs/heads/{_integrationBranch}", out var main)
                ? main : null) ?? new HashSet<string>(StringComparer.Ordinal);

    internal IReadOnlySet<string> ReadSuppressedGroupedPairs() =>
        ReadSuppressedCohortPairs().Concat(_mergeTrainAcceptanceStore?.ReadSuppressedPairs() ?? Enumerable.Empty<string>())
            .ToHashSet(StringComparer.Ordinal);

    private void RecordTrainImplicatedMember(
        MergeTrainMemberBinding dropped, MergeTrainReceipt redReceipt, IReadOnlyList<string> subjects, string attributionSource)
    {
        if (!MergeTrainRedAttribution.IsGenuineTrainRed(redReceipt, subjects.Count == 0 ? null : dropped)) return;
        _mergeTrainAcceptanceStore!.RecordTrainImplicatedCandidate(
            dropped.GoalId, dropped.CandidateRevision, redReceipt.Identity.Value,
            redReceipt.Identity.ObservedMainRevision);
        if (subjects.Count == 0 || _cohortWorkspace is null) return;
        try
        {
            var writer = new ConductEventLogWriter(_cohortWorkspace.ConductEventsLogPath);
            TryAppendGateProgressEvent(writer, dropped.GoalId.Value,
                $"TRAIN_IMPLICATED train={redReceipt.Identity.Value} member={dropped.GoalId.Value} " +
                $"candidate_revision={dropped.CandidateRevision} subjects={string.Join(',', subjects)} attribution={attributionSource}" +
                (attributionSource == "impact" ? $" failing_test_classes={string.Join(',', subjects)}" : string.Empty),
                eventKind: "train-attribution");
        }
        catch (Exception) { /* Event-log setup is observational. */ }
    }

    private void RecordTrainRedPair(
        ConductorMergeTrainSelection selection,
        IReadOnlyList<MergeTrainMemberBinding> members,
        MergeTrainReceipt receipt,
        MergeTrainMemberBinding? attributed)
    {
        if (members.Count != 2 || !MergeTrainRedAttribution.IsGenuineTrainRed(receipt, attributed)) return;
        var first = selection.Members.Single(member => member.GoalId == members[0].GoalId);
        var second = selection.Members.Single(member => member.GoalId == members[1].GoalId);
        // The existing fingerprint is ordered. Persist both orientations so a reordered
        // Ready batch cannot re-admit the same revisions at the same main revision.
        _mergeTrainAcceptanceStore!.SuppressPair(
            ConductorAcceptanceCohortSelector.PairFingerprint(first, second), receipt.Identity.Value);
        _mergeTrainAcceptanceStore.SuppressPair(
            ConductorAcceptanceCohortSelector.PairFingerprint(second, first), receipt.Identity.Value);
    }
}
