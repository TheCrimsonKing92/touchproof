using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainFailedCheckSignatureIsolation
{
    internal sealed record Evidence(
        MergeTrainMemberBinding Member, IReadOnlyList<string> FailedTrainIds, IReadOnlyList<string> FailedChecks);

    internal static void Record(OrchestratorWorkspace workspace, MergeTrainAcceptanceStore store, MergeTrainReceipt receipt)
    {
        Evidence? evidence;
        string key;
        string identity;
        try
        {
            evidence = Find(receipt, store.ReadReceiptsForGoal, prior => WasAttributed(prior, store));
            if (evidence?.Member.OwnChangeIdentity is not { } ownChangeIdentity) return;
            identity = ownChangeIdentity;
            key = ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(evidence.Member.GoalId, identity);
            if (store.ReadTrainImplicatedCandidateKeys().Contains(key)) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or SqliteException)
        {
            return; // The ordinary fallback still applies when receipt evidence cannot be read.
        }

        var member = evidence.Member;
        var train = receipt.Identity.Value;
        var detail = $"TRAIN_NONTEST_SIGNATURE_ISOLATED train={train} member={member.GoalId.Value} " +
            $"candidate_revision={member.CandidateRevision} failed_trains={string.Join(',', evidence.FailedTrainIds)} " +
            $"failed_checks={string.Join(',', evidence.FailedChecks)}";
        var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        // A replay after the audit append can finish the store write with the same event id.
        if (writer.AppendRequired("train-attribution", member.GoalId.Value, detail,
                eventId: $"train-nontest-signature-isolated:{key}"))
        {
            store.RecordTrainImplicatedOwnChange(member.GoalId, identity, member.CandidateRevision,
                train, receipt.Identity.ObservedMainRevision);
        }
    }

    internal static Evidence? Find(MergeTrainReceipt current, Func<GoalId, IReadOnlyList<MergeTrainReceipt>> readHistory,
        Func<MergeTrainReceipt, bool> wasAttributed)
    {
        if (!TryReadSignature(current, out var signature)) return null;

        var members = current.Identity.Members.Where(member => member.OwnChangeIdentity is not null).ToArray();
        var matching = members.SelectMany(member => readHistory(member.GoalId).Where(prior => ContainsBinding(prior, member)))
            .Where(prior => prior.Identity.Value != current.Identity.Value && prior.CompletedAt < current.CompletedAt)
            .DistinctBy(prior => prior.Identity.Value, StringComparer.Ordinal)
            .Where(prior => TryReadSignature(prior, out var priorSignature) &&
                signature.SequenceEqual(priorSignature, StringComparer.Ordinal) && !wasAttributed(prior))
            .OrderBy(prior => prior.Identity.Value, StringComparer.Ordinal)
            .ToArray();

        Evidence? result = null;
        foreach (var member in members)
        {
            var supporting = matching.Where(prior => ContainsBinding(prior, member)).Select(prior => prior.Identity.Value).ToArray();
            if (supporting.Length == 0) continue;
            if (result is not null) return null;
            result = new(member, [current.Identity.Value, .. supporting], signature);
        }
        return result;
    }

    private static bool TryReadSignature(MergeTrainReceipt receipt, out IReadOnlyList<string> signature)
    {
        signature = [];
        if (receipt.Outcome != MergeTrainGateOutcome.Failed || receipt.Recheck is not null ||
            receipt.FailedChecks is not { Count: > 0 } checks || checks.Any(string.IsNullOrWhiteSpace) ||
            checks.Contains(SourceSizeRatchetPreflight.CheckName, StringComparer.Ordinal) ||
            receipt.FailedCheckEvidence is not { } evidence ||
            evidence.Any(check => check is not { ExplainedByFatalTrx: false, FatalTestIdentities.Count: 0 }) ||
            !evidence.Select(check => check.CheckName).SequenceEqual(checks, StringComparer.Ordinal))
            return false;

        signature = checks.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return true;
    }

    private static bool ContainsBinding(MergeTrainReceipt receipt, MergeTrainMemberBinding member) =>
        receipt.Identity.Members.Any(binding => binding.GoalId == member.GoalId &&
            binding.OwnChangeIdentity is { } identity && identity == member.OwnChangeIdentity);

    private static bool WasAttributed(MergeTrainReceipt receipt, MergeTrainAcceptanceStore store) =>
        receipt.GateAttemptId is { } attemptId && store.ReadAttemptEjections(attemptId).Any(ejection =>
            ejection.Reason is MergeTrainEjectionReason.RedAttributedMember or MergeTrainEjectionReason.RedNewestMember);
}
