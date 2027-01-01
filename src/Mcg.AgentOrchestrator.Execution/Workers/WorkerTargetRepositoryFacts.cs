namespace Mcg.AgentOrchestrator.Infrastructure;

public sealed record WorkerTargetRepositoryFacts(
    string? BranchName, string? HeadCommit, string? MainIdentity, bool TargetAvailable,
    IReadOnlyList<string>? ChangedFiles = null, string? DiffSummary = null)
{
    public static WorkerTargetRepositoryFacts Unavailable { get; } =
        new(null, null, null, false, [], WorkerGitContext.UnavailableDiffSummarySections);

    public static WorkerTargetRepositoryFacts Known(string? branchName, string? headCommit, string? mainIdentity) =>
        new(branchName, headCommit, mainIdentity, true);
}
