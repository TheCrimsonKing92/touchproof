namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum DeveloperBranchIntegrationStatus
{
    Current,
    Integrated,
    Conflict,
    ConflictAdmitted,
    Failed
}

internal enum DeveloperBranchIntegrationFailureCause
{
    DirtyWorktree,
    WorktreeStatusUnavailable
}

internal sealed record DeveloperBranchIntegrationResult(
    DeveloperBranchIntegrationStatus Status,
    string Message,
    IReadOnlyList<string> ConflictPaths,
    string? OriginalCandidateSha = null,
    string? IntegratedMainSha = null,
    string? ResultingCandidateSha = null)
{
    internal DeveloperBranchIntegrationFailureCause? FailureCause { get; private init; }
    internal IReadOnlyList<string> ApprovedAdditionalPaths { get; init; } = [];
    internal bool CanDispatch =>
        Status is DeveloperBranchIntegrationStatus.Current or DeveloperBranchIntegrationStatus.Integrated or DeveloperBranchIntegrationStatus.ConflictAdmitted;

    internal static DeveloperBranchIntegrationResult RejectWorktreeStatus(bool inspectionSucceeded, string message) =>
        new(DeveloperBranchIntegrationStatus.Failed, message, [])
        {
            FailureCause = inspectionSucceeded
                ? DeveloperBranchIntegrationFailureCause.DirtyWorktree
                : DeveloperBranchIntegrationFailureCause.WorktreeStatusUnavailable
        };
}
