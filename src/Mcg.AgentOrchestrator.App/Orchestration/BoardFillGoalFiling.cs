using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Intake owns goal creation; this seam only supplies the verb's arguments and receipts.
internal interface IBoardFillGoalIntake
{
    // Positive durable evidence only: a pending attempt alone does not authorize bypassing admission.
    string? FindCreatedGoal(string requestKey);
    bool HasPendingCreation(string requestKey) => false;
    string? CommitRefusal(string requestKey) => null;
    BoardFillIntakeResult File(BoardFillIntakeRequest request, CancellationToken token);
    BoardFillIntakeResult Depend(string goalId, string dependencyGoalId, CancellationToken token);
}

internal interface IRevertedLandingGoalIntake
{
    bool Apply(AgentOrchestratorKernel kernel, string requestKey,
        Func<RevertedLandingIntakeSource> resolveSource, out string summary);
}

internal sealed record RevertedLandingIntakeSource(string GoalId, string Objective, string? BacklogItemId,
    SourceBacklogCoverage? Coverage);

internal sealed record BoardFillIntakeRequest(string DraftId, string BriefPath, string BacklogItemId,
    string Coverage = "full", BoardFillItemPrecondition? CommitPrecondition = null)
{
    internal string RequestKey => "board-fill-" + DraftId;
    internal IReadOnlyList<string> Arguments => ["goal", "--brief-file", BriefPath,
        "--backlog-item", BacklogItemId, "--backlog-coverage", Coverage, "--request-key", RequestKey];
}

internal static class BoardFillCommitFailure
{
    private static readonly Dictionary<string, string> Codes = new(StringComparer.Ordinal)
    {
        ["not-fileable:backlog-missing"] = "BOARD_FILL_BACKLOG_MISSING",
        ["not-fileable:owner-gated"] = "BOARD_FILL_OWNER_GATED",
        ["not-fileable:backlog-changed"] = "BOARD_FILL_BACKLOG_CHANGED",
        ["not-fileable:dependency-changed"] = "BOARD_FILL_DEPENDENCY_CHANGED"
    };

    internal static string Code(string reason) => Codes[reason];
    internal static string? Refusal(GoalIntakeRequestRecord? receipt) =>
        receipt is { State: GoalIntakeRequestStates.Failed, FailureCode: { } code }
            ? Codes.SingleOrDefault(pair => pair.Value == code).Key : null;
}

internal sealed record BoardFillIntakeResult(string Kind, string? GoalId, string Stdout, string Stderr,
    int ExitCode, string Reason = "ok")
{
    internal bool IsPending => Kind == "pending" && ExitCode == 0;
}
internal sealed record BoardFillGoalBoard(int NonTerminalCount, IReadOnlySet<string> LinkedBacklogItemIds);
internal sealed record BoardFillFilingSeams(IBoardFillGoalIntake Intake, Func<BoardFillGoalBoard> Board,
    Func<string?> MainHead, Func<string, string, IReadOnlyList<string>?> ChangedPaths,
    Func<IReadOnlyList<BacklogItem>, Func<BacklogItem, BacklogReadiness>>? Readiness = null);
internal sealed record BoardFillDependencyResult(string GoalId, bool Applied, string Stdout, string Stderr, int ExitCode);
internal sealed record BoardFillFilingCompetition(IReadOnlyList<string> DraftIds, string DecidedBy);
internal sealed record BoardFillFilingAttempt(string Id, string RequestKey, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt = null, string? Result = null, string Reason = "pending", string? GoalId = null,
    string Stdout = "", string Stderr = "", int ExitCode = 0,
    IReadOnlyList<BoardFillDependencyResult>? Dependencies = null, bool Reported = false, bool Terminal = false,
    BoardFillIntakeResult? Intake = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BoardFillFilingCompetition? Competition = null);

internal static class BoardFillFiledEvent
{
    internal static string Id8(string id) => id[..Math.Min(8, id.Length)];
    internal static string Format(BoardFillDraftRound draft, BoardFillFilingAttempt attempt)
    {
        var depends = (attempt.Dependencies ?? []).Where(dependency => dependency.Applied)
            .Select(dependency => Id8(dependency.GoalId)).ToArray();
        var competition = attempt.Competition is { DraftIds.Count: > 0 } snapshot
            ? $"competing={string.Join(',', snapshot.DraftIds)} decided={snapshot.DecidedBy} " : "";
        return $"BOARD_FILL_FILED backlog={Id8(draft.BacklogItemId)} draft={draft.Id} result={attempt.Result} " +
            $"goal={(attempt.GoalId is null ? "none" : Id8(attempt.GoalId))} " +
            $"depends={(depends.Length == 0 ? "none" : string.Join(',', depends))} " +
            $"terminal={(attempt.Terminal ? "true" : "false")} " + competition +
            "reason=" + string.Join(' ', attempt.Reason.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
