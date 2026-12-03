using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainInconclusiveReachImplication
{
    internal sealed record Evidence(MergeTrainMemberBinding Member, string OwnChangeIdentity,
        IReadOnlyList<string> FailingIdentities, IReadOnlyList<string> FailingClasses, IReadOnlyList<string> Reach);

    internal static IReadOnlyList<Evidence> Find(MergeTrainReceipt receipt, string workspacePath,
        IReadOnlyList<MergeTrainMemberBinding> members)
    {
        if (receipt.Outcome != MergeTrainGateOutcome.Failed || receipt.Recheck is not null ||
            receipt.FailedChecks.Contains(SourceSizeRatchetPreflight.CheckName, StringComparer.Ordinal) ||
            !MergeTrainFocusedRecheckDecision.TryReadFailingIdentities(receipt, out var failing) || failing.Count == 0)
            return [];

        // Class coverage must account for every identity reported in the audit event.
        var classes = failing.Select(AcceptanceTestSourceResolver.ExtractClassName)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (classes.Any(string.IsNullOrWhiteSpace)) return [];
        var context = MergeTrainClassReachAttribution.TryReadFailingClassContext(workspacePath, classes.OfType<string>().ToArray());
        if (context is null) return [];

        var qualifying = new List<Evidence>();
        foreach (var member in members.OrderBy(member => member.GoalId.Value, StringComparer.Ordinal))
        {
            if (member.OwnChangeIdentity is not { } identity) continue;
            IReadOnlyList<string>? reach;
            try { reach = MergeTrainClassReachAttribution.EvaluateMember(context, member); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }
            if (reach is { Count: > 0 }) qualifying.Add(new(member, identity, failing, context.Classes, reach));
        }
        return qualifying;
    }

    internal static void Record(OrchestratorWorkspace workspace, MergeTrainAcceptanceStore store, string attemptId,
        MergeTrainReceipt receipt, string workspacePath, IReadOnlyList<MergeTrainMemberBinding> members, string? sweepReason)
    {
        MergeTrainInconclusiveCulpritIsolation.RecordInconclusive(workspace, store, attemptId, receipt, sweepReason);

        IReadOnlyList<Evidence> evidence;
        IReadOnlySet<string> implicated;
        try
        {
            evidence = Find(receipt, workspacePath, members);
            if (evidence.Count == 0) return;
            implicated = store.ReadTrainImplicatedCandidateKeys();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SqliteException)
        {
            return; // The ordinary fallback still applies when evidence cannot be read.
        }

        var writer = new ConductEventLogWriter(workspace.ConductEventsLogPath);
        var train = receipt.Identity.Value;
        foreach (var item in evidence)
        {
            var member = item.Member;
            var key = ConductorAcceptanceCohortAttributedMembers.OwnChangeKey(member.GoalId, item.OwnChangeIdentity);
            if (implicated.Contains(key)) continue;
            // Required append also succeeds when replay finds the event already recorded.
            if (!writer.AppendRequired("train-attribution", member.GoalId.Value, FormatEvent(train, item),
                    eventId: $"train-inconclusive-reach:{train}:{key}")) continue;

            try
            {
                store.RecordTrainImplicatedOwnChange(member.GoalId, item.OwnChangeIdentity, member.CandidateRevision,
                    train, receipt.Identity.ObservedMainRevision);
            }
            catch (SqliteException)
            {
                // The audit event survives a failed store write and replay can finish it.
            }
        }
    }

    private static string FormatEvent(string train, Evidence item) =>
        $"TRAIN_INCONCLUSIVE_REACH_IMPLICATED train={train} member={item.Member.GoalId.Value} " +
        $"candidate_revision={item.Member.CandidateRevision} own_change={item.OwnChangeIdentity} " +
        $"failing_tests={string.Join(',', item.FailingIdentities)} failing_classes={string.Join(',', item.FailingClasses)} " +
        $"reach={string.Join(',', item.Reach)}";
}
