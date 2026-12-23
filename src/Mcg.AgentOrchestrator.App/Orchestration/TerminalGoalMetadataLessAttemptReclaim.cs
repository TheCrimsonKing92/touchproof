using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class TerminalGoalMetadataLessAttemptReclaim
{
    internal const string NoAttemptMetadataReason = "goal-directory-has-no-attempt-metadata";
    internal const string NonTerminalByteKey = "non-terminal-goal-directory-has-no-attempt-metadata";
    internal const string SummaryArtifactReason = "metadata-less-gate-attempt-summary-artifact";
    internal const string CoveredSiblingDeferredReason = "metadata-less-gate-attempt-covered-sibling-delete-deferred";
    internal const string UncoveredSiblingReason = "metadata-less-gate-attempt-uncovered-sibling";
    internal const string NoTrxGroupReason = "metadata-less-gate-attempt-no-trx";

    [GeneratedRegex("^[0-9a-f]{8}-gate-[0-9]{17}-[0-9a-f]{32}(?=$|[._-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GateAttemptPrefix();

    [GeneratedRegex("^[0-9a-f]{8}-[0-9]+-[0-9]{17}(?=$|[._-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrdinalAttemptPrefix();

    internal static bool IsEligible(StorageRetentionGoal goal, EvidenceArtifactFamily family, DateTimeOffset now,
        StorageRetentionReclaimOptions options) =>
        family == EvidenceArtifactFamily.AcceptanceGateAttempts &&
        TerminalGoalEvidenceAging.IsPastTerminalWindow(goal, [], now, options);

    // The caller holds the attempt writer lease and has checked for reparse points.
    internal static (int Deleted, int Receipts) Reclaim(string directory, string goalId, string sweepId,
        DateTimeOffset now, Action<EvidenceRetentionDecision> record)
    {
        var deleted = 0;
        var receipts = 0;
        var groups = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .GroupBy(path => ResolveAttemptId(directory, goalId, path), StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var attemptId = group.Key;
            if (attemptId is null)
            {
                foreach (var path in group)
                    Record(path, EvidenceRetentionAction.RetainedUndecidable, NoAttemptMetadataReason);
                continue;
            }

            var trxPaths = group.Where(FinishedAttemptEvidenceSummary.IsTrx).ToArray();
            if (trxPaths.Length == 0)
            {
                foreach (var path in group)
                    Record(path, EvidenceRetentionAction.Preserved, NoTrxGroupReason);
                continue;
            }

            var payload = group.Where(path => StorageRetentionMaintenance.IsMetadataLessAttemptPayload(attemptId, path));
            var coverage = FinishedAttemptEvidenceSummary.TryEnsure(directory, attemptId, payload, out var failure);
            if (coverage is null)
            {
                foreach (var path in group)
                    Record(path, EvidenceRetentionAction.Preserved, FinishedAttemptEvidenceSummary.FailureReason, failure);
                continue;
            }

            var summaryPath = Path.Combine(directory, attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix);
            var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { summaryPath };
            Record(summaryPath, EvidenceRetentionAction.Preserved, SummaryArtifactReason);
            foreach (var path in trxPaths)
            {
                if (!coverage.TryGetValue(path, out var stamp) || !stamp.Matches(directory, path))
                {
                    Record(path, EvidenceRetentionAction.Preserved, "finished-attempt-summary-source-changed");
                    continue;
                }

                // An existing identities receipt can describe an earlier version of this TRX.
                if (!StorageRetentionMaintenance.TryWriteTrxReceipt(path, sweepId, goalId, attemptId, now,
                        out _, refreshExisting: true))
                {
                    Record(path, EvidenceRetentionAction.Preserved, "trx-is-unreadable-or-has-no-test-identities");
                    continue;
                }

                var receiptPath = path + ".test-identities.json";
                published.Add(receiptPath);
                Record(receiptPath, EvidenceRetentionAction.ReceiptWritten, "trx-identities-preserved");
                receipts++;
                DeleteCoveredFile(path, stamp, "trx-reduced-to-receipt", "exclusive-delete-failed");
            }

            foreach (var path in group)
            {
                if (FinishedAttemptEvidenceSummary.IsTrx(path) || published.Contains(path))
                    continue;

                if (!coverage.TryGetValue(path, out var stamp))
                {
                    Record(path, EvidenceRetentionAction.Preserved, path.EndsWith(".trx.test-identities.json",
                        StringComparison.OrdinalIgnoreCase) ? "trx-identities-preserved" : UncoveredSiblingReason);
                    continue;
                }

                if (!stamp.Matches(directory, path))
                {
                    Record(path, EvidenceRetentionAction.Preserved, "finished-attempt-summary-source-changed");
                    continue;
                }

                DeleteCoveredFile(path, stamp, "metadata-less-gate-attempt-covered-sibling-reclaimed",
                    CoveredSiblingDeferredReason);
            }

            void DeleteCoveredFile(string path, FinishedAttemptEvidenceSummary.FileStamp stamp,
                string deletedReason, string deferredReason)
            {
                if (!stamp.Matches(directory, path))
                {
                    Record(path, EvidenceRetentionAction.Preserved, "finished-attempt-summary-source-changed");
                    return;
                }

                var deletion = StorageRetentionMaintenance.TryDeleteExclusive(path);
                if (deletion.Success)
                    deleted++;
                Record(path, deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    deletion.Success ? deletedReason : deferredReason, deletion.ExceptionType,
                    stamp.Length, deletion.Success ? stamp.Length : 0);
            }

            void Record(string path, EvidenceRetentionAction action, string reason, string? failureType = null,
                long attempted = 0, long reclaimed = 0) =>
                record(new EvidenceRetentionDecision(EvidenceArtifactFamily.AcceptanceGateAttempts, action, path,
                    goalId, EvidenceOwnerResolution.UniqueTerminal, reason, attemptId,
                    BytesAttempted: attempted, BytesReclaimed: reclaimed, FailureExceptionType: failureType,
                    OwnershipSource: attemptId is null ? EvidenceOwnershipSource.Unresolved : EvidenceOwnershipSource.InferredFromDirectory));
        }

        return (deleted, receipts);
    }

    private static string? ResolveAttemptId(string directory, string goalId, string path)
    {
        var goalPrefix = goalId[..Math.Min(8, goalId.Length)];
        var attemptId = goalId;
        foreach (var segment in Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar))
        {
            if (OrdinalAttemptPrefix().IsMatch(segment))
                return null;

            var gate = GateAttemptPrefix().Match(segment);
            if (!gate.Success)
                continue;
            if (!gate.Value.StartsWith(goalPrefix + "-gate-", StringComparison.OrdinalIgnoreCase))
                return null;
            if (attemptId == goalId)
                attemptId = gate.Value;
        }

        return attemptId;
    }
}
