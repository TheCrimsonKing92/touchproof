namespace Mcg.AgentOrchestrator.Core.Conductor;

public abstract record ConductorHoldWakeCondition
{
    private ConductorHoldWakeCondition() { }

    public sealed record LaunchDeadlineCaptureCompleted(GoalId GoalId, Guid RequestKey) : ConductorHoldWakeCondition;

    public sealed record WorkerProcessExited(
        GoalId GoalId, TaskId TaskId, int ProcessId, DateTimeOffset IdentityStartedAt,
        WorkTaskStatus TaskStatus, string? IdentityImagePath)
        : ConductorHoldWakeCondition;
}
