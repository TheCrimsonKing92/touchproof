using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class WorkerBuildReceiptObservation(BuildReceiptLedger ledger)
{
    private long _cpu;
    private bool _unavailable;
    private readonly HashSet<OwnedProcessGroup> _read = [];

    internal void Capture(OwnedProcessGroup group)
    {
        if (!_read.Add(group)) return;
        try
        {
            if (group.TryReadAccounting(out var accounting)) _cpu += accounting.CpuMilliseconds;
            else _unavailable = true;
        }
        catch (Exception) { _unavailable = true; }
    }

    internal void Record(WorkerBuildInvocation invocation, string publication, TreeBuildOutputRestore? restore = null,
        long? treeOutputStoreMaxBytes = null, WorkerBuildBudgetSizing.Result? budget = null)
    {
        var restored = invocation.Outcome == WorkerBuildOutcome.Success && invocation.TryGetRestoredEntry() is not null;
        var startPhase = restored ? WorkerBuildPhase.BuildSlotAcquired : WorkerBuildPhase.CompilerStarted;
        var start = invocation.Observations.FirstOrDefault(row => row.Phase == startPhase);
        var end = invocation.Observations.LastOrDefault(row => row.Phase == WorkerBuildPhase.Completed);
        if (start is null || end is null) return;
        var miss = restore?.ReceiptReason;
        var cache = restored ? "hit" : miss is null ? "none" : "miss";
        var reason = miss is null ? publication : $"{publication} restore={miss}";
        var cpuUnavailable = !restored && (_unavailable || _read.Count == 0);
        var receipt = new BuildReceipt(end.At, invocation.GoalId, "worker-check", invocation.TreeDigest,
            invocation.Projects.ToArray(), Math.Max(0, (end.At - start.At).TotalMilliseconds),
            cpuUnavailable ? null : restored ? 0 : _cpu,
            cpuUnavailable ? "accounting-unavailable" : null, cache, RefusalReason: reason,
            TreeOutputStoreMaxBytes: treeOutputStoreMaxBytes);
        ledger.Record(invocation.WorktreeRoot, budget is null ? receipt : receipt with
        {
            Budget = new(budget.Budget.TotalMilliseconds, budget.Derivation)
        });
    }
}

internal static class WorkerBuildOutputPublication
{
    internal const string Published = "published";
    internal const string DeferredToConsumer = "deferred-to-consumer";
    internal const string SkippedCompilerFailed = "skipped-compiler-failed";
    internal const string SkippedCandidateChanged = "skipped-candidate-changed";
    internal const string SkippedIdentityIncomplete = "skipped-identity-incomplete";
    internal const string SkippedAlreadyStored = "skipped-already-stored";
    internal const string SkippedNoMatchingAcceptanceCheck = "skipped-no-matching-acceptance-check";
    internal const string SkippedAcceptanceTargetDiffers = "skipped-acceptance-target-differs";
    internal const string PublishFailed = "publish-failed";
}
