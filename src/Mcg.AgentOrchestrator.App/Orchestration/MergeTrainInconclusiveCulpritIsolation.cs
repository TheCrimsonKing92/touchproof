using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainInconclusiveCulpritIsolation
{
    internal sealed record Evidence(
        MergeTrainMemberBinding Member,
        IReadOnlyList<string> FailedTrainIds,
        IReadOnlyList<string> FailingIdentities);

    internal static void RecordInconclusive(OrchestratorWorkspace workspace, MergeTrainAcceptanceStore store,
        string attemptId, MergeTrainReceipt receipt, string? sweepReason)
    {
        var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        ConductorGateProgressLog.TryAppend(writer, receipt.Identity.Members[0].GoalId.Value,
            MergeTrainClassReachAttribution.FormatInconclusive(attemptId, receipt, sweepReason), "gate-progress");

        Evidence? evidence;
        string identity;
        string key;
        string? passingTrainId;
        try
        {
            var rechecks = new MergeTrainMemberRecheckOutcomeCache(
                Path.Combine(workspace.OrchestratorDirectory, "merge-train-acceptance.db"));
            evidence = Find(receipt, store.ReadReceiptsForGoal, prior => WasRecordedInconclusive(prior, store, rechecks));
            if (evidence?.Member.OwnChangeIdentity is not { } ownChangeIdentity) return;
            identity = ownChangeIdentity;
            key = ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(evidence.Member.GoalId, identity);
            if (store.ReadTrainImplicatedCandidateKeys().Contains(key)) return;
            passingTrainId = FindPassingTrain(store.ReadReceiptsSince(DateTimeOffset.MinValue), evidence.Member.GoalId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or SqliteException)
        {
            return; // The ordinary fallback still applies when receipt evidence cannot be read.
        }

        // Confirm the audit event before setting the key that prevents replay. Its stable ID
        // lets a replay finish the implication if the process stops between these writes.
        if (writer.AppendRequired("train-attribution", evidence.Member.GoalId.Value,
                FormatEvent(evidence, receipt.Identity.Value, passingTrainId), eventId: $"train-inconclusive-isolated:{key}"))
        {
            store.RecordTrainImplicatedOwnChange(evidence.Member.GoalId, identity, evidence.Member.CandidateRevision,
                receipt.Identity.Value, receipt.Identity.ObservedMainRevision);
        }
    }

    internal static Evidence? Find(
        MergeTrainReceipt current,
        Func<GoalId, IReadOnlyList<MergeTrainReceipt>> readHistory,
        Func<MergeTrainReceipt, bool> wasInconclusive)
    {
        if (current.Outcome != MergeTrainGateOutcome.Failed || current.Recheck is not null ||
            !MergeTrainFocusedRecheckDecision.TryReadFailingIdentities(current, out var failing) ||
            failing.Count == 0)
            return null;

        var members = current.Identity.Members.Where(member => member.OwnChangeIdentity is not null).ToArray();
        // The shared reader returns distinct identities in ordinal order.
        var matching = members.SelectMany(member => readHistory(member.GoalId)
                .Where(receipt => ContainsBinding(receipt, member)))
            .Where(receipt => receipt.Identity.Value != current.Identity.Value &&
                receipt.Outcome == MergeTrainGateOutcome.Failed && receipt.Recheck is null)
            .DistinctBy(receipt => receipt.Identity.Value, StringComparer.Ordinal)
            .Where(receipt => wasInconclusive(receipt) &&
                MergeTrainFocusedRecheckDecision.TryReadFailingIdentities(receipt, out var priorFailing) &&
                failing.SequenceEqual(priorFailing, StringComparer.Ordinal))
            .OrderBy(receipt => receipt.Identity.Value, StringComparer.Ordinal)
            .ToArray();

        Evidence? result = null;
        foreach (var member in members)
        {
            var supporting = matching.Where(receipt => ContainsBinding(receipt, member))
                .Select(receipt => receipt.Identity.Value).ToArray();
            if (supporting.Length == 0) continue;
            if (result is not null) return null;
            result = new(member, [current.Identity.Value, .. supporting], failing);
        }
        return result;
    }

    private static bool WasRecordedInconclusive(
        MergeTrainReceipt receipt, MergeTrainAcceptanceStore store, MergeTrainMemberRecheckOutcomeCache rechecks)
    {
        // Bisection can finish before the train reaches its final attribution decision.
        // The persisted member sweep supplies positive evidence that attribution fell back.
        if (rechecks.Read(receipt) is not { FallbackReason: not (null or "skipped") } ||
            store.ReadBisectionOutcome(receipt.ReceiptId, receipt.Identity.Value) is not { } saved ||
            JsonSerializer.Deserialize<MergeTrainPrefixBisection.Result>(saved) is not
                { Member: null, Outcome: "prefix-bisection unavailable" })
            return false;

        return receipt.GateAttemptId is not { } attemptId ||
            !store.ReadAttemptEjections(attemptId).Any(ejection =>
                ejection.Reason is MergeTrainEjectionReason.RedAttributedMember or MergeTrainEjectionReason.RedNewestMember);
    }

    private static string? FindPassingTrain(IEnumerable<MergeTrainReceipt> receipts, GoalId isolatedGoalId) =>
        receipts.Where(receipt => receipt.Outcome == MergeTrainGateOutcome.Passed &&
                receipt.Identity.Members.All(member => member.GoalId != isolatedGoalId))
            .OrderByDescending(receipt => receipt.CompletedAt)
            .ThenBy(receipt => receipt.Identity.Value, StringComparer.Ordinal)
            .FirstOrDefault()?.Identity.Value;

    private static string FormatEvent(Evidence evidence, string trainId, string? passingTrainId) =>
        $"TRAIN_INCONCLUSIVE_ISOLATED train={trainId} member={evidence.Member.GoalId.Value} " +
        $"candidate_revision={evidence.Member.CandidateRevision} failed_trains={string.Join(',', evidence.FailedTrainIds)} " +
        $"failing_tests={string.Join(',', evidence.FailingIdentities)}" +
        (passingTrainId is null ? string.Empty : $" passing_train={passingTrainId}");

    private static bool ContainsBinding(MergeTrainReceipt receipt, MergeTrainMemberBinding member) =>
        receipt.Identity.Members.Any(binding => binding.GoalId == member.GoalId &&
            binding.OwnChangeIdentity is { } identity && identity == member.OwnChangeIdentity);
}
