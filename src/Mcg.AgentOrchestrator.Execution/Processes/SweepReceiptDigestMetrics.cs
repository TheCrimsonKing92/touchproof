using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class SweepReceiptDigestMetrics
{
    internal sealed record DeadlineEvent(
        GoalId Goal, TaskId Task, string DispatchId, string Worktree, WorktreeScanDeadlineFailure Failure);

    private readonly List<DeadlineEvent> deadlines = [];
    private TimeSpan elapsed;

    internal IReadOnlyList<DeadlineEvent> Deadlines => deadlines;
    internal int Attempts { get; private set; }
    internal long ElapsedMs => (long)elapsed.TotalMilliseconds;

    internal void RecordAttempt(long started)
    {
        Attempts++;
        elapsed += Stopwatch.GetElapsedTime(started);
    }

    internal void RecordDeadline(DeadlineEvent deadline) => deadlines.Add(deadline);
}

// A single completion decision shares its candidate identity across receipt and operation checks.
internal sealed class SweepReceiptDigestEvaluation : IDisposable
{
    private static readonly AsyncLocal<SweepReceiptDigestEvaluation?> Active = new();
    internal static readonly AsyncLocal<Action<string>?> ComputationObserved = new();

    internal sealed record Result(bool Succeeded, string Digest, string Reason, WorktreeTreeDigestFailure? Failure);

    private readonly SweepReceiptDigestEvaluation? previous;
    private readonly string root;
    private readonly SweepReceiptDigestMetrics metrics;

    internal SweepReceiptDigestEvaluation(string root, SweepReceiptDigestMetrics metrics)
    {
        this.root = Normalize(root);
        this.metrics = metrics;
        previous = Active.Value;
        Active.Value = this;
    }

    internal static SweepReceiptDigestEvaluation? ForRoot(string root) =>
        Active.Value is { } evaluation && string.Equals(evaluation.root, Normalize(root),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? evaluation : null;

    internal Result? Digest { get; private set; }
    internal WorktreeScanDeadlineFailure? Deadline => Digest?.Failure?.ScanDeadline;
    internal bool PollingPendingOperation { get; set; }

    internal void Record(Result result, long started)
    {
        Digest = result;
        metrics.RecordAttempt(started);
    }

    public void Dispose() => Active.Value = previous;

    private static string Normalize(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
}

internal sealed class CompletionBuildScanDeadlineException(string message) : InvalidOperationException(message);
