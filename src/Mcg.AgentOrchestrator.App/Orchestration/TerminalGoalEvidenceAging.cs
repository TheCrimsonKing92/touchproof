using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TerminalGoalEvidenceAging
{
    internal static readonly TimeSpan FinishedGoalVerboseEvidenceWindow = TimeSpan.FromDays(3);

    internal static bool IsUnfinished(StorageRetentionGoal goal) =>
        !goal.IsTerminal || goal.Status == GoalStatus.Failed;

    internal static string KeptDirectoryReason(
        StorageRetentionGoal goal, bool pastTerminalWindow, bool protectedAttemptRemains) =>
        goal.Status switch
        {
            GoalStatus.Failed => "failed-goal",
            _ when !goal.IsTerminal => StorageRetentionMaintenance.UnfinishedEvidencePastAgeLimit,
            _ when goal.TerminalAt is null => "terminal-time-unrecorded",
            _ when !pastTerminalWindow => "terminal-within-age",
            _ when protectedAttemptRemains => "protected-attempt",
            _ => "terminal-goal-residual-evidence"
        };

    internal static DateTimeOffset? ResolveUnfinishedAnchor(
        IReadOnlyCollection<RetentionAttemptIdentity> attempts, string goalDirectory) =>
        attempts.Count > 0
            ? attempts.Max(attempt => attempt.StartedAt)
            : StorageRetentionMaintenance.EnumerateRetentionFiles(new DirectoryInfo(goalDirectory))
                .Select(file => (DateTimeOffset?)file.LastWriteTimeUtc).Max();

    internal static bool IsPastUnfinishedLimit(
        DateTimeOffset? anchor, DateTimeOffset now, StorageRetentionReclaimOptions options) =>
        anchor is { } timestamp && now - timestamp > options.UnfinishedGoalAttemptMaxAge;

    internal static DateTimeOffset? ResolveTerminalAt(
        GoalStatus status, IEnumerable<DateTimeOffset> eventTimes, DateTimeOffset? recordedTerminalAt = null) =>
        StorageRetentionMaintenance.IsReclaimableTerminalStatus(status)
            ? recordedTerminalAt ?? eventTimes.Select(time => (DateTimeOffset?)time).Max()
            : null;

    internal static bool IsPastTerminalWindow(
        StorageRetentionGoal goal,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        DateTimeOffset now,
        StorageRetentionReclaimOptions options) =>
        options.TerminalGoalAttemptMaxAge is { } maxAge &&
        IsPastWindow(goal, attempts, now, StorageRetentionMaintenance.MaxAttemptGrace(maxAge));

    internal static bool IsPastVerboseEvidenceWindow(
        StorageRetentionGoal goal,
        IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        DateTimeOffset now,
        StorageRetentionReclaimOptions options) =>
        options.TerminalGoalAttemptMaxAge is not null &&
        IsPastWindow(goal, attempts, now, FinishedGoalVerboseEvidenceWindow);

    private static bool IsPastWindow(
        StorageRetentionGoal goal, IReadOnlyCollection<RetentionAttemptIdentity> attempts,
        DateTimeOffset now, TimeSpan window)
    {
        if (goal.IsStoreStandIn || !StorageRetentionMaintenance.IsReclaimableTerminalStatus(goal.Status) ||
            goal.TerminalAt is not { } terminalAt)
            return false;

        // A newer attempt makes an older timeline timestamp insufficient evidence of terminal age.
        return now - terminalAt > window && attempts.All(attempt => now - attempt.StartedAt > window);
    }
}
