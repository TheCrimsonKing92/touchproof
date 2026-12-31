using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Read paired typed receipts only; the workspace directory owns the repository's attempt history.
internal static class ReverseDependencyEvidenceCostHistory
{
    internal static ReverseDependencyEvidenceCostInputs Read(string? worktree, string? orchestratorDirectory,
        IReadOnlyList<string> selections, IReadOnlyList<string> changedFiles, string? projectHomeDirectory = null,
        Func<DateTimeOffset>? utcNow = null, SelectionSourceTexts? sourceTexts = null,
        ReverseDependencyEvidenceAttemptReceiptMemo? memo = null, string? candidateSha = null,
        ReverseDependencyEvidenceGateClassMemo? gateClassMemo = null)
    {
        var now = (utcNow ?? (() => DateTimeOffset.UtcNow))();
        if (string.IsNullOrWhiteSpace(worktree) || string.IsNullOrWhiteSpace(orchestratorDirectory))
            return ReverseDependencyEvidenceCostInputs.Unavailable("repository or orchestrator directory unavailable");
        try
        {
            var settings = ConductorTickStepLedger.MeasureWalkSubstep("cost-history-settings", () =>
                AcceptanceGateEngineSettings.Load(worktree, projectHomeDirectory).BalancedLanePool
                    ?? new AcceptanceBalancedLanePoolSettings());
            var (medians, failure) = ConductorTickStepLedger.MeasureWalkSubstep("cost-history-medians", () =>
            {
                var values = AcceptanceClassDurationHistoryStore.ReadMedians(worktree, settings.HistoryWindow, out var error);
                return (values, error);
            });
            if (failure is not null) return ReverseDependencyEvidenceCostInputs.Unavailable(failure);
            var classes = ConductorTickStepLedger.MeasureWalkSubstep("cost-history-gate-classes", () =>
                (gateClassMemo ?? ReverseDependencyEvidenceGateClassMemo.Shared).Read(
                    worktree, changedFiles, projectHomeDirectory, candidateSha, sourceTexts));
            // Preserve Compute's lazy short-circuit before materializing the history.
            if (ReverseDependencyEvidenceCostInputs.CreateSerialDurationEstimator(medians, settings.DefaultClassSecondsWhenNoHistory) is null)
                return ReverseDependencyEvidenceCostInputs.Unavailable("invalid duration input");
            var attempts = ConductorTickStepLedger.MeasureWalkSubstep("cost-history-attempts", () =>
                ReadAttempts(worktree, orchestratorDirectory, now, memo ?? ReverseDependencyEvidenceAttemptReceiptMemo.Shared));
            return ReverseDependencyEvidenceCostInputs.Compute(selections, classes, medians,
                settings.DefaultClassSecondsWhenNoHistory, attempts, now);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or
            ArgumentException or InvalidOperationException or InvalidDataException or NotSupportedException or System.Xml.XmlException)
        {
            return ReverseDependencyEvidenceCostInputs.Unavailable($"input read failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private static IReadOnlyList<ReverseDependencyEvidenceCostInputs.Attempt> ReadAttempts(
        string worktree, string orchestratorDirectory, DateTimeOffset now, ReverseDependencyEvidenceAttemptReceiptMemo memo)
    {
        var root = Path.Combine(orchestratorDirectory, "acceptance-gate-attempts");
        if (!Directory.Exists(root)) return [];
        var repository = AcceptancePartitionVerdictCache.ResolveHostStateRoot(worktree);
        var bound = now.AddDays(-14);
        return memo.ReadWindow(root, bound, metadata =>
        {
            if (metadata.Kind != "gate" || metadata.CompletedAt is not { } completed ||
                completed < bound || completed > now) return false;
            return metadata.ExecutionDirectory is not { } execution || Path.GetFullPath(repository).Equals(
                Path.GetFullPath(AcceptancePartitionVerdictCache.ResolveHostStateRoot(execution)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        });
    }
}
