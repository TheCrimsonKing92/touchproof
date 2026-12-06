namespace Mcg.AgentOrchestrator.Core;

public sealed record GoalBriefVersion(
    int Version,
    string Text,
    DateTimeOffset RecordedAt,
    string? Reason = null,
    int? SupersededByVersion = null)
{
    public bool IsAuthoritative => SupersededByVersion is null;

    public bool IsSuperseded => SupersededByVersion is not null;
}

public sealed record GoalBriefRevisionResult(
    GoalId GoalId,
    GoalBriefVersion AuthoritativeVersion,
    IReadOnlyList<TaskId> NotYetStartedTaskIds,
    IReadOnlyList<TaskId> InFlightTaskIds,
    IReadOnlyList<TaskId> CompletedTaskIds,
    int? RefinedCriteriaCount,
    bool RefinedCriteriaReDerived)
{
    public IReadOnlyList<HumanInputRequestId> ClosedPlannerEvidenceRequestIds { get; init; } = [];

    internal static GoalBriefRevisionResult Capture(Goal goal, GoalBriefVersion version, int? refinedCriteriaCount,
        bool refinedCriteriaReDerived, IReadOnlyList<HumanInputRequestId> closedPlannerEvidenceRequestIds)
    {
        var notYetStarted = goal.Tasks
            .Where(task => task.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned)
            .Select(task => task.Id)
            .ToArray();
        var inFlight = goal.Tasks
            .Where(task => task.Status is WorkTaskStatus.Running or WorkTaskStatus.WaitingForHuman)
            .Select(task => task.Id)
            .ToArray();
        var completed = goal.Tasks
            .Where(task => task.Status == WorkTaskStatus.Completed)
            .Select(task => task.Id)
            .ToArray();
        return new GoalBriefRevisionResult(goal.Id, version, notYetStarted, inFlight, completed,
            refinedCriteriaCount, refinedCriteriaReDerived)
        {
            ClosedPlannerEvidenceRequestIds = closedPlannerEvidenceRequestIds
        };
    }
}

public sealed record GoalBriefAnswerSupersession(
    HumanInputRequestId RequestId,
    string ReplacementAnswer);

public sealed class GoalBriefRevisionNotAllowedException(string message) : InvalidOperationException(message);

public sealed class GoalBriefRevisionNoChangeException(string message) : InvalidOperationException(message);
