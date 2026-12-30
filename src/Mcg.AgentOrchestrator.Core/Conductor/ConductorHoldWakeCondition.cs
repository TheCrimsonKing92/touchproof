namespace Mcg.AgentOrchestrator.Core.Conductor;

public abstract record ConductorHoldWakeCondition
{
    private ConductorHoldWakeCondition() { }

    public sealed record LaunchDeadlineCaptureCompleted(GoalId GoalId, Guid RequestKey) : ConductorHoldWakeCondition;

    public sealed record PreTesterPlanningAttemptChanged(
        GoalId GoalId, string CandidateSha, string? AttemptKeyHash, DateTimeOffset Deadline,
        string WorktreePath, string IntegrationBranch, string? MainRevision, string? MergeBase,
        string PlanningInputPaths, string? AttemptDirectory, string? RecordFingerprint,
        bool Pending, DateTimeOffset? RetryEligibleAt)
        : ConductorHoldWakeCondition;

    public sealed record WorkerProcessExited(
        GoalId GoalId, TaskId TaskId, int ProcessId, DateTimeOffset IdentityStartedAt,
        WorkTaskStatus TaskStatus, string? IdentityImagePath)
        : ConductorHoldWakeCondition;
}
