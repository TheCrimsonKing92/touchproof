namespace Mcg.AgentOrchestrator.Core;

internal static class ProviderHoldRetainedCompaction
{
    internal static Goal Compact(Goal goal)
    {
        // Legacy receipts can already be a single inline diagnostic with no
        // separate transcript. Preserve scope identity for these small goals.
        if (goal.Tasks.All(task => task.VerificationHistory.All(IsInlineDiagnostic) &&
            (task.LastVerification is null || IsInlineDiagnostic(task.LastVerification))))
            return goal;

        var snapshot = goal.ToSnapshot();
        var changed = false;
        var tasks = snapshot.Tasks.Select((task, index) =>
        {
            var source = goal.Tasks[index];
            return task with
            {
                VerificationHistory = task.VerificationHistory?.Select((row, i) =>
                    CompactRow(row, source.VerificationHistory[i])).ToArray(),
                LastVerification = task.LastVerification is { } last && source.LastVerification is { } current
                    ? CompactRow(last, current) : task.LastVerification
            };
        }).ToArray();
        if (!changed) return goal;

        var copy = Goal.FromSnapshot(snapshot with { Tasks = tasks });
        // Restoration can merge rounds or lose transient worker evidence even on
        // rows that kept their text. Accept the copy only after checking both views.
        for (var i = 0; i < goal.Tasks.Count; i++)
        {
            var source = goal.Tasks[i];
            var restored = copy.Tasks[i];
            if (source.VerificationHistory.Count != restored.VerificationHistory.Count ||
                !PreservesEvidence(source.LastVerification, restored.LastVerification))
                return goal;

            for (var j = 0; j < source.VerificationHistory.Count; j++)
            {
                if (!PreservesEvidence(source.VerificationHistory[j], restored.VerificationHistory[j]))
                    return goal;
            }
        }
        return copy;

        TaskVerificationSnapshot CompactRow(TaskVerificationSnapshot row, TaskVerificationRecord original)
        {
            var evidence = ProviderHoldEvidence.Read(original);
            var available = ProviderLimitSignals.HasAvailabilityEvidence(original);
            var line = evidence.Line;
            var stderr = original.AuthoritativeStandardError ?? original.StandardError;
            var inError = line.Length > 0 && stderr.Contains(line, StringComparison.Ordinal);
            return TryChannel(inError) ?? (line.Length > 0 ? TryChannel(!inError) : null) ?? row;

            TaskVerificationSnapshot? TryChannel(bool error)
            {
                var output = error ? "" : line;
                var diagnostic = error ? line : "";
                var candidate = row with
                {
                    StandardOutput = output,
                    StandardError = diagnostic,
                    AuthoritativeStandardOutput = row.AuthoritativeStandardOutput is null ? null : output,
                    AuthoritativeStandardError = row.AuthoritativeStandardError is null ? null : diagnostic
                };
                // Trust depends on the stream. Dropping a worker blocker can also expose
                // a previously suppressed kind-only refusal, even when the line is empty.
                if (candidate == row) return row;
                var restored = TaskSpec.RestoreVerification(candidate);
                if (ProviderHoldEvidence.Read(restored) != evidence ||
                    ProviderLimitSignals.HasAvailabilityEvidence(restored) != available)
                    return null;

                changed = true;
                return candidate;
            }
        }
    }

    private static bool PreservesEvidence(TaskVerificationRecord? original, TaskVerificationRecord? restored)
    {
        if (original is null || restored is null) return original == restored;
        return original.HasCommittedChanges == restored.HasCommittedChanges &&
            ProviderHoldEvidence.Read(original) == ProviderHoldEvidence.Read(restored) &&
            ProviderLimitSignals.HasAvailabilityEvidence(original) == ProviderLimitSignals.HasAvailabilityEvidence(restored);
    }

    private static bool IsInlineDiagnostic(TaskVerificationRecord row) =>
        row.EvidenceSource == VerificationEvidenceSource.Unspecified &&
        row.FullStandardOutput is null && row.FullStandardError is null &&
        row.StandardOutput.Length == 0 && row.StandardError.Length <= 256 &&
        !row.StandardError.Contains('\n') && !row.StandardError.Contains('\r') &&
        string.IsNullOrEmpty(row.AuthoritativeStandardOutput) &&
        (row.AuthoritativeStandardError is null || row.AuthoritativeStandardError == row.StandardError);
}
