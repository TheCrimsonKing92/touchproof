using System.Runtime.CompilerServices;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Interprets evidence that a remembered condition changed. The loop owns set-aside
// membership; ordinary admission and gates still own permission to execute or land.
internal static class SetAsideGoalReadmission
{
    private const string HeadPrefix = "\nhead=";
    private const string UnavailableHead = "unavailable";

    // An immutable entry stays in the loop until readmission. A learned baseline
    // belongs to that entry's lifetime, including for entries with legacy fingerprints.
    private static readonly ConditionalWeakTable<BatchSetAsideEntry, string> FirstReadableHeads = new();

    internal sealed record Decision(string Message, BatchSetAsideEntry? AcknowledgedEntry = null);

    internal static Decision? Evaluate(BatchSetAsideEntry entry, Goal goal, ConductorDriver driver)
    {
        if (entry.Condition == BatchSetAsideCondition.LifecycleEscalation &&
            entry.AcceptanceEscalation is { } acceptanceEscalation &&
            goal.Status != GoalStatus.Parked &&
            VerifiedAcceptanceEscalationDecision.FindAcknowledgement(goal, acceptanceEscalation) is { } acknowledgement &&
            acknowledgement != entry.LastAcceptanceAcknowledgement)
        {
            try
            {
                // The unresolved predicate short-circuits after a clearing event; it
                // cannot alone prove current lifecycle facts were successfully read.
                var facts = driver.GetFacts(goal);
                if (facts is null) return null;
                _ = GoalLifecycle.ResolveState(goal, facts);
                if (VerifiedAcceptanceEscalationDecision.TryHasUnresolvedPersistedVerifiedAcceptanceEscalation(goal, driver) != false)
                    return null;
            }
            catch
            {
                return null;
            }

            return new Decision(
                $"Batch loop re-admitted acknowledged acceptance escalation: " +
                $"escalation={acceptanceEscalation.TimelineIndex}:{acceptanceEscalation.ContentHash}; " +
                $"acknowledgement={acknowledgement.TimelineIndex}:{acknowledgement.ContentHash}.",
                entry with { LastAcceptanceAcknowledgement = acknowledgement });
        }

        var branchHead = driver.TryResolveGoalBranchHead(goal);
        var currentFingerprint = entry.Condition == BatchSetAsideCondition.AwaitingClarification
            ? TryResolveLifecycleState(driver, goal) switch
            {
                "LifecycleState=unknown" => entry.StateFingerprint,
                nameof(GoalLifecycleState.AwaitingClarification) => BuildEscalatedGoalStateFingerprint(goal, branchHead),
                var state => $"clarification={state}"
            }
            : BuildEscalatedGoalStateFingerprint(goal, branchHead);
        return HasFingerprintChanged(entry, currentFingerprint)
            ? new Decision($"Batch loop re-admitted escalated goal after state changed ({entry.Condition}).")
            : null;
    }

    internal static string BuildEscalatedGoalStateFingerprint(Goal goal, string? branchHead)
    {
        var taskParts = goal.Tasks
            .OrderBy(task => task.Id.Value, StringComparer.Ordinal)
            .Select(task =>
                string.Join(
                    ":",
                    new[]
                    {
                        task.Id.Value,
                        $"candidate={task.LastDispatch?.ResultCommit?.Trim() ?? task.LastVerification?.ReviewedCommit?.Trim() ?? "none"}",
                        task.Status.ToString(),
                        task.LastDispatch is null ? "dispatch=none" : $"dispatch={task.LastDispatch.DispatchedAt.UtcTicks}:{task.LastDispatch.WorkerName}",
                        task.LatestRetryAt is null ? "retry=none" : $"retry={task.LatestRetryAt.Value.UtcTicks}"
                    }));

        var head = string.IsNullOrWhiteSpace(branchHead) ? UnavailableHead : branchHead.Trim();
        // Goal 539f198b: revising a brief can reset the retry budget without changing any task.
        var version = goal.AuthoritativeBrief.Version;
        var brief = version > 1 ? $"brief=v{version}\n" : string.Empty;
        return $"{HeadPrefix}{head}\n{brief}{string.Join("|", taskParts)}";
    }

    private static bool HasFingerprintChanged(BatchSetAsideEntry entry, string currentFingerprint)
    {
        if (string.Equals(entry.StateFingerprint, currentFingerprint, StringComparison.Ordinal)) return false;

        var (baselineTasks, baselineHead) = SplitFingerprint(entry.StateFingerprint);
        var (currentTasks, currentHead) = SplitFingerprint(currentFingerprint);
        if (!string.Equals(baselineTasks, currentTasks, StringComparison.Ordinal)) return true;
        if (currentHead is null) return false;

        baselineHead ??= FirstReadableHeads.GetOrAdd(entry, currentHead);
        return !string.Equals(baselineHead, currentHead, StringComparison.Ordinal);
    }

    private static (string Tasks, string? Head) SplitFingerprint(string fingerprint)
    {
        if (!fingerprint.StartsWith(HeadPrefix, StringComparison.Ordinal)) return (fingerprint, null);

        var headEnd = fingerprint.IndexOf('\n', HeadPrefix.Length);
        if (headEnd < 0) return (fingerprint, null);

        var head = fingerprint[HeadPrefix.Length..headEnd];
        return (fingerprint[(headEnd + 1)..], head == UnavailableHead ? null : head);
    }

    private static string TryResolveLifecycleState(ConductorDriver driver, Goal goal)
    {
        try
        {
            return GoalLifecycle.ResolveState(goal, driver.GetFacts(goal)).ToString();
        }
        catch
        {
            return "LifecycleState=unknown";
        }
    }
}
