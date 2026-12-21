using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class TerminalGoalMetadataLessAttemptReclaim
{
    internal const string NoAttemptMetadataReason = "goal-directory-has-no-attempt-metadata";
    internal const string NonTerminalByteKey = "non-terminal-goal-directory-has-no-attempt-metadata";
    internal const string SummarizedReason = "metadata-less-gate-attempt-summarized";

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
                    Record(path, EvidenceRetentionAction.Preserved, SummarizedReason);
                continue;
            }

            var coverage = FinishedAttemptEvidenceSummary.TryEnsure(directory, attemptId, trxPaths, out var failure);
            if (coverage is null)
            {
                foreach (var path in group)
                    Record(path, EvidenceRetentionAction.Preserved, FinishedAttemptEvidenceSummary.FailureReason, failure);
                continue;
            }

            var summaryPath = Path.Combine(directory, attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix);
            var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { summaryPath };
            Record(summaryPath, EvidenceRetentionAction.Preserved, SummarizedReason);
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
                if (!stamp.Matches(directory, path))
                {
                    Record(path, EvidenceRetentionAction.Preserved, "finished-attempt-summary-source-changed");
                    continue;
                }

                var deletion = StorageRetentionMaintenance.TryDeleteExclusive(path);
                if (deletion.Success)
                    deleted++;
                Record(path, deletion.Success ? EvidenceRetentionAction.Deleted : EvidenceRetentionAction.DeferredLocked,
                    deletion.Success ? "trx-reduced-to-receipt" : "exclusive-delete-failed", deletion.ExceptionType,
                    stamp.Length, deletion.Success ? stamp.Length : 0);
            }

            foreach (var path in group)
            {
                if (!FinishedAttemptEvidenceSummary.IsTrx(path) && !published.Contains(path))
                    Record(path, EvidenceRetentionAction.Preserved, SummarizedReason);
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
