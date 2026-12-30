using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public interface IOrchestratorStateQueries : IProviderConnectionEvidenceQueries
{
    /// <summary>Candidate-only provider policy inputs, without full snapshot restoration.
    /// Null means unsupported: callers must retain the full-load path.</summary>
    Task<IReadOnlyList<ProviderUsageGoalEvidence>?> ReadProviderHoldSeedEvidenceAsync(
        IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ProviderUsageGoalEvidence>?>(null);

    Task<GoalPromotionFact?> ReadPromotionFactAsync(GoalId goalId, CancellationToken cancellationToken = default) =>
        Task.FromResult<GoalPromotionFact?>(null);

    /// <summary>
    /// Reads attention policy inputs without full goal/task snapshot materialization. Null explicitly
    /// denotes an unsupported capability; failures and cancellation must propagate to the caller.
    /// Archive payload scans, when necessary, are accounted separately from full snapshot loads.
    /// </summary>
    Task<AttentionReadProjection?> ReadAttentionProjectionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<AttentionReadProjection?>(null);

    /// <summary>Selective reads are additive; legacy implementations retain their original capability and semantics.</summary>
    Task<AttentionReadProjection?> ReadAttentionProjectionAsync(AttentionProjectionReadOptions options,
        CancellationToken cancellationToken) => ReadAttentionProjectionAsync(cancellationToken);

    /// <summary>
    /// Reads every goal row as stored, archived goals as metadata-only summaries, all human-input
    /// requests and active practices, without a write lock or write tag.
    /// </summary>
    Task<AgentOrchestratorKernel> LoadBoardSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support whole-board snapshot queries.");

    Task<AgentOrchestratorKernel> LoadGoalsAsync(
        IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default);

    /// <summary>Selected-goal preview with task histories. Timeline and practices may be omitted.</summary>
    Task<AgentOrchestratorKernel> LoadSummaryGoalsAsync(
        IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default) => LoadGoalsAsync(goalIds, cancellationToken);

    Task<AgentOrchestratorKernel> LoadAttentionShowGoalsAsync(
        IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default) => LoadGoalsAsync(goalIds, cancellationToken);

    Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(CancellationToken cancellationToken = default);

    /// <summary>Persisted claim owners and all indexed legacy links for the selected backlog items.</summary>
    Task<IReadOnlyCollection<GoalId>> ListBacklogRelatedGoalIdsAsync(
        IReadOnlyCollection<string> backlogItemIds, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support backlog relationship queries.");

    /// <summary>Completed-goal scorer inputs in the selected loader's corpus order, including archives.</summary>
    Task<IReadOnlyList<SimilarityDocument>> ListCompletedGoalSimilarityDocumentsAsync(
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support goal similarity projections.");

    /// <summary>Queue ordering facts only; never hydrates unrelated goal snapshots.</summary>
    Task<IReadOnlyList<AcceptanceQueueFact>> ListAcceptanceQueueFactsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AcceptanceQueueFact>>([]);

    /// <summary>Reads board columns with bounded terminal history and objective prefixes, in listing order.</summary>
    async Task<IReadOnlyList<GoalSummary>> ListGoalBoardRowsAsync(
        GoalBoardRowQuery query, CancellationToken cancellationToken = default)
    {
        query.EnsureValid();
        var rows = await ListGoalMetadataAsync(cancellationToken);
        var terminals = 0;
        return rows.Where(row => !GoalBoardRowQuery.IsTerminal(row.Status) ||
                query.RecentTerminalLimit is null || terminals++ < query.RecentTerminalLimit.Value)
            .Select(row => new GoalSummary(row.Id, row.Status, query.Title(row.Objective), row.UpdatedAt)).ToArray();
    }

    /// <summary>Optionally includes creation times for terminal goals; the default listing skips their snapshot JSON.</summary>
    Task<IReadOnlyList<GoalSummary>> ListGoalMetadataAsync(
        bool includeTerminalCreatedAt, CancellationToken cancellationToken = default) =>
        ListGoalMetadataAsync(cancellationToken);

    /// <summary>Reads open request snapshots without loading goal snapshots, including orphan requests.</summary>
    Task<IReadOnlyList<HumanInputRequestSnapshot>> ListOpenHumanInputRequestsAsync(
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support request-only human-input queries.");

    /// <summary>Lists hot goal rows with stored gate obligations in whole-store load order, without hydrating snapshots.</summary>
    Task<IReadOnlyList<GoalId>> ListGateTestObligationGoalIdsAsync(
        IReadOnlyCollection<GoalId>? goalIds = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support gate-obligation goal-id queries.");

    /// <summary>Projects steward questions for the specified terminal goals without loading snapshots into a kernel.</summary>
    Task<IReadOnlyList<TerminalOwnerQuestionHold>> ListTerminalOwnerQuestionHoldsAsync(
        IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support terminal owner-question hold queries.");

    /// <summary>Projects decision eligibility, task completion and status changes from wait repair.
    /// Null indicates a store that does not support this projection.</summary>
    Task<IReadOnlyList<OwnerQuestionGoalFact>?> ListOwnerQuestionGoalFactsAsync(
        IReadOnlyCollection<GoalId> goalIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OwnerQuestionGoalFact>?>(null);

    Task<IReadOnlyList<GoalSummary>> ListGoalIdStatusesAsync(CancellationToken cancellationToken = default) =>
        ListGoalMetadataAsync(cancellationToken);

    async Task<IReadOnlyDictionary<string, GoalStatus>> ListTerminalAttentionGoalStatusesAsync(
        CancellationToken cancellationToken = default) =>
        (await ListGoalIdStatusesAsync(cancellationToken))
        .Where(goal => goal.Status is nameof(GoalStatus.Completed) or nameof(GoalStatus.Cancelled))
        .ToDictionary(goal => goal.Id, goal => Enum.Parse<GoalStatus>(goal.Status), StringComparer.Ordinal);

    Task<IReadOnlyList<GoalSummary>> ListConductLoopGoalMetadataAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support conduct-loop goal metadata queries.");

    async Task<IReadOnlyList<GoalSummary>> ListLiveConductLoopGoalMetadataAsync(
        IReadOnlyCollection<string> requestedGoalIds, CancellationToken cancellationToken = default)
    {
        var requested = requestedGoalIds.ToHashSet(StringComparer.Ordinal);
        var summaries = await ListConductLoopGoalMetadataAsync(cancellationToken);
        return summaries.Where(summary => !ConductLoopGoalStatus.IsTerminal(summary.Status) || requested.Contains(summary.Id))
            .ToArray();
    }

    async Task<IReadOnlyDictionary<string, string>> ListConductLoopGoalStatusesByIdAsync(
        IReadOnlyCollection<string> goalIds, CancellationToken cancellationToken = default)
    {
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        if (goalIds.Count == 0)
            return statuses;

        var requested = goalIds.ToHashSet(StringComparer.Ordinal);
        var summaries = await ListConductLoopGoalMetadataAsync(cancellationToken);
        foreach (var summary in summaries)
        {
            if (requested.Contains(summary.Id))
                statuses[summary.Id] = summary.Status;
        }

        return statuses;
    }

    Task<IReadOnlyList<ModelOutcomeRecord>> BuildModelOutcomeScorecardAsync(
        int windowSize = ModelOutcomeScorecard.DefaultWindowSize,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support model-outcome scorecard queries.");
}

public sealed record OwnerQuestionGoalFact(
    string GoalId, bool HasStewardOwnerQuestion, bool HasRepairableHumanWait, bool AllTasksCompleted,
    GoalStatus? StatusAfterWaitRepair = null, string? AuthorOwnerQuestionBlocker = null);

public sealed record TerminalOwnerQuestionHold(
    string GoalId, string Identity, string State, string Blocker, DateTimeOffset StartedAt);

public sealed record AttentionGoalReadFacts(string GoalId, GoalStatus Status, int BriefVersion,
    bool HasWaitingTasks = false, string? SourceBacklogItemId = null, string Title = "")
{
    /// <summary>Whether a parked goal has a task that contributes a retry feedback delivery row. Null means unknown.</summary>
    public bool? HasRetryFeedbackDelivery { get; init; }
}
public sealed record AttentionGateEvidence(string GoalId, GateTestObligation Obligation);
public sealed record AttentionPostLandingDuty(string GoalId, CriterionEvidenceObligation Obligation);
public sealed record AttentionOwnerQuestionEvidence(string GoalId, GoalHoldSnapshot Hold, IReadOnlyList<string> TaskIds);

/// <summary>Physical history reads and sparse adapters, not full GoalSnapshot/TaskSnapshot loads.</summary>
public sealed record AttentionProjectionReadCounts(int HotRows, int ArchivePayloadsRead,
    int ArchivePayloadsDecoded, int ProviderTasks, int OwnerQuestionTasks);

public sealed record AttentionReadProjection(
    IReadOnlyList<AttentionGoalReadFacts> Goals,
    IReadOnlyList<AttentionGateEvidence> GateEvidence,
    IReadOnlyList<AttentionOwnerQuestionEvidence> OwnerQuestions,
    IReadOnlyList<ProviderUsageGoalEvidence> ProviderEvidence,
    AttentionProjectionReadCounts Reads,
    IReadOnlyList<AttentionPostLandingDuty>? PostLandingDuties = null,
    IReadOnlyList<AttentionEnvironmentHoldEvidence>? EnvironmentHolds = null,
    IReadOnlyList<string>? OperatorPreLandingGoalIds = null);

public sealed record AcceptanceQueueFact(string GoalId, GoalPriority Priority,
    DateTimeOffset VerifiedAt, DateTimeOffset CreatedAt);

public interface IOrchestratorStateRepository : IOrchestratorStateQueries
{
    Task<AgentOrchestratorKernel> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(AgentOrchestratorKernel kernel, CancellationToken cancellationToken = default);

    Task SaveAsync(
        string operationName,
        AgentOrchestratorKernel kernel,
        CancellationToken cancellationToken = default) =>
        SaveAsync(kernel, cancellationToken);

    Task<bool> EnsureTerminalOpenWorkIndexAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    async Task<IReadOnlyList<GoalId>> ListTerminalGoalIdsWithNonTerminalTasksAsync(CancellationToken cancellationToken = default)
    {
        var summaries = await ListConductLoopGoalMetadataAsync(cancellationToken);
        var ids = summaries.Where(summary => summary.Status is nameof(GoalStatus.Superseded) or nameof(GoalStatus.Cancelled) or nameof(GoalStatus.Completed))
            .Select(summary => new GoalId(summary.Id)).ToArray();
        var kernel = await LoadGoalsAsync(ids, cancellationToken);
        return kernel.Goals.Where(goal => goal.Tasks.Any(task => task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled)))
            .Select(goal => goal.Id).ToArray();
    }

    Task<IReadOnlyList<GoalId>> ListGoalIdsWithCompletedHumanInputAsync(
        IReadOnlyCollection<GoalId> goalIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ModelFitHistoryRow>> ListModelFitHistoryAsync(CancellationToken cancellationToken = default);

    async Task<ProviderHoldSeedHistory> ReadProviderHoldSeedHistoryAsync(CancellationToken cancellationToken = default) =>
        new(await ListModelFitHistoryAsync(cancellationToken), [], new HashSet<GoalId>(), []);

    Task<ModelFitBestFit?> QueryBestFitForRoleAsync(AgentRole role, CancellationToken cancellationToken = default);
}

public sealed record ProviderHoldSeedHistory(IReadOnlyList<ModelFitHistoryRow> Rows,
    IReadOnlyList<ProviderHoldSeedAttempt> Attempts, IReadOnlySet<GoalId> MarkerGoals,
    IReadOnlyList<ProviderUsageGoalEvidence> Evidence)
{
    internal IReadOnlyList<ProviderHoldSeedAttempt> Recoveries { get; init; } = [];
    internal int DispatchMatchingVisits { get; init; }
    internal IReadOnlyDictionary<string, long> Timings { get; init; } = new Dictionary<string, long>();
}

internal static class ConductLoopGoalStatus
{
    private static readonly string[] TerminalStatusNames =
    [
        GoalStatus.Completed.ToString(),
        GoalStatus.Failed.ToString(),
        GoalStatus.Cancelled.ToString(),
        GoalStatus.Superseded.ToString(),
        "Retired",
        "CleanedUp"
    ];

    internal static bool IsTerminal(string status) =>
        TerminalStatusNames.Contains(status, StringComparer.OrdinalIgnoreCase);

    internal static string SqlTerminalPredicate(string columnName) =>
        $"{columnName} COLLATE NOCASE IN ({SqlTerminalStatusList})";

    internal static string SqlNonTerminalPredicate(string columnName) =>
        $"{columnName} COLLATE NOCASE NOT IN ({SqlTerminalStatusList})";

    private static string SqlTerminalStatusList => string.Join(", ", TerminalStatusNames.Select(status => $"'{status}'"));
}

public interface ITransactionalOrchestratorStateRepository : IOrchestratorStateRepository
{
    bool SupportsGoalCheckpointContainment => false;

    Task<T> TransactAsync<T>(
        Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
        CancellationToken cancellationToken = default);

    Task<T> TransactAsync<T>(
        string operationName,
        Func<AgentOrchestratorKernel, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
        CancellationToken cancellationToken = default) =>
        TransactAsync(transaction, cancellationToken);

    Task<T> TransactAsync<T>(
        Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
        CancellationToken cancellationToken = default);

    Task<T> TransactAsync<T>(
        string operationName,
        Func<AgentOrchestratorKernel, Func<Task>, CancellationToken, Task<(bool ShouldSave, T Result)>> transaction,
        CancellationToken cancellationToken = default) =>
        TransactAsync(transaction, cancellationToken);

    /// <summary>
    /// Returns the stored snapshot for one goal, or null if the goal does not exist.
    /// Uses a bare SELECT under WAL snapshot isolation; no write lock is held.
    /// </summary>
    Task<GoalSnapshot?> LoadGoalAsync(GoalId goalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the supplied goal snapshots as one storage transaction. Intended for callers that
    /// already ran the per-goal state machines in memory and only need a durable checkpoint.
    /// </summary>
    Task SaveGoalSnapshotsAsync(
        IReadOnlyCollection<GoalSnapshot> goals,
        CancellationToken cancellationToken = default);

    Task SaveGoalSnapshotsAsync(
        string operationName,
        IReadOnlyCollection<GoalSnapshot> goals,
        CancellationToken cancellationToken = default) =>
        SaveGoalSnapshotsAsync(goals, cancellationToken);

    Task<IReadOnlyList<GoalSnapshotSaveResult>> SaveGoalSnapshotsWithMergeAsync(
        IReadOnlyCollection<GoalSnapshotSaveRequest> goals,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support conductor tick snapshot merge persistence.");

    /// <summary>
    /// Persists conductor checkpoints independently so an exhausted transient lock for one goal does
    /// not prevent later goals in the same tick from becoming durable. Only typed SQLITE_BUSY and
    /// SQLITE_LOCKED results are converted to held outcomes; every other failure remains fail-closed.
    /// </summary>
    Task<IReadOnlyList<GoalSnapshotCheckpointResult>> CheckpointGoalSnapshotsAsync(
        IReadOnlyCollection<GoalSnapshotSaveRequest> goals,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support conductor checkpoint containment.");

    /// <summary>
    /// Loads the goal's current snapshot outside a transaction, calls the delegate to produce
    /// a new snapshot, then performs a short BEGIN IMMEDIATE compare-and-swap write of only
    /// that one goal row. Detects concurrent writes via an optimistic version field; a mismatch
    /// retries the full load-mutate-CAS cycle (same retry budget as SQLITE_BUSY).
    /// </summary>
    Task<T> TransactGoalAsync<T>(
        GoalId goalId,
        Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
        CancellationToken cancellationToken = default);

    Task<T> TransactGoalAsync<T>(
        string operationName,
        GoalId goalId,
        Func<GoalSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalSnapshot? NewSnapshot, T Result)>> transaction,
        CancellationToken cancellationToken = default) =>
        TransactGoalAsync(goalId, transaction, cancellationToken);

    /// <summary>
    /// Performs the same goal-scoped optimistic transaction while also loading and atomically
    /// persisting that goal's human-input requests. Use this path when a goal mutation can create
    /// or complete a human wait.
    /// </summary>
    Task<T> TransactGoalStateAsync<T>(
        GoalId goalId,
        Func<GoalStateSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalStateSnapshot? NewState, T Result)>> transaction,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support goal-scoped state transactions.");

    Task<T> TransactGoalStateAsync<T>(
        string operationName,
        GoalId goalId,
        Func<GoalStateSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalStateSnapshot? NewState, T Result)>> transaction,
        CancellationToken cancellationToken = default) =>
        TransactGoalStateAsync(goalId, transaction, cancellationToken);

    /// <summary>Commits a goal-scoped state mutation and its pending deliveries atomically.</summary>
    Task<T> TransactGoalStateWithOutboxAsync<T>(
        string operationName,
        GoalId goalId,
        Func<GoalStateSnapshot?, CancellationToken, Task<(bool ShouldSave, GoalStateSnapshot? NewState,
            T Result, IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support goal-scoped state and outbox transactions.");
}

public sealed record GoalStateSnapshot(
    GoalSnapshot Goal,
    IReadOnlyList<HumanInputRequestSnapshot> HumanInputRequests);

public sealed class GoalTransactionConflictException(string message) : InvalidOperationException(message);

public sealed record OrchestratorStateOutboxMessage(
    string Id,
    string Kind,
    string PayloadJson,
    DateTimeOffset CreatedAt)
{
    // During the save, this message owns delivery of the matching timeline addition.
    internal ProgressEvent? TimelineEntry { get; init; }
}

public enum OrchestratorStateOutboxStatus
{
    Pending,
    Processing,
    Failed,
    Quarantined
}

public sealed record OrchestratorStateOutboxState(
    OrchestratorStateOutboxMessage Message,
    OrchestratorStateOutboxStatus Status,
    string? Detail,
    DateTimeOffset? ProcessingStartedAt);

public enum OrchestratorStateOutboxEnsureDisposition
{
    Acquired,
    Existing,
    Processing,
    Failed,
    Quarantined
}

public sealed record OrchestratorStateOutboxEnsureResult(
    OrchestratorStateOutboxEnsureDisposition Disposition,
    OrchestratorStateOutboxState State);

public enum OrchestratorStateOutboxRequeueOutcome
{
    Requeued,
    Inserted,
    Existing,
    ProtectedByLiveLease
}

internal sealed class StateDbCommitBeforeRethrowException(
    Func<Exception> postCommitExceptionFactory) : Exception
{
    public Exception CreatePostCommitException() => postCommitExceptionFactory();
}

public enum OrchestratorStateOutboxDisposition
{
    Complete,
    Quarantine
}

public sealed record OrchestratorStateOutboxProcessingResult(
    OrchestratorStateOutboxDisposition Disposition,
    string? Detail = null)
{
    public static OrchestratorStateOutboxProcessingResult Completed { get; } =
        new(OrchestratorStateOutboxDisposition.Complete);

    public static OrchestratorStateOutboxProcessingResult Quarantined(string detail) =>
        new(OrchestratorStateOutboxDisposition.Quarantine, detail);
}

public interface IOrchestratorStateOutboxRepository : ITransactionalOrchestratorStateRepository
{
    Task<T> TransactGoalCreationWithOutboxAsync<T>(
        GoalCreationLoadScope scope,
        Func<AgentOrchestratorKernel, CancellationToken, Task<(
            bool ShouldSave,
            T Result,
            IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
        CancellationToken cancellationToken = default) =>
        TransactWithOutboxAsync(transaction, cancellationToken);

    Task<T> TransactWithOutboxAsync<T>(
        Func<AgentOrchestratorKernel, CancellationToken, Task<(
            bool ShouldSave,
            T Result,
            IReadOnlyList<OrchestratorStateOutboxMessage> OutboxMessages)>> transaction,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OrchestratorStateOutboxMessage>> ListOutboxMessagesAsync(
        string kind,
        CancellationToken cancellationToken = default);

    Task<OrchestratorStateOutboxState?> GetOutboxStateAsync(
        string id,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support exact outbox-state reads.");

    Task<OrchestratorStateOutboxEnsureResult> EnsureOutboxMessageAsync(
        OrchestratorStateOutboxMessage message,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This repository does not support atomic outbox ensure.");

    Task<bool> TryProcessOutboxMessageAsync(
        string id,
        Func<OrchestratorStateOutboxMessage, CancellationToken, Task<OrchestratorStateOutboxProcessingResult>> processor,
        CancellationToken cancellationToken = default);
}

public sealed record GoalSnapshotSaveRequest(
    GoalSnapshot Baseline,
    GoalSnapshot Current,
    IReadOnlyList<HumanInputRequestSnapshot>? HumanInputRequests = null,
    bool RejectConflict = false);

public sealed record GoalSnapshotSaveResult(
    string GoalId,
    GoalSnapshotSaveDisposition Disposition,
    GoalSnapshot? PersistedSnapshot,
    string Message,
    IReadOnlyList<HumanInputRequestSnapshot>? PersistedHumanInputRequests = null);

public enum GoalSnapshotSaveDisposition
{
    Saved,
    Merged,
    Skipped
}

public enum GoalSnapshotCheckpointDisposition
{
    Durable,
    Held
}

public sealed record GoalSnapshotCheckpointResult(
    string GoalId,
    GoalSnapshotCheckpointDisposition Disposition,
    GoalSnapshotSaveResult? SaveResult,
    string Store,
    string DatabasePath,
    string Operation,
    int? SqliteErrorCode = null,
    int? SqliteExtendedErrorCode = null,
    int AttemptCount = 1,
    double ElapsedMilliseconds = 0)
{
    public bool IsDurable => Disposition == GoalSnapshotCheckpointDisposition.Durable;
}
