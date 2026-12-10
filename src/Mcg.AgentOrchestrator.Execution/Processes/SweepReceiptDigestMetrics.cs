using System.Globalization;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class SweepReceiptDigestMetrics(TimeProvider clock)
{
    internal const string ScanDeadlineEventName = "SWEEP_SCAN_DEADLINE";

    // Dispatch refresh is synchronous. Keep the refresh scope on the calling thread.
    [ThreadStatic]
    private static SweepReceiptDigestMetrics? activeRefresh;

    internal static SweepReceiptDigestMetrics? ActiveRefresh => activeRefresh;

    internal sealed record DeadlineEvent(
        GoalId Goal, TaskId Task, string DispatchId, string Worktree, WorktreeScanDeadlineFailure Failure)
    {
        internal string Format() => string.Create(CultureInfo.InvariantCulture,
            $"{ScanDeadlineEventName} kind={WorktreeScanDeadlineFailure.Kind} goal={Goal.Value} task={Task.Value} dispatch={DispatchId} worktree={JsonSerializer.Serialize(Worktree)} entries={Failure.EntriesObserved} elapsed_ms={Failure.ElapsedMs}");
    }

    private readonly List<DeadlineEvent> deadlines = [];
    private TimeSpan elapsed;

    internal IReadOnlyList<DeadlineEvent> Deadlines => deadlines;
    internal int Attempts { get; private set; }
    internal long ElapsedMs => (long)elapsed.TotalMilliseconds;

    internal void CollectRefresh(Action refresh)
    {
        var previous = activeRefresh;
        activeRefresh = this;
        try { refresh(); }
        finally { activeRefresh = previous; }
    }

    internal long GetTimestamp() => clock.GetTimestamp();

    internal void RecordAttempt(long started)
    {
        Attempts++;
        elapsed += clock.GetElapsedTime(started);
    }

    internal static void ReportDeadline(SweepReceiptDigestMetrics? metrics, DeadlineEvent deadline)
    {
        if (metrics is null)
            Console.Error.WriteLine(deadline.Format());
        else
            metrics.deadlines.Add(deadline);
    }
}

// Track scan failures through one completion decision and share its candidate digest where authorized.
internal sealed class SweepReceiptDigestEvaluation : IDisposable
{
    private static readonly AsyncLocal<SweepReceiptDigestEvaluation?> Active = new();
    internal static readonly AsyncLocal<Action<string>?> ComputationObserved = new();

    internal sealed record Result(bool Succeeded, string Digest, string Reason, WorktreeTreeDigestFailure? Failure);

    private readonly SweepReceiptDigestEvaluation? previous;
    private readonly string root;
    private readonly SweepReceiptDigestMetrics? metrics;

    internal SweepReceiptDigestEvaluation(string root, SweepReceiptDigestMetrics? metrics)
    {
        this.root = root;
        this.metrics = metrics;
        previous = Active.Value;
        Active.Value = this;
    }

    internal static SweepReceiptDigestEvaluation? ForRoot(string root) =>
        Active.Value is { } evaluation && (string.Equals(evaluation.root, root, PathComparison) ||
            string.Equals(Normalize(evaluation.root), Normalize(root), PathComparison))
            ? evaluation : null;

    internal Result? CachedDigest { get; private set; }
    internal WorkerBuildReceiptVerdict? CachedReceipt { get; set; }
    internal WorktreeScanDeadlineFailure? Deadline { get; private set; }
    internal bool Attempted { get; private set; }
    internal bool ObservedTerminalOperation { get; private set; }
    internal bool PollingPendingOperation { get; set; }
    internal bool ReuseCandidateDigest { get; set; }

    internal void ObserveTerminalOperation()
    {
        // Receipt and digest evidence must both postdate the terminal observation.
        CachedReceipt = null;
        CachedDigest = null;
        Attempted = false;
        ObservedTerminalOperation = true;
        ReuseCandidateDigest = true;
    }

    internal long GetTimestamp() => metrics?.GetTimestamp() ?? 0;

    internal void Record(Result result, long started, bool useCachedDigest, bool isReceiptCandidate)
    {
        Deadline ??= result.Failure?.ScanDeadline;
        if (!isReceiptCandidate) return;
        Attempted = true;
        if (useCachedDigest && ReuseCandidateDigest) CachedDigest = result;
        metrics?.RecordAttempt(started);
    }

    public void Dispose() => Active.Value = previous;

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Normalize(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
}

internal sealed class CompletionBuildScanDeadlineException(WorktreeScanDeadlineFailure failure, string message)
    : InvalidOperationException(message)
{
    internal WorktreeScanDeadlineFailure Failure { get; } = failure;
}
