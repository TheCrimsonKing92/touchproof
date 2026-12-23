using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MainDriftDeveloperRoute
{
    internal const string NoDispatchedMainDiagnostic = "dispatched-main check skipped: no dispatched main recorded";

    internal static bool IsCurrent(MainDriftReceipt receipt, GoalId goalId, string? main, string? head) =>
        receipt.GoalId == goalId && receipt.MainRevision == main && receipt.GoalRevision == head;

    internal static string[] ReadUnmergedPaths(string worktreePath)
    {
        var result = GitCli.Run(worktreePath, "diff", "--name-only", "--diff-filter=U");
        return result.ExitCode == 0
            ? result.Output
                .ReplaceLineEndings("\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];
    }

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

    internal static void RecordDispatchContext(Goal goal,
        (MainDriftReceipt? Receipt, string? MainRevision, string? GoalRevision) observation,
        DeveloperBranchIntegrationResult result, Action<GoalId, TaskId, string> recordNote)
    {
        if (result.Status != DeveloperBranchIntegrationStatus.Integrated || result.IntegratedMainSha is not { } main ||
            !PreDispatchIntegrationReceipt.IsCommitSha(main) || SelectDeveloper(goal) is not { } developer)
            return;

        var marker = MainDriftOverlapNote.RenderDispatchedMain(main);
        var (receipt, observedMain, observedHead) = observation;
        if (receipt is not null && IsCurrent(receipt, goal.Id, observedMain, observedHead) &&
            IsCurrent(receipt, goal.Id, main, result.OriginalCandidateSha) &&
            MainDriftOverlapNote.Render(receipt) is { Length: > 0 } overlapNote)
            recordNote(goal.Id, developer.Id, overlapNote);

        recordNote(goal.Id, developer.Id, marker);
    }

    internal static (bool RequiresRetry, string Diagnostic) CheckDispatchedMain(
        Goal goal, TaskId developerId, string worktree, string? candidate,
        Func<string, string[], GitCli.GitResult>? runGit = null)
    {
        (string? Marker, bool Exempt) context;
        try
        {
            context = MainDriftOverlapNote.ReadDispatchContext(goal, developerId);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return (false, $"dispatched-main check skipped: task notes could not be read ({exception.GetType().Name})");
        }

        if (context.Marker is null)
            return (false, NoDispatchedMainDiagnostic);
        if (!MainDriftOverlapNote.TryReadDispatchedMain(context.Marker, out var main))
            return (false, "dispatched-main check skipped: newest dispatched main note is malformed");
        if (!PreDispatchIntegrationReceipt.IsCommitSha(candidate))
            return (false, "dispatched-main check skipped: candidate revision is not a 40-hex commit SHA");

        GitCli.GitResult ancestry;
        try
        {
            runGit ??= GitCli.Run;
            ancestry = runGit(worktree, ["merge-base", "--is-ancestor", main, candidate!]);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return (false, $"dispatched-main check skipped: git ancestry could not be read ({exception.GetType().Name})");
        }

        // GitCli can also return exit 1 after a launch or pipe read failure.
        if (!ancestry.ProcessStarted || ancestry.DrainTimedOut || ancestry.ExitCode is not (0 or 1) ||
            (ancestry.ExitCode == 1 && !string.IsNullOrEmpty(ancestry.Error)))
            return (false, $"dispatched-main check skipped: git ancestry unavailable for {main} (exit {ancestry.ExitCode})");
        if (ancestry.ExitCode == 0)
            return (false, $"dispatched-main check passed: candidate {candidate} contains {main}");
        if (context.Exempt)
            return (false, $"dispatched-main check exempted: a later task note explains why {main} was not integrated");

        return (true, $"dispatched-main check failed: candidate {candidate} does not contain dispatched main {main}. " +
            "Submit a candidate that contains this revision or record a task note starting with 'Main not integrated:' and give the reason.");
    }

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
