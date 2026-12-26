using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed class ConductorStewardMainDriftDetector(
    Func<Goal, (MainDriftReceipt? Receipt, string? MainRevision, string? GoalRevision)> observe,
    Func<GoalId, DateTimeOffset> receiptWrittenAt)
{
    internal const string CaseLetter = "H";
    internal const string CaseReference = "steward-case=" + CaseLetter;

    internal ConductorStewardTrigger? Detect(Goal goal,
        Func<ConductorStewardTriggerKind, string, string, bool>? needsInspection)
    {
        if (goal.IsTerminal || MainDriftDeveloperRoute.SelectDeveloper(goal) is not { } developer ||
            developer is { Status: WorkTaskStatus.Assigned, PendingRetryCause: RetryCause.MainDriftConflict })
            return null;

        const ConductorStewardTriggerKind kind = ConductorStewardTriggerKind.DeveloperMainDriftConflict;
        var (receipt, main, head) = observe(goal);
        if (receipt is not { HasDrift: true } || !MainDriftDeveloperRoute.IsCurrent(receipt, goal.Id, main, head) ||
            needsInspection?.Invoke(kind, developer.Id.Value, receipt.GoalRevision) == false)
            return null;

        if (!OutsideScope(goal, receipt) && HasOtherFailure(goal))
            return null;

        // A main move can supersede a round without a new Developer attempt.
        DateTimeOffset[] events = [developer.LatestRetryAt ?? default, developer.LastDispatch?.DispatchedAt ?? default,
            developer.LastVerification?.CompletedAt ?? default, receiptWrittenAt(goal.Id)];
        var occurredAt = events.Max();
        return new ConductorStewardTrigger(goal.Id.Value, developer.Id.Value, receipt.GoalRevision, kind,
            occurredAt, MainDriftDeveloperRoute.RenderNote(receipt), string.Empty,
            [$"main-revision={receipt.MainRevision}", $"goal-revision={receipt.GoalRevision}",
                .. receipt.ConflictPaths.Select(path => $"conflict-path={path}")],
            goal.RefinedSpec?.AcceptanceCriteria.ToArray() ?? []);
    }

    private static bool OutsideScope(Goal goal, MainDriftReceipt receipt)
    {
        var scope = GoalFileScopeInference.FromGoal(goal, 64_000, out var truncated);
        return !truncated && scope.Any(entry => entry.IsTrusted) &&
            receipt.ConflictPaths.All(path => !scope.Any(entry => RepositoryPathOverlap.Overlaps(entry.Path, path)));
    }

    private static bool HasOtherFailure(Goal goal) =>
        goal.Status == GoalStatus.AcceptanceFailed || goal.Tasks.Any(task => task.Status == WorkTaskStatus.Failed) ||
        AgentOrchestratorKernel.BuildVerificationWorklist(goal).Items.Any(item =>
            item.GateStatus == VerificationGateStatus.FailedVerification);
}
