namespace Mcg.AgentOrchestrator.Infrastructure;

// A submission is executor work, never a local process or machine shard permit.
internal interface IRemoteLaneExecutor
{
    Task<RemoteLaneSubmission> SubmitAsync(RemoteLaneRequest request, CancellationToken cancellationToken);
}

internal interface IRemoteLaneHandle
{
    // Queued transports confirm execution independently of submission and queue liveness.
    bool HasStartedExecution => true;
    DateTimeOffset? NewestHeartbeat { get; }
    TimeSpan? ExecutionElapsed => null;
    RemoteLaneResult? TryGetResult();
    void Abandon();
}

internal sealed record RemoteLaneSubmission(IRemoteLaneHandle? Handle, string? FailureReason = null,
    IReadOnlyList<RemoteLaneStep>? Steps = null);

internal sealed class RemoteLaneSubmissionCanceledException(IRemoteLaneQueuedJobCancellation cancellation,
    OperationCanceledException cause, CancellationToken token)
    : OperationCanceledException(cause.Message, cause, token)
{
    internal IRemoteLaneQueuedJobCancellation Cancellation { get; } = cancellation;
}

internal sealed record RemoteLaneRequest(
    string ExecutorId, string AttemptId, string GoalId, string Lane, string Project, string Filter,
    string FilterHash, string VerifyingCommitSha, string CandidateTreeSha, string MainSha, string ManifestIdentity,
    int? TestHostTimeoutSeconds = null, RemoteLaneTestHostBudgetDecision? TestHostBudget = null,
    string Kind = "lane", IReadOnlyList<string>? BuildProjects = null,
    IReadOnlyDictionary<string, string>? TestSettings = null, string? TestSettingsHost = null, double? PlannedSeconds = null);
internal sealed record RemoteLaneResult(
    string ExecutorId, string Lane, string FilterHash, string VerifyingCommitSha, string ObservedTreeSha,
    string MainSha, string ManifestIdentity, int ExitCode, IReadOnlyList<string> TestResultPaths,
    string? BuildOutputPath = null, string? BuildReceiptPath = null,
    IReadOnlyDictionary<string, string>? TestSettings = null, string? TestSettingsHost = null)
{
    internal AcceptanceLaneToolResolution? LaneToolResolution { get; init; }
}

internal sealed class UnavailableRemoteLaneExecutor : IRemoteLaneExecutor
{
    internal static UnavailableRemoteLaneExecutor Instance { get; } = new();
    public Task<RemoteLaneSubmission> SubmitAsync(RemoteLaneRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new RemoteLaneSubmission(null, "transport-unavailable"));
}
