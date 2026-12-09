using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class ProtectedAttemptEvidenceKeepSet
{
    internal static bool Contains(string attemptId, string fileName)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return
            // ImpactReplayAttemptSource.cs reads attempt metadata.
            fileName.Equals(attemptId + ".attempt.json", comparison) ||
            // ImpactReplayAttemptSource.cs reads the corresponding result.
            fileName.Equals(attemptId + ".result.json", comparison) ||
            // CostGoalOutcomeGateLedgerReader.cs checks the lane selection plan.
            fileName.Equals(attemptId + AcceptanceGateLanePlan.ArtifactSuffix, comparison) ||
            // GoalTerminalReconciliationEvidenceResolver.cs reads the raw exit sidecar.
            fileName.Equals(attemptId + ".exit.txt", comparison) ||
            // GateFailureClassificationReader.cs reads gate heartbeats for missing-result diagnostics.
            HasAttemptSuffix(attemptId, fileName, ".gate-heartbeat.json", minimumQualifierLength: 0) ||
            // CliGateStatsCpuCommand.cs reads the per-lane launch-lock summary.
            HasAttemptSuffix(attemptId, fileName, ".launch-lock-summary.txt", minimumQualifierLength: 2) ||
            // StorageRetentionMaintenance.cs reads the receipt alongside the original TRX.
            fileName.EndsWith(".trx.test-identities.json", comparison) ||
            // The summary preserves TRX evidence and lane selection after the originals age out.
            fileName.Equals(attemptId + FinishedAttemptEvidenceSummary.ArtifactSuffix, comparison);
    }

    private static bool HasAttemptSuffix(
        string attemptId, string fileName, string suffix, int minimumQualifierLength) =>
        fileName.Length >= attemptId.Length + minimumQualifierLength + suffix.Length &&
        fileName.StartsWith(attemptId + ".", StringComparison.OrdinalIgnoreCase) &&
        fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
}
