using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainDriftDeveloperRoute
{
    internal static bool IsCurrent(MainDriftReceipt receipt, GoalId goalId, string? main, string? head) =>
        receipt.GoalId == goalId && receipt.MainRevision == main && receipt.GoalRevision == head;

    internal static string RenderNote(MainDriftReceipt receipt, string? buildFailure = null)
    {
        var heading = $"Main drift {(buildFailure is null ? "route" : "build proof")} for goal {receipt.GoalId.Value} " +
            $"at main {receipt.MainRevision} and goal head {receipt.GoalRevision}.";
        var lines = new List<string> { heading };
        if (buildFailure is not null)
            lines.Add(buildFailure);
        lines.AddRange(receipt.ConflictPaths.Select(path => $"Conflict path {path}"));
        lines.AddRange(receipt.Collisions.Select(collision =>
            $"Symbol collision {collision.Identifier} (goal path {collision.GoalPath}, " +
            $"main commit {collision.MainCommit}, main path {collision.MainPath})"));
        return string.Join('\n', lines);
    }

    internal static TaskSpec? SelectDeveloper(Goal goal) =>
        goal.Tasks.FirstOrDefault(task => task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Assigned) ??
        goal.Tasks.LastOrDefault(task => task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Completed);

    internal static TaskSpec? TryRoute(Goal goal, MainDriftReceipt receipt,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, RetryCorrectionObligation?, TaskSpec> retry,
        string? buildFailure = null)
    {
        if ((!receipt.HasDrift && buildFailure is null) || SelectDeveloper(goal) is not { } developer)
            return null;

        var note = RenderNote(receipt, buildFailure);
        var prior = developer is { Status: WorkTaskStatus.Assigned, LastDispatch: null, LatestRetryAt: not null }
            ? developer.AcceptedRetryFeedback : null;
        var notePrefix = note + "\n\n";
        var existingNote = prior is not null && prior.Message.StartsWith(notePrefix, StringComparison.Ordinal) ? prior.Message : note;
        if (developer.PendingRetryCause == RetryCause.MainDriftConflict && developer.LatestRetryAt is { } retryAt &&
            goal.Timeline.Any(evt => evt.TaskId == developer.Id && evt.OccurredAt >= retryAt &&
                evt.Kind is ProgressKind.TaskRetried or ProgressKind.TaskRetryFeedbackUpdated && evt.Message == existingNote))
            return developer;

        var feedback = prior is null ? note : notePrefix + prior.Message;
        return retry(goal.Id, developer.Id, feedback, RetryRoundKind.Standard, RetryCause.MainDriftConflict, prior?.Obligation);
    }

    internal static string ConflictInstruction(string note) => PromptContextFormatter.ConflictRoundInstructionPrefix + "\n" + note;

    internal static void RouteHeld(Goal goal, MainDriftReceipt receipt, ConductorConflictIntegration? conflicts,
        Func<GoalId, TaskId, string, RetryRoundKind?, RetryCause, RetryCorrectionObligation?, TaskSpec> retry,
        Action<GoalId, TaskId, string> recordNote)
    {
        if (receipt.ConflictPaths.Count == 0)
        {
            TryRoute(goal, receipt, retry);
            return;
        }

        // The conductor-owned round binds the retry identity to the merge admission marker.
        var developer = goal.Tasks.LastOrDefault(task =>
            task.RequiredRole == AgentRole.Developer && task.Status == WorkTaskStatus.Completed);
        if (developer is not null && conflicts?.TryRecord(goal).Started == true &&
            developer.PendingRetryCause == RetryCause.MainDriftConflict)
            recordNote(goal.Id, developer.Id, ConflictInstruction(RenderNote(receipt)));
    }
}
