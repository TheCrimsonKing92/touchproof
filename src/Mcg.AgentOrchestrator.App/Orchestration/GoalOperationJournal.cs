using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Lifecycle/result of the named operation, independent of observed partition or goal verdicts.
public enum GoalOperationStatus
{
    Begin,
    Completed,
    Failed,
    Skipped,
    Aborted
}

public sealed record GoalOperationJournalEntry(
    string IdempotencyKey,
    GoalId GoalId,
    string Operation,
    GoalOperationStatus Status,
    DateTimeOffset At,
    string? Detail,
    string? BranchHeadSha = null,
    string? MainHeadSha = null,
    string? AcceptanceOutcome = null,
    string? BaseBuildCacheMainSha = null,
    long? BuildPhaseMilliseconds = null,
    string? BaseBuildCacheProjects = null,
    string? BaseBuildCacheBuiltProjects = null,
    string? BaseBuildCacheEvictions = null,
    string? BaseBuildCacheReceipt = null,
    string? PartitionVerdictCacheKey = null,
    string? PartitionPairKey = null,
    string? PartitionId = null,
    string? PartitionFilterHash = null,
    string? PartitionVerdict = null,
    string? PartitionAttemptId = null,
    IReadOnlyList<string>? PartitionTestResultPaths = null,
    int? PartitionReuseAttemptCount = null,
    bool? PartitionForcedFullRerun = null,
    string? OperatorReason = null,
    string? PriorGateMainSha = null,
    string? CurrentHeadMainSha = null,
    int? OperatorRegateCount = null,
    IReadOnlyList<string>? FailedCheckNames = null,
    string? OperationInstanceId = null,
    string? LeaseRecovery = null,
    DateTimeOffset? OwnerProcessStartedAtUtc = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AuditProperties { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiredChecksValidated { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FlakeTestIdentities { get; init; }

    public bool HasCandidate(string? branchHeadSha, string? mainHeadSha) =>
        ShaEquals(BranchHeadSha, branchHeadSha) && ShaEquals(MainHeadSha, mainHeadSha);

    internal bool CouldMatchCandidate(string branchHeadSha, string mainHeadSha) =>
        !IsDifferentRevision(BranchHeadSha, branchHeadSha) && !IsDifferentRevision(MainHeadSha, mainHeadSha);

    private static bool IsDifferentRevision(string? recordedSha, string currentSha)
    {
        var recorded = Normalize(recordedSha);
        // The current object ID supplies the repository's full hash length.
        return recorded is not null && recorded.Length == currentSha.Length && GitRevisionReader.IsBranchObjectId(recorded) &&
            !string.Equals(recorded, currentSha, StringComparison.OrdinalIgnoreCase);
    }

    public bool HasCandidatePair =>
        !string.IsNullOrWhiteSpace(BranchHeadSha) && !string.IsNullOrWhiteSpace(MainHeadSha);

    private static bool ShaEquals(string? left, string? right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed record GoalAcceptanceAttemptReceipt(
    string? BaseBuildCacheMainSha,
    long? BuildPhaseMilliseconds,
    string? BaseBuildCacheProjects,
    string? BaseBuildCacheBuiltProjects,
    string? BaseBuildCacheEvictions,
    string? BaseBuildCacheReceipt);

internal sealed record AcceptanceRetryAuditPayload(
    string GoalId,
    string OperatorReason,
    string PriorGateMainSha,
    string CurrentHeadMainSha,
    int OperatorRegateCount,
    DateTimeOffset AcceptanceFailureOccurredAt);

public sealed record GoalOperationJournalSummary(
    string Path,
    IReadOnlyList<GoalOperationJournalEntry> Entries,
    IReadOnlyList<GoalOperationJournalEntry> LatestByOperation,
    IReadOnlyList<GoalOperationJournalEntry> InterruptedOperations)
{
    public bool HasEntries => Entries.Count > 0;
}

internal enum GoalTerminalDispositionKind
{
    Landed,
    Retired
}

internal enum GoalTerminalDispositionSource
{
    General,
    MergeEvidence
}

internal sealed record GoalTerminalDisposition(
    GoalTerminalDispositionKind Kind,
    string Detail,
    GoalTerminalDispositionSource Source = GoalTerminalDispositionSource.General,
    string? IntegrateSha = null,
    TerminalGoalSweepReconciliationReceipt? Reconciliation = null,
    string? TaskGraphIdentity = null);

internal sealed record GoalLandingIntent(
    string GoalId,
    string GoalBranch,
    string IntegrationBranch,
    string MergeCommitSha,
    DateTimeOffset RecordedAt,
    string Source,
    string? BoundMainRevision = null,
    string? PreviousIntegrationRevision = null,
    string? TaskGraphIdentity = null,
    AcceptanceFlakeLandingDecision.Land? FlakeExemption = null);

internal sealed record GoalLifecycleJournalEntry(
    string IdempotencyKey,
    GoalId GoalId,
    string CommandName,
    string Objective,
    DateTimeOffset At);

internal static partial class GoalOperationJournal
{
    internal const string AcceptanceRetryAuditOutboxKind = "acceptance-retry-audit";
    public const string TerminalDispositionOperation = "conductor:terminal-disposition";
    public const string LandingIntentOperation = "conductor:landing-intent";
    public const string AcceptanceApparatusRegateOperation = "conductor:acceptance-apparatus-regate";
    public const string AcceptanceApparatusGenuineOperation = "conductor:acceptance-apparatus-genuine";
    public const string ApparatusRegateAcceptanceOutcome = "apparatus-regate";
    private static readonly AsyncLocal<Action<GoalLandingIntent>?> BeforeLandingIntentAppendOverride = new();

    internal static void BeforeLandingIntentAppend(GoalLandingIntent intent) => BeforeLandingIntentAppendOverride.Value?.Invoke(intent);

    internal static IDisposable UseBeforeLandingIntentAppend(Action<GoalLandingIntent> hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var previous = BeforeLandingIntentAppendOverride.Value;
        BeforeLandingIntentAppendOverride.Value = hook;
        return new RestoreFaultHook(() => BeforeLandingIntentAppendOverride.Value = previous);
    }

    // Scopes inherit with ExecutionContext and restore in reverse creation order in the owning flow.
    private sealed class RestoreFaultHook(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
    private static readonly AsyncLocal<Action?> BeforeAcceptanceRetryAppendOverride = new();

    internal static IDisposable UseBeforeAcceptanceRetryAppend(Action hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        var previous = BeforeAcceptanceRetryAppendOverride.Value;
        BeforeAcceptanceRetryAppendOverride.Value = hook;
        return new RestoreFaultHook(() => BeforeAcceptanceRetryAppendOverride.Value = previous);
    }

    private static readonly ConcurrentDictionary<string, Lazy<SqliteRunEventStore>> RunEventStores =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    static GoalOperationJournal()
    {
        JsonOptions.Converters.Add(new JsonStringEnumConverter());
    }

    public static string PathFor(string executionDirectory, GoalId goalId) =>
        System.IO.Path.Combine(
            System.IO.Path.GetFullPath(executionDirectory),
            ".orchestrator",
            "goal-operations",
            $"{goalId.Value}.jsonl");

    public static string ArchiveDirectoryFor(string executionDirectory) =>
        System.IO.Path.Combine(
            System.IO.Path.GetFullPath(executionDirectory),
            ".orchestrator",
            "goal-operations",
            "archive");

    public static string ArchivePathFor(string executionDirectory, GoalId goalId) =>
        System.IO.Path.Combine(ArchiveDirectoryFor(executionDirectory), $"{goalId.Value}.jsonl");

    public static string LifecycleIndexPath(string executionDirectory) =>
        System.IO.Path.Combine(
            System.IO.Path.GetFullPath(executionDirectory),
            ".orchestrator",
            "goal-operations",
            "lifecycle-index.jsonl");

    public static string Key(GoalId goalId, string operation) =>
        $"{goalId.Value}:{operation}".ToLowerInvariant();

    public static string CandidateKey(GoalId goalId, string operation, string? branchHeadSha, string? mainHeadSha)
    {
        var branch = NormalizeSha(branchHeadSha) ?? "unknown-branch";
        var main = NormalizeSha(mainHeadSha) ?? "unknown-main";
        return $"{Key(goalId, operation)}:{branch}:{main}".ToLowerInvariant();
    }

    public static string LifecycleKey(string commandName, string objective)
    {
        var normalized = $"{commandName.Trim().ToLowerInvariant()}\n{objective.Trim()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static GoalId? TryFindLifecycleGoal(string executionDirectory, string commandName, string objective)
    {
        var path = LifecycleIndexPath(executionDirectory);
        if (!File.Exists(path))
        {
            return null;
        }

        var key = LifecycleKey(commandName, objective);
        return SharedJsonlFile.ReadAllLines(path)
            .Select(TryDeserializeLifecycle)
            .Where(entry => entry is not null && entry.IdempotencyKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry!.GoalId)
            .LastOrDefault();
    }

    public static void RecordLifecycleGoal(string executionDirectory, Goal goal, string commandName, string objective)
    {
        var path = LifecycleIndexPath(executionDirectory);
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var entry = new GoalLifecycleJournalEntry(
            LifecycleKey(commandName, objective),
            goal.Id,
            commandName,
            objective,
            DateTimeOffset.UtcNow);
        SharedJsonlFile.AppendLine(path, JsonSerializer.Serialize(entry, JsonOptions));
    }

    public static void Begin(
        string executionDirectory,
        Goal goal,
        string operation,
        string? detail = null,
        string? mainHeadSha = null,
        string? operationInstanceId = null,
        string? leaseRecovery = null,
        DateTimeOffset? ownerProcessStartedAtUtc = null) =>
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, operation),
            operation,
            GoalOperationStatus.Begin,
            detail,
            branchHeadSha: null,
            mainHeadSha: NormalizeSha(mainHeadSha),
            acceptanceOutcome: null,
            operationInstanceId: operationInstanceId,
            leaseRecovery: leaseRecovery,
            ownerProcessStartedAtUtc: ownerProcessStartedAtUtc);

    public static void Completed(
        string executionDirectory,
        Goal goal,
        string operation,
        string? detail = null,
        string? mainHeadSha = null,
        string? operationInstanceId = null,
        string? leaseRecovery = null) =>
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, operation),
            operation,
            GoalOperationStatus.Completed,
            detail,
            branchHeadSha: null,
            mainHeadSha: NormalizeSha(mainHeadSha),
            acceptanceOutcome: null,
            operationInstanceId: operationInstanceId,
            leaseRecovery: leaseRecovery);

    public static void Failed(
        string executionDirectory,
        Goal goal,
        string operation,
        string? detail = null,
        string? mainHeadSha = null,
        string? operationInstanceId = null,
        string? leaseRecovery = null) =>
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, operation),
            operation,
            GoalOperationStatus.Failed,
            detail,
            branchHeadSha: null,
            mainHeadSha: NormalizeSha(mainHeadSha),
            acceptanceOutcome: null,
            operationInstanceId: operationInstanceId,
            leaseRecovery: leaseRecovery);

    public static void Aborted(
        string executionDirectory,
        Goal goal,
        string operation,
        string? detail = null,
        string? operationInstanceId = null,
        string? leaseRecovery = null) =>
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, operation),
            operation,
            GoalOperationStatus.Aborted,
            detail,
            branchHeadSha: null,
            mainHeadSha: null,
            acceptanceOutcome: null,
            operationInstanceId: operationInstanceId,
            leaseRecovery: leaseRecovery);

    public static void RecordLandingIntent(
        string executionDirectory,
        Goal goal,
        string goalBranch,
        string integrationBranch,
        string mergeCommitSha,
        string source,
        DateTimeOffset? recordedAt = null,
        string? boundMainRevision = null,
        string? previousIntegrationRevision = null,
        AcceptanceFlakeLandingDecision.Land? flakeExemption = null)
    {
        var intent = new GoalLandingIntent(
            goal.Id.Value,
            goalBranch,
            integrationBranch,
            mergeCommitSha,
            recordedAt ?? DateTimeOffset.UtcNow,
            source,
            NormalizeSha(boundMainRevision),
            NormalizeSha(previousIntegrationRevision),
            TaskGraphIdentity.Compute(goal),
            flakeExemption);
        BeforeLandingIntentAppend(intent);
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, LandingIntentOperation),
            LandingIntentOperation,
            GoalOperationStatus.Completed,
            JsonSerializer.Serialize(intent, JsonOptions),
            branchHeadSha: NormalizeSha(mergeCommitSha),
            mainHeadSha: null,
            acceptanceOutcome: null,
            at: recordedAt);
    }

    public static void TombstoneLandingIntent(
        string executionDirectory,
        Goal goal,
        string detail) =>
        Append(
            executionDirectory,
            goal.Id,
            Key(goal.Id, LandingIntentOperation),
            LandingIntentOperation,
            GoalOperationStatus.Failed,
            detail,
            branchHeadSha: null,
            mainHeadSha: null,
            acceptanceOutcome: null);

    public static void AcceptancePassed(
        string executionDirectory,
        Goal goal,
        string operation,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail = null,
        DateTimeOffset? attemptStartedAt = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null) =>
        AppendAcceptanceOutcome(executionDirectory, goal, operation, GoalOperationStatus.Completed, "passed", branchHeadSha, mainHeadSha, detail, attemptStartedAt, attemptReceipt, failedCheckNames: null);

    public static void AcceptanceGatePassed(
        string executionDirectory,
        Goal goal,
        string operation,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail = null,
        DateTimeOffset? attemptStartedAt = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null,
        bool requiredChecksValidated = false) =>
        AppendAcceptanceOutcome(executionDirectory, goal, operation, GoalOperationStatus.Completed, "gate-passed", branchHeadSha, mainHeadSha, detail, attemptStartedAt, attemptReceipt, failedCheckNames: null,
            requiredChecksValidated: requiredChecksValidated);

    internal static void RecordAcceptanceFlakeExemption(
        string executionDirectory, Goal goal, string mainHeadSha, AcceptanceFlakeLandingDecision.Land exemption) =>
        Append(
            executionDirectory,
            goal.Id,
            CandidateKey(goal.Id, "conductor:acceptance-flake-exemption", exemption.CandidateSha, mainHeadSha),
            "conductor:acceptance-flake-exemption",
            GoalOperationStatus.Completed,
            exemption.OutcomeDescription,
            NormalizeSha(exemption.CandidateSha),
            NormalizeSha(mainHeadSha),
            "gate-passed",
            operationInstanceId: exemption.AttemptId,
            flakeTestIdentities: exemption.TestIdentities);

    public static void AcceptanceFailed(
        string executionDirectory,
        Goal goal,
        string operation,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail = null,
        DateTimeOffset? attemptStartedAt = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null,
        IReadOnlyList<string>? failedCheckNames = null) =>
        AppendAcceptanceOutcome(executionDirectory, goal, operation, GoalOperationStatus.Failed, "failed", branchHeadSha, mainHeadSha, detail, attemptStartedAt, attemptReceipt, failedCheckNames);

    public static void AcceptanceAborted(
        string executionDirectory,
        Goal goal,
        string operation,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail = null,
        DateTimeOffset? attemptStartedAt = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null) =>
        AppendAcceptanceOutcome(executionDirectory, goal, operation, GoalOperationStatus.Aborted, "aborted:state-guard", branchHeadSha, mainHeadSha, detail, attemptStartedAt, attemptReceipt, failedCheckNames: null);

    /// <summary>
    /// One record per apparatus re-gate, naming the classification, the failing tests and the evidence
    /// used. The ordinal is part of the idempotency key so each re-gate of the same candidate is its
    /// own record rather than a silent overwrite.
    /// </summary>
    public static void AcceptanceApparatusRegated(
        string executionDirectory,
        Goal goal,
        string? branchHeadSha,
        string? mainHeadSha,
        string evidenceKind,
        IReadOnlyList<string> failingTestIdentities,
        IReadOnlyList<string> failedCheckNames,
        int regateOrdinal) =>
        Append(
            executionDirectory,
            goal.Id,
            $"{CandidateKey(goal.Id, AcceptanceApparatusRegateOperation, branchHeadSha, mainHeadSha)}:{regateOrdinal}",
            AcceptanceApparatusRegateOperation,
            GoalOperationStatus.Completed,
            $"classification=apparatus; evidence={evidenceKind}; re-gate={regateOrdinal}; " +
            $"failing-tests={string.Join(", ", failingTestIdentities)}",
            NormalizeSha(branchHeadSha),
            NormalizeSha(mainHeadSha),
            acceptanceOutcome: ApparatusRegateAcceptanceOutcome,
            failedCheckNames: failedCheckNames);

    public static void AcceptanceApparatusGenuine(
        string executionDirectory,
        Goal goal,
        string? branchHeadSha,
        string? mainHeadSha,
        string reason) =>
        Append(
            executionDirectory,
            goal.Id,
            $"{CandidateKey(goal.Id, AcceptanceApparatusGenuineOperation, branchHeadSha, mainHeadSha)}:{Guid.NewGuid():N}",
            AcceptanceApparatusGenuineOperation,
            GoalOperationStatus.Completed,
            reason,
            NormalizeSha(branchHeadSha),
            NormalizeSha(mainHeadSha),
            acceptanceOutcome: "genuine");

    public static void AcceptanceRetried(
        string executionDirectory,
        Goal goal,
        string operatorReason,
        string? priorGateMainSha,
        string? currentHeadMainSha,
        int operatorRegateCount)
    {
        var idempotencyKey = $"{Key(goal.Id, "acceptance-retry")}:{operatorRegateCount}";
        if (Read(executionDirectory, goal.Id).Entries.Any(entry =>
                entry.IdempotencyKey.Equals(idempotencyKey, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        BeforeAcceptanceRetryAppendOverride.Value?.Invoke();
        Append(
            executionDirectory,
            goal.Id,
            idempotencyKey,
            "acceptance-retry",
            GoalOperationStatus.Completed,
            $"Operator acceptance re-gate {operatorRegateCount}/{Goal.OperatorAcceptanceRegateCap}: {operatorReason}",
            branchHeadSha: null,
            mainHeadSha: NormalizeSha(currentHeadMainSha),
            acceptanceOutcome: "operator-regate",
            operatorReason: operatorReason,
            priorGateMainSha: NormalizeSha(priorGateMainSha),
            currentHeadMainSha: NormalizeSha(currentHeadMainSha),
            operatorRegateCount: operatorRegateCount);
    }

    public static OrchestratorStateOutboxMessage CreateAcceptanceRetryAuditMessage(
        Goal goal,
        string operatorReason,
        string priorGateMainSha,
        string currentHeadMainSha,
        int operatorRegateCount,
        DateTimeOffset acceptanceFailureOccurredAt)
    {
        var payload = new AcceptanceRetryAuditPayload(
            goal.Id.Value,
            operatorReason,
            priorGateMainSha,
            currentHeadMainSha,
            operatorRegateCount,
            acceptanceFailureOccurredAt);
        return new OrchestratorStateOutboxMessage(
            $"{AcceptanceRetryAuditOutboxKind}:{goal.Id.Value}:{operatorRegateCount}",
            AcceptanceRetryAuditOutboxKind,
            JsonSerializer.Serialize(payload, JsonOptions),
            DateTimeOffset.UtcNow);
    }

    public static OrchestratorStateOutboxProcessingResult ApplyAcceptanceRetryAuditMessage(
        OrchestratorWorkspace workspace,
        Goal goal,
        OrchestratorStateOutboxMessage message,
        ICollaborationItemStore? collaborationStore = null,
        CancellationToken cancellationToken = default)
    {
        if (!message.Kind.Equals(AcceptanceRetryAuditOutboxKind, StringComparison.Ordinal))
        {
            return OrchestratorStateOutboxProcessingResult.Quarantined(
                $"Cannot apply message kind '{message.Kind}' as an acceptance-retry audit.");
        }

        var payload = DeserializeAcceptanceRetryAuditMessage(message);
        if (!payload.GoalId.Equals(goal.Id.Value, StringComparison.OrdinalIgnoreCase))
        {
            return OrchestratorStateOutboxProcessingResult.Quarantined(
                $"Message targets goal '{payload.GoalId}', not '{goal.Id.Value}'.");
        }

        var escalationResolution = OperatorInbox.ResolveLandingEscalationOccurrence(
            workspace,
            goal,
            payload.OperatorReason,
            payload.AcceptanceFailureOccurredAt,
            collaborationStore: collaborationStore,
            cancellationToken: cancellationToken);
        if (escalationResolution == OperatorInbox.LandingEscalationResolution.Missing)
        {
            return OrchestratorStateOutboxProcessingResult.Quarantined(
                $"No landing escalation exists for goal '{goal.Id.Value}' at occurrence " +
                $"{payload.AcceptanceFailureOccurredAt:O}.");
        }

        // A newer failure supersedes only the escalation-resolution side effect. The accepted
        // operator re-gate is still journaled, while the newer escalation remains untouched.
        AcceptanceRetried(
            workspace.ExecutionDirectory,
            goal,
            payload.OperatorReason,
            payload.PriorGateMainSha,
            payload.CurrentHeadMainSha,
            payload.OperatorRegateCount);
        return OrchestratorStateOutboxProcessingResult.Completed;
    }

    public static AcceptanceRetryAuditPayload DeserializeAcceptanceRetryAuditMessage(
        OrchestratorStateOutboxMessage message) =>
        JsonSerializer.Deserialize<AcceptanceRetryAuditPayload>(message.PayloadJson, JsonOptions)
        ?? throw new InvalidOperationException(
            $"Acceptance-retry audit outbox message '{message.Id}' has an empty payload.");

    public static void AcceptanceBlocked(
        string executionDirectory,
        Goal goal,
        string operation,
        string blockerKind,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail = null,
        DateTimeOffset? attemptStartedAt = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null,
        IReadOnlyList<string>? failedCheckNames = null) =>
        AppendAcceptanceOutcome(
            executionDirectory,
            goal,
            operation,
            GoalOperationStatus.Failed,
            $"blocked:{NormalizeBlockerKind(blockerKind)}",
            branchHeadSha,
            mainHeadSha,
            detail,
            attemptStartedAt,
            attemptReceipt,
            failedCheckNames);

    public static void AcceptanceSkippedAlreadyMerged(
        string executionDirectory,
        Goal goal,
        string operation,
        string? branchHeadSha,
        string? mainHeadSha,
        string detail,
        DateTimeOffset? skippedAt = null) =>
        AppendAcceptanceOutcome(
            executionDirectory,
            goal,
            operation,
            GoalOperationStatus.Skipped,
            "skip-already-merged",
            branchHeadSha,
            mainHeadSha,
            detail,
            skippedAt,
            attemptReceipt: null,
            failedCheckNames: null);

    public static GoalAcceptanceAttemptReceipt? TryExtractBaseBuildCacheReceipt(AcceptanceVerificationResult? verification)
    {
        foreach (var check in verification?.Checks ?? [])
        {
            if (TryExtractBaseBuildCacheReceipt(check.ResultSummary) is { } receipt)
            {
                return receipt;
            }
        }

        return null;
    }

    public static GoalOperationJournalEntry? NewestAcceptanceOutcomeForCandidate(
        GoalOperationJournalSummary journal,
        string? branchHeadSha,
        string? mainHeadSha)
    {
        return AcceptanceOutcomesForCandidate(journal, branchHeadSha, mainHeadSha)
            .FirstOrDefault();
    }

    public static GoalOperationJournalEntry? NewestPassedGateForBranch(
        GoalOperationJournalSummary journal,
        string? branchHeadSha)
    {
        if (string.IsNullOrWhiteSpace(branchHeadSha))
        {
            return null;
        }

        return journal.Entries
            .Select((entry, index) => (Entry: entry, Index: index))
            .Where(item =>
                string.Equals(item.Entry.AcceptanceOutcome, "gate-passed", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Entry.BranchHeadSha?.Trim(), branchHeadSha.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(item => item.Entry.At)
            .ThenByDescending(item => item.Index)
            .Select(item => item.Entry)
            .FirstOrDefault();
    }

    public static IReadOnlyList<GoalOperationJournalEntry> AcceptanceOutcomesForCandidate(
        GoalOperationJournalSummary journal,
        string? branchHeadSha,
        string? mainHeadSha)
    {
        return journal.Entries
            .Select((entry, index) => (Entry: entry, Index: index))
            .Where(item =>
                !string.IsNullOrWhiteSpace(item.Entry.AcceptanceOutcome) &&
                item.Entry.HasCandidate(branchHeadSha, mainHeadSha))
            .OrderByDescending(item => item.Entry.At)
            .ThenByDescending(item => item.Index)
            .Select(item => item.Entry)
            .ToArray();
    }

    public static IReadOnlyList<GoalOperationJournalEntry> SupersededAcceptanceOutcomes(
        GoalOperationJournalSummary journal,
        string? branchHeadSha,
        string? mainHeadSha)
    {
        return journal.Entries
            .Where(entry =>
                !string.IsNullOrWhiteSpace(entry.AcceptanceOutcome) &&
                entry.HasCandidatePair &&
                !entry.HasCandidate(branchHeadSha, mainHeadSha))
            .OrderBy(entry => entry.At)
            .ToArray();
    }

    public static void RecordTerminalDisposition(
        string executionDirectory,
        Goal goal,
        GoalTerminalDisposition disposition)
    {
        disposition = disposition with { TaskGraphIdentity = TaskGraphIdentity.Compute(goal) };
        Completed(executionDirectory, goal, TerminalDispositionOperation, JsonSerializer.Serialize(disposition, JsonOptions));
        Completed(executionDirectory, goal, "conductor:land", disposition.Detail);
        Completed(executionDirectory, goal, "conductor:record", disposition.Detail);
    }

    public static void RecordCleanupCompleted(string executionDirectory, Goal goal, string detail) =>
        Completed(executionDirectory, goal, "conductor:cleanup", detail);

    public static GoalOperationJournalSummary Read(string executionDirectory, GoalId goalId)
        => Read(executionDirectory, goalId, includeArchive: true, rejectMalformedEntries: false);

    internal static GoalOperationJournalSummary ReadStrict(string executionDirectory, GoalId goalId, bool includeArchive = false)
        => Read(executionDirectory, goalId, includeArchive, rejectMalformedEntries: true);

    public static GoalOperationJournalSummary ReadActive(string executionDirectory, GoalId goalId)
        => Read(executionDirectory, goalId, includeArchive: false, rejectMalformedEntries: false);

    private static GoalOperationJournalSummary Read(
        string executionDirectory,
        GoalId goalId,
        bool includeArchive,
        bool rejectMalformedEntries) =>
        ReadPaths(PathFor(executionDirectory, goalId), ArchivePathFor(executionDirectory, goalId),
            includeArchive, rejectMalformedEntries ? goalId : null);

    internal static GoalOperationJournalSummary ReadFromStateCopy(string stateDirectory, GoalId goalId)
    {
        var directory = Path.Combine(stateDirectory, "goal-operations");
        var name = $"{goalId.Value}.jsonl";
        return ReadPaths(Path.Combine(directory, name), Path.Combine(directory, "archive", name),
            includeArchive: true, strictGoalId: null);
    }

    private static GoalOperationJournalSummary ReadPaths(
        string path, string archivePath, bool includeArchive, GoalId? strictGoalId)
    {
        var compressedPath = path + ".gz";
        var plainEntries = ReadEntriesIfPresent(path, strictGoalId);
        GoalOperationJournalEntry[]? compressedEntries;
        try { compressedEntries = ReadEntriesIfPresent(compressedPath, strictGoalId); }
        catch (InvalidDataException) when (plainEntries is not null && strictGoalId is null) { compressedEntries = []; }
        if (includeArchive && plainEntries is null && compressedEntries is null &&
            ReadEntriesIfPresent(archivePath, strictGoalId) is { } archivedEntries)
            return BuildSummary(archivePath, archivedEntries);

        var resolvedPath = plainEntries is null && compressedEntries is not null ? compressedPath : path;
        plainEntries ??= [];
        compressedEntries ??= [];
        var plainIncludesCompressed = plainEntries.Length >= compressedEntries.Length &&
            plainEntries.Take(compressedEntries.Length).Select(entry => JsonSerializer.Serialize(entry, JsonOptions))
                .SequenceEqual(compressedEntries.Select(entry => JsonSerializer.Serialize(entry, JsonOptions)));
        var entries = plainIncludesCompressed ? plainEntries : compressedEntries.Concat(plainEntries)
            .OrderBy(entry => entry.At).ToArray();
        return BuildSummary(resolvedPath, entries);
    }

    internal static string? ResolveReadPath(string executionDirectory, GoalId goalId)
    {
        var path = PathFor(executionDirectory, goalId);
        if (File.Exists(path))
        {
            return path;
        }

        if (File.Exists(path + ".gz"))
        {
            return path + ".gz";
        }

        var archivePath = ArchivePathFor(executionDirectory, goalId);
        return File.Exists(archivePath) ? archivePath : null;
    }


    public static bool HasCompletedLandingEvidence(GoalOperationJournalSummary journal) =>
        HasRetiredTerminalDisposition(journal) ||
        journal.Entries.Any(entry =>
            entry.Status == GoalOperationStatus.Completed &&
            entry.Operation.Equals("conductor:land", StringComparison.OrdinalIgnoreCase)) ||
        journal.LatestByOperation.Any(entry =>
            entry.Status == GoalOperationStatus.Completed &&
            entry.Operation.Equals("acceptance", StringComparison.OrdinalIgnoreCase) && !GoalOperationJournalGatePassedOutcome.Matches(entry));

    public static bool HasCompletedRecordEvidence(GoalOperationJournalSummary journal) =>
        HasRetiredTerminalDisposition(journal) ||
        journal.LatestByOperation.Any(entry =>
            entry.Status == GoalOperationStatus.Completed &&
            ((entry.Operation.Equals("acceptance", StringComparison.OrdinalIgnoreCase) && !GoalOperationJournalGatePassedOutcome.Matches(entry)) ||
             entry.Operation.Equals("conductor:record", StringComparison.OrdinalIgnoreCase)));

    public static bool HasCompletedCleanupEvidence(GoalOperationJournalSummary journal) =>
        HasRetiredTerminalDisposition(journal) ||
        journal.LatestByOperation.Any(entry =>
            entry.Status == GoalOperationStatus.Completed &&
            (entry.Operation.Equals("workspace:remove", StringComparison.OrdinalIgnoreCase) ||
             entry.Operation.Equals("conductor:cleanup", StringComparison.OrdinalIgnoreCase)));

    public static bool HasRetiredTerminalDisposition(GoalOperationJournalSummary journal)
    {
        if (TryGetLatestTerminalDisposition(journal) is { } latestTerminalDisposition)
        {
            return latestTerminalDisposition.Kind == GoalTerminalDispositionKind.Retired;
        }

        return journal.LatestByOperation.Any(IsLegacyRetiredTerminalDispositionEntry);
    }

    public static bool HasMergeEvidenceTerminalDisposition(GoalOperationJournalSummary journal) =>
        TryGetLatestTerminalDisposition(journal) is
        {
            Kind: GoalTerminalDispositionKind.Landed,
            Source: GoalTerminalDispositionSource.MergeEvidence
        };

    public static bool HasMergeEvidenceTerminalDisposition(
        GoalOperationJournalSummary journal,
        string integrateSha)
    {
        var disposition = TryGetLatestTerminalDisposition(journal);
        return disposition is
            {
                Kind: GoalTerminalDispositionKind.Landed,
                Source: GoalTerminalDispositionSource.MergeEvidence
            } &&
            (string.Equals(disposition.IntegrateSha, integrateSha, StringComparison.OrdinalIgnoreCase) ||
             (disposition.IntegrateSha is null &&
              disposition.Detail.Contains(integrateSha, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool HasDurableLandingIntent(GoalOperationJournalSummary journal)
    {
        var latestLandingIntent = journal.LatestByOperation
            .LastOrDefault(entry => entry.Operation.Equals(LandingIntentOperation, StringComparison.OrdinalIgnoreCase));
        if (latestLandingIntent?.Status == GoalOperationStatus.Completed)
        {
            return true;
        }

        if (TryGetLatestTerminalDisposition(journal) is { } latestTerminalDisposition)
        {
            return latestTerminalDisposition.Kind == GoalTerminalDispositionKind.Landed ||
                latestTerminalDisposition.Detail.Contains("goal-mark-landed", StringComparison.OrdinalIgnoreCase);
        }

        if (latestLandingIntent is not null)
        {
            return false;
        }

        return journal.LatestByOperation.Any(entry =>
            entry.Status == GoalOperationStatus.Completed &&
            (entry.Operation.Equals("acceptance", StringComparison.OrdinalIgnoreCase) ||
             entry.Operation.Equals("conductor:land", StringComparison.OrdinalIgnoreCase)) &&
            !IsLegacyRetiredTerminalDispositionEntry(entry));
    }

    public static GoalLandingIntent? TryGetLatestLandingIntent(GoalOperationJournalSummary journal)
    {
        var latestLandingIntent = journal.LatestByOperation
            .LastOrDefault(entry => entry.Operation.Equals(LandingIntentOperation, StringComparison.OrdinalIgnoreCase));
        return latestLandingIntent is null || latestLandingIntent.Status != GoalOperationStatus.Completed
            ? null
            : TryDeserializeLandingIntent(latestLandingIntent.Detail);
    }

    internal static IEnumerable<GoalLandingIntent> ReadLandingIntents(GoalOperationJournalSummary journal,
        GoalId goalId, string goalBranch) => journal.Entries.Reverse()
        .Where(entry => entry.GoalId == goalId && entry.Status == GoalOperationStatus.Completed &&
            entry.Operation.Equals(LandingIntentOperation, StringComparison.OrdinalIgnoreCase))
        .Select(entry => TryDeserializeLandingIntent(entry.Detail))
        .OfType<GoalLandingIntent>()
        .Where(intent => intent.GoalId == goalId.Value && intent.GoalBranch == goalBranch);

    public static IReadOnlyDictionary<GoalId, GoalOperationJournalSummary> ReadAll(string executionDirectory) =>
        ReadAll(executionDirectory, []);

    public static IReadOnlyDictionary<GoalId, GoalOperationJournalSummary> ReadAll(
        string executionDirectory,
        IEnumerable<GoalId> expectedGoalIds)
    {
        var root = System.IO.Path.Combine(
            System.IO.Path.GetFullPath(executionDirectory),
            ".orchestrator",
            "goal-operations");
        var summaries = new Dictionary<GoalId, GoalOperationJournalSummary>();
        if (Directory.Exists(root))
        {
            foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
            {
                if (IsArchivedPath(root, path))
                {
                    continue;
                }

                var fileName = System.IO.Path.GetFileNameWithoutExtension(path);
                if (fileName.Equals("lifecycle-index", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var goalId = new GoalId(fileName);
                summaries[goalId] = ReadActive(executionDirectory, goalId);
            }
            foreach (var compressedPath in Directory.EnumerateFiles(root, "*.jsonl.gz", SearchOption.TopDirectoryOnly))
            {
                var fileName = System.IO.Path.GetFileName(compressedPath);
                var goalId = new GoalId(fileName[..^".jsonl.gz".Length]);
                summaries.TryAdd(goalId, ReadActive(executionDirectory, goalId));
            }
        }

        foreach (var goalId in expectedGoalIds)
        {
            summaries.TryAdd(goalId, new GoalOperationJournalSummary(PathFor(executionDirectory, goalId), [], [], []));
        }

        return summaries;
    }

    public static IReadOnlyList<CleanTestBaselineEvidence> ReadAcceptanceEvidenceForMain(
        string executionDirectory,
        string mainSha)
    {
        var normalizedMainSha = mainSha.Trim();
        if (normalizedMainSha.Length == 0)
        {
            return [];
        }

        var root = System.IO.Path.Combine(
            System.IO.Path.GetFullPath(executionDirectory),
            ".orchestrator",
            "goal-operations");
        if (!Directory.Exists(root))
        {
            return [];
        }

        var evidence = new List<CleanTestBaselineEvidence>();
        foreach (var path in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
        {
            if (IsArchivedPath(root, path))
            {
                continue;
            }

            var fileName = System.IO.Path.GetFileNameWithoutExtension(path);
            if (fileName.Equals("lifecycle-index", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var goalId = new GoalId(fileName);
            foreach (var line in SharedJsonlFile.ReadLines(path))
            {
                var entry = TryDeserializeAcceptanceEvidence(line);
                if (entry is null ||
                    !string.Equals(entry.MainHeadSha?.Trim(), normalizedMainSha, StringComparison.OrdinalIgnoreCase) ||
                    entry.AcceptanceOutcome is null ||
                    (!entry.AcceptanceOutcome.Equals("passed", StringComparison.OrdinalIgnoreCase) &&
                     !entry.AcceptanceOutcome.Equals("failed", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                evidence.Add(new CleanTestBaselineEvidence(
                    goalId,
                    entry.At,
                    entry.MainHeadSha,
                    entry.AcceptanceOutcome,
                    entry.FailedCheckNames,
                    entry.BranchHeadSha));
            }
        }

        return evidence;
    }

    private static bool IsArchivedPath(string journalRoot, string path)
    {
        var archiveRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(journalRoot, "archive")) +
            System.IO.Path.DirectorySeparatorChar;
        return System.IO.Path.GetFullPath(path).StartsWith(archiveRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static AcceptanceEvidenceLine? TryDeserializeAcceptanceEvidence(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<AcceptanceEvidenceLine>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static GoalOperationJournalEntry[]? ReadEntriesIfPresent(string path, GoalId? strictGoalId)
    {
        var lines = ReadJournalLinesIfPresent(path, strictGoalId is not null);
        if (lines is null) return null;
        var entries = new List<GoalOperationJournalEntry>();
        var lineNumber = 0;
        foreach (var line in lines)
        {
            lineNumber++;
            var entry = TryDeserialize(line, out var failure);
            if (entry is null)
            {
                if (strictGoalId is not null)
                {
                    throw new FormatException(
                        $"Malformed goal operation journal entry in '{path}' at line {lineNumber}: {failure}.");
                }

                continue;
            }

            if (strictGoalId is not null && entry.GoalId != strictGoalId)
                throw new FormatException(
                    $"Malformed goal operation journal entry in '{path}' at line {lineNumber}: expected goal '{strictGoalId.Value}', found '{entry.GoalId.Value}'.");

            entries.Add(entry);
        }

        return entries
            .OrderBy(entry => entry.At)
            .ToArray();
    }

    private sealed record AcceptanceEvidenceLine(
        DateTimeOffset At,
        string? MainHeadSha,
        string? AcceptanceOutcome,
        IReadOnlyList<string>? FailedCheckNames,
        string? BranchHeadSha = null);

    private static GoalOperationJournalSummary BuildSummary(string path, GoalOperationJournalEntry[] entries)
    {
        var latest = entries
            .GroupBy(entry => entry.IdempotencyKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(entry => entry.At).Last())
            .OrderBy(entry => entry.At)
            .ToArray();
        var interrupted = latest
            .Where(entry => entry.Status == GoalOperationStatus.Begin)
            .ToArray();
        return new GoalOperationJournalSummary(path, entries, latest, interrupted);
    }

    private static bool IsRetiredTerminalDispositionEntry(GoalOperationJournalEntry entry)
    {
        if (entry.Status != GoalOperationStatus.Completed)
        {
            return false;
        }

        if (entry.Operation.Equals(TerminalDispositionOperation, StringComparison.OrdinalIgnoreCase))
        {
            return TryDeserializeTerminalDisposition(entry.Detail) is { Kind: GoalTerminalDispositionKind.Retired };
        }

        return IsLegacyRetiredTerminalDispositionEntry(entry);
    }

    private static bool IsLegacyRetiredTerminalDispositionEntry(GoalOperationJournalEntry entry) =>
        entry.Status == GoalOperationStatus.Completed &&
        (entry.Operation.Equals("conductor:land", StringComparison.OrdinalIgnoreCase) ||
         entry.Operation.Equals("conductor:record", StringComparison.OrdinalIgnoreCase) ||
         entry.Operation.Equals("conductor:cleanup", StringComparison.OrdinalIgnoreCase)) &&
        entry.Detail?.Contains("Terminal sweep retired missing goal artifact", StringComparison.OrdinalIgnoreCase) == true;

    private static GoalTerminalDisposition? TryDeserializeTerminalDisposition(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<GoalTerminalDisposition>(detail, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static GoalLandingIntent? TryDeserializeLandingIntent(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<GoalLandingIntent>(detail, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal static GoalTerminalDisposition? TryGetLatestTerminalDisposition(GoalOperationJournalSummary journal)
    {
        var latestTerminalDisposition = journal.LatestByOperation
            .LastOrDefault(entry => entry.Operation.Equals(TerminalDispositionOperation, StringComparison.OrdinalIgnoreCase));
        return latestTerminalDisposition is null || latestTerminalDisposition.Status != GoalOperationStatus.Completed
            ? null
            : TryDeserializeTerminalDisposition(latestTerminalDisposition.Detail);
    }

    private static void Append(
        string executionDirectory,
        GoalId goalId,
        string operation,
        GoalOperationStatus status,
        string? detail)
    {
        Append(
            executionDirectory,
            goalId,
            Key(goalId, operation),
            operation,
            status,
            detail,
            branchHeadSha: null,
            mainHeadSha: null,
            acceptanceOutcome: null);
    }

    private static void AppendAcceptanceOutcome(
        string executionDirectory,
        Goal goal,
        string operation,
        GoalOperationStatus status,
        string acceptanceOutcome,
        string? branchHeadSha,
        string? mainHeadSha,
        string? detail,
        DateTimeOffset? attemptStartedAt,
        GoalAcceptanceAttemptReceipt? attemptReceipt,
        IReadOnlyList<string>? failedCheckNames,
        bool requiredChecksValidated = false)
    {
        Append(
            executionDirectory,
            goal.Id,
            CandidateKey(goal.Id, operation, branchHeadSha, mainHeadSha),
            operation,
            status,
            detail,
            NormalizeSha(branchHeadSha),
            NormalizeSha(mainHeadSha),
            acceptanceOutcome,
            attemptStartedAt,
            attemptReceipt,
            failedCheckNames: failedCheckNames,
            requiredChecksValidated: requiredChecksValidated);
    }

    private static void Append(
        string executionDirectory,
        GoalId goalId,
        string idempotencyKey,
        string operation,
        GoalOperationStatus status,
        string? detail,
        string? branchHeadSha,
        string? mainHeadSha,
        string? acceptanceOutcome,
        DateTimeOffset? at = null,
        GoalAcceptanceAttemptReceipt? attemptReceipt = null,
        string? operatorReason = null,
        string? priorGateMainSha = null,
        string? currentHeadMainSha = null,
        int? operatorRegateCount = null,
        IReadOnlyList<string>? failedCheckNames = null,
        string? operationInstanceId = null,
        string? leaseRecovery = null,
        DateTimeOffset? ownerProcessStartedAtUtc = null,
        bool requiredChecksValidated = false,
        IReadOnlyList<string>? flakeTestIdentities = null)
    {
        var path = PathFor(executionDirectory, goalId);
        var directory = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var entry = new GoalOperationJournalEntry(
            idempotencyKey,
            goalId,
            operation,
            status,
            at ?? DateTimeOffset.UtcNow,
            detail,
            branchHeadSha,
            mainHeadSha,
            acceptanceOutcome,
            attemptReceipt?.BaseBuildCacheMainSha,
            attemptReceipt?.BuildPhaseMilliseconds,
            attemptReceipt?.BaseBuildCacheProjects,
            attemptReceipt?.BaseBuildCacheBuiltProjects,
            attemptReceipt?.BaseBuildCacheEvictions,
            attemptReceipt?.BaseBuildCacheReceipt,
            OperatorReason: operatorReason,
            PriorGateMainSha: priorGateMainSha,
            CurrentHeadMainSha: currentHeadMainSha,
            OperatorRegateCount: operatorRegateCount,
            FailedCheckNames: failedCheckNames,
            OperationInstanceId: operationInstanceId,
            LeaseRecovery: leaseRecovery,
            OwnerProcessStartedAtUtc: ownerProcessStartedAtUtc)
        {
            RequiredChecksValidated = requiredChecksValidated,
            FlakeTestIdentities = flakeTestIdentities
        };
        SharedJsonlFile.AppendLine(path, JsonSerializer.Serialize(entry, JsonOptions));
        TryAppendRunEvent(executionDirectory, entry);
    }

    private static GoalAcceptanceAttemptReceipt? TryExtractBaseBuildCacheReceipt(string? resultSummary)
    {
        if (string.IsNullOrWhiteSpace(resultSummary))
        {
            return null;
        }

        const string prefix = "base-build-cache ";
        var prefixIndex = resultSummary.IndexOf(prefix, StringComparison.Ordinal);
        if (prefixIndex < 0)
        {
            return null;
        }

        var start = prefixIndex + prefix.Length;
        var end = resultSummary.IndexOf(';', start);
        var receipt = (end < 0 ? resultSummary[start..] : resultSummary[start..end]).Trim();
        var fields = receipt
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]))
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

        fields.TryGetValue("main_sha", out var mainSha);
        fields.TryGetValue("projects", out var projects);
        fields.TryGetValue("built_projects", out var builtProjects);
        fields.TryGetValue("evictions", out var evictions);
        long buildPhaseMilliseconds = 0;
        var hasBuildPhase = fields.TryGetValue("build_phase_ms", out var buildPhaseText) &&
            long.TryParse(
                buildPhaseText,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out buildPhaseMilliseconds);

        return string.IsNullOrWhiteSpace(mainSha) &&
            !hasBuildPhase &&
            string.IsNullOrWhiteSpace(projects) &&
            string.IsNullOrWhiteSpace(builtProjects) &&
            string.IsNullOrWhiteSpace(evictions)
                ? null
                : new GoalAcceptanceAttemptReceipt(
                    NormalizeSha(mainSha),
                    hasBuildPhase ? buildPhaseMilliseconds : null,
                    string.IsNullOrWhiteSpace(projects) ? null : projects,
                    string.IsNullOrWhiteSpace(builtProjects) ? null : builtProjects,
                    string.IsNullOrWhiteSpace(evictions) ? null : evictions,
                    $"{prefix}{receipt}");
    }

    private static string? NormalizeSha(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeBlockerKind(string value)
    {
        var normalized = value.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? "unknown" : normalized;
    }

    private static void TryAppendRunEvent(string executionDirectory, GoalOperationJournalEntry entry)
    {
        try
        {
            AppendRunEvent(executionDirectory, entry, OrchestratorProjectRegistry.CreateDefault());
        }
        catch
        {
            // The journal is still the command's primary lifecycle side effect; observability must not
            // make dispatch or acceptance fail.
        }
    }

    internal static void AppendRunEvent(
        string executionDirectory,
        GoalOperationJournalEntry entry,
        OrchestratorProjectRegistry registry)
    {
        var storePath = GoalOperationRunEventStoreLocator.Resolve(executionDirectory, registry);
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        var store = GetRunEventStore(storePath);
        store.AppendAsync(new RunEventAppend(
            RunEventTypes.GoalOperation,
            entry.GoalId.Value,
            entry.Operation,
            entry.Status.ToString(),
            entry.Detail,
            JsonSerializer.Serialize(entry, JsonOptions),
            entry.At))
            .GetAwaiter()
            .GetResult();
    }

    internal static SqliteRunEventStore GetRunEventStore(string storePath)
    {
        var normalizedPath = Path.GetFullPath(storePath);
        var lazy = RunEventStores.GetOrAdd(
            normalizedPath,
            static path => new Lazy<SqliteRunEventStore>(
                () => new SqliteRunEventStore(path),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return lazy.Value;
        }
        catch
        {
            if (RunEventStores.TryGetValue(normalizedPath, out var current) &&
                ReferenceEquals(current, lazy))
            {
                RunEventStores.TryRemove(normalizedPath, out _);
            }

            throw;
        }
    }

    private static GoalOperationJournalEntry? TryDeserialize(string line, out string? failure)
    {
        failure = null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            RequireJournal(root.ValueKind == JsonValueKind.Object, "$", "object-required");
            RequireUniqueJournalProperties(root, "$");
            JournalString(root, "idempotencyKey");
            var goal = JournalProperty(root, "goalId");
            RequireJournal(goal.ValueKind == JsonValueKind.Object, "$.goalId", "object-required");
            RequireUniqueJournalProperties(goal, "$.goalId");
            JournalString(goal, "value", "$.goalId");
            var operation = JournalString(root, "operation");
            var status = JournalString(root, "status");
            var at = JournalProperty(root, "at");
            RequireJournal(at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out _),
                "$.at", "timestamp-required");

            var observation = operation is "acceptance:partition-within-attempt-retry" or
                "acceptance:partition-within-attempt-probe";
            if (status == "recorded")
                RequireJournal(observation, "$.status", "unsupported-legacy-status");
            else
                RequireJournal(Enum.TryParse<GoalOperationStatus>(status, true, out var parsedStatus) &&
                    Enum.IsDefined(parsedStatus) && status.Equals(parsedStatus.ToString(), StringComparison.OrdinalIgnoreCase),
                    "$.status", "unsupported-status");
            if (observation && (status == "recorded" || status.Equals("completed", StringComparison.OrdinalIgnoreCase)))
                ValidatePartitionObservation(root, operation);

            if (status != "recorded")
                return JsonSerializer.Deserialize<GoalOperationJournalEntry>(line, JsonOptions);

            // Compatibility is scoped to validated native observations. Only the in-memory status
            // changes; the original journal and all additional audit properties remain intact.
            using var normalized = new MemoryStream();
            using (var writer = new Utf8JsonWriter(normalized))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    if (property.NameEquals("status")) writer.WriteString("status", "Completed");
                    else property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return JsonSerializer.Deserialize<GoalOperationJournalEntry>(normalized.ToArray(), JsonOptions);
        }
        catch (JsonException exception)
        {
            // Do not echo exception messages or row contents: they can contain arbitrary payloads.
            var jsonPath = exception.Path ?? "$";
            if (jsonPath.Length > 160) jsonPath = jsonPath[..160];
            failure = $"{exception.Data["JournalFailure"] ?? "json-type-or-syntax"} path={jsonPath}";
            return null;
        }
    }

    private static void ValidatePartitionObservation(JsonElement root, string operation)
    {
        var goal = JournalString(root.GetProperty("goalId"), "value", "$.goalId");
        var candidate = JournalString(root, "branchHeadSha");
        var main = JournalString(root, "mainHeadSha");
        var partition = JournalString(root, "partitionId");
        var attempt = JournalString(root, "partitionAttemptId");
        var filter = JournalString(root, "partitionFilterHash");
        var pair = JournalString(root, "partitionPairKey");
        var cache = JournalString(root, "partitionVerdictCacheKey");
        var prefix = $"{goal}:acceptance:{candidate}:{main}:";
        RequireJournal(pair.StartsWith(prefix, StringComparison.Ordinal) && pair.Length > prefix.Length &&
            cache == $"{goal}:{candidate}:{main}:{pair[prefix.Length..]}:{filter}",
            "$.partitionVerdictCacheKey", "candidate-identity-mismatch");
        JournalString(root, "detail");
        RequireJournal(JournalProperty(root, "acceptanceOutcome").ValueKind == JsonValueKind.Null,
            "$.acceptanceOutcome", "observation-is-not-acceptance");
        var receipt = JournalProperty(root, "partitionRetryReceipt");
        RequireJournal(receipt.ValueKind == JsonValueKind.Object, "$.partitionRetryReceipt", "object-required");
        const string receiptPath = "$.partitionRetryReceipt";
        RequireUniqueJournalProperties(receipt, receiptPath);
        RequireJournal(JournalString(receipt, "partitionId", receiptPath) == partition,
            receiptPath + ".partitionId", "partition-identity-mismatch");
        JournalString(receipt, "failedPredicate", receiptPath);
        var original = JournalString(receipt, "originalInvocationId", receiptPath);
        var retry = JournalString(receipt, "retryInvocationId", receiptPath);
        RequireJournal(original != retry && original.StartsWith(attempt + ":", StringComparison.Ordinal) &&
            retry.StartsWith(attempt + ":", StringComparison.Ordinal), receiptPath, "invocation-identity-mismatch");
        JournalString(receipt, "trxOutcome", receiptPath);
        JournalString(receipt, "diagnosticPath", receiptPath);
        JournalString(receipt, "diagnosticSha256", receiptPath);
        foreach (var name in new[] { "exitCode", "discoveredTestCount", "executedTestCount" })
        {
            var value = JournalProperty(receipt, name, receiptPath);
            RequireJournal(value.ValueKind == JsonValueKind.Null ||
                (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)),
                receiptPath + "." + name, "integer-or-null-required");
        }
        if (receipt.TryGetProperty("notExecutedTestCount", out var notExecuted))
            RequireJournal(notExecuted.ValueKind == JsonValueKind.Null ||
                (notExecuted.ValueKind == JsonValueKind.Number && notExecuted.TryGetInt32(out _)),
                receiptPath + ".notExecutedTestCount", "integer-or-null-required");
        if (receipt.TryGetProperty("policySignal", out var policy))
            RequireJournal(policy.ValueKind is JsonValueKind.Null or JsonValueKind.String,
                receiptPath + ".policySignal", "string-or-null-required");
        if (receipt.TryGetProperty("flakeConfirmed", out var confirmed))
            RequireJournal(confirmed.ValueKind is JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False,
                receiptPath + ".flakeConfirmed", "boolean-or-null-required");
        var probe = operation == "acceptance:partition-within-attempt-probe";
        var verdict = JournalProperty(root, "partitionVerdict");
        RequireJournal(probe ? verdict.ValueKind == JsonValueKind.String && verdict.GetString() is "RED" or "GREEN"
            : verdict.ValueKind == JsonValueKind.Null, "$.partitionVerdict", "observation-verdict-required");
        if (probe)
        {
            var flake = JournalProperty(receipt, "flakeConfirmed", receiptPath);
            RequireJournal(flake.ValueKind is JsonValueKind.True or JsonValueKind.False,
                receiptPath + ".flakeConfirmed", "boolean-required");
        }
        RequireJournal(root.GetProperty("idempotencyKey").GetString() ==
            $"{attempt}:{(probe ? "probe" : "retry")}:{partition}:{retry}",
            "$.idempotencyKey", "observation-identity-mismatch");
    }

    private static JsonElement JournalProperty(JsonElement root, string name, string path = "$")
    {
        RequireJournal(root.TryGetProperty(name, out var value), path + "." + name, "missing-field");
        return value;
    }

    private static string JournalString(JsonElement root, string name, string path = "$")
    {
        var value = JournalProperty(root, name, path);
        RequireJournal(value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()),
            path + "." + name, "nonempty-string-required");
        return value.GetString()!;
    }

    private static void RequireUniqueJournalProperties(JsonElement root, string path)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            RequireJournal(names.Add(property.Name), path, "duplicate-property");
    }

    private static void RequireJournal(bool valid, string path, string category)
    {
        if (valid) return;
        var exception = new JsonException("Invalid journal schema.", path, null, null);
        exception.Data["JournalFailure"] = category;
        throw exception;
    }

    private static GoalLifecycleJournalEntry? TryDeserializeLifecycle(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<GoalLifecycleJournalEntry>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
