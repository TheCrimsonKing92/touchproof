using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class TerminalGoalEvidenceAging
{
    internal static readonly TimeSpan FinishedGoalVerboseEvidenceWindow = TimeSpan.FromDays(3);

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
