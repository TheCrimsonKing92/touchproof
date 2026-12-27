namespace Mcg.AgentOrchestrator.Core;

public sealed record ProgressiveReviewGlanceGuardReceipt(
    string ScopeConfidence,
    IReadOnlyList<string> TrustedScopePaths,
    IReadOnlyList<string> ChangedFiles,
    string Note,
    string EvidenceLine,
    string ReasonCode,
    bool LegacyPhraseHintMatched,
    string OriginalVerdict,
    string FinalVerdict,
    bool Downgraded,
    string DowngradeReason,
    string StructuralComparison,
    IReadOnlyList<string>? GateAnnotations = null,
    bool OperatorContextTruncated = false,
    bool CancellationWithheld = false);

public sealed record ProgressiveReviewGlanceCircuitReceipt(
    string CircuitIdentity,
    string AdmissionOutcome,
    string OpeningCause,
    string OriginalReason,
    int ActualTokens,
    int AvoidedCallCount,
    int AvoidedInputTokens,
    int? AvoidedOutputTokens,
    string? OutputEstimateUnavailableReason,
    long AdmissionLatencyMilliseconds,
    int ChangedFilesTriggerCount,
    int ElapsedTriggerCount,
    string ProbeOutcome);

// Checkpoint observers receive in-memory notifications without owning persistence.
internal interface ITimelineAppendObserver
{
    void ObserveTimelineAppend(ProgressEvent entry);
}

public interface IGoalLifecycleEventWriter
{
    // Legacy lifecycle callers may supply an explicit projection. Kernel appends use the goal save.
    void AppendTimelineEvent(ProgressEvent progressEvent) { }
    void AppendGoalCreated(GoalId goalId, string objective);
    void AppendClarificationNeeded(GoalId goalId, string clarificationId);
    void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> staleTopicKeys, string recoveryCommand);
    void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName);
    void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt);
    void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures);
    void AppendAcceptanceCriterionWaived(
        GoalId goalId,
        string criterion,
        string actor,
        DateTimeOffset recordedAt,
        string reason,
        string capturedAcceptanceCriteriaHash);
    void AppendCriteriaCorrectionIgnored(GoalId goalId, TaskId? taskId, string source) { }
    void AppendGoalStatusTransition(GoalId goalId, GoalStatus from, GoalStatus to, string site) { }
    void AppendTaskStatusTransition(GoalId goalId, TaskId taskId, WorkTaskStatus from, WorkTaskStatus to, string site) { }
    void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch);
    void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch, LandingAdmissionReceipt receipt) =>
        AppendGoalLanded(goalId, integrationBranch, goalBranch);
    void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha);
    void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha);
    void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source);
    void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, GoalStatus status, string reason, string source) =>
        AppendGoalEscalated(goalId, state, reason, source);
    void AppendGoalEvictedFromConductor(GoalId goalId, GoalStatus status, string trigger) { }
    void AppendGoalLandingReverted(GoalId goalId, string failedLandingCommit, string revertCommit, GoalId replacementGoalId) { }
    void AppendCleanedUp(GoalId goalId);
    void AppendProgressiveReviewGlanceReceipt(
        GoalId goalId,
        TaskId taskId,
        string trigger,
        string inputsHash,
        string verdict,
        string note,
        int inputTokens,
        int outputTokens,
        int totalTokens,
        TimeSpan wallTime,
        string? model,
        string? profile);
    void AppendProgressiveReviewGlanceGuardReceipt(
        GoalId goalId,
        TaskId taskId,
        ProgressiveReviewGlanceGuardReceipt receipt) { }
    void AppendProgressiveReviewGlanceCircuitReceipt(
        GoalId goalId,
        TaskId taskId,
        ProgressiveReviewGlanceCircuitReceipt receipt) { }
    void AppendProgressiveReviewGlanceSummary(
        GoalId goalId,
        int totalGlances,
        int onTrack,
        int concern,
        int fundamentalMisdirection,
        int invalid,
        int totalTokens);
}

public sealed class NullGoalLifecycleEventWriter : IGoalLifecycleEventWriter
{
    public static NullGoalLifecycleEventWriter Instance { get; } = new();

    public void AppendGoalCreated(GoalId goalId, string objective) { }
    public void AppendClarificationNeeded(GoalId goalId, string clarificationId) { }
    public void AppendStaleClarificationDetected(GoalId goalId, IReadOnlyList<string> staleTopicKeys, string recoveryCommand) { }
    public void AppendTaskDispatched(GoalId goalId, TaskId taskId, AgentRole role, string workerName) { }
    public void AppendWorkerProgress(GoalId goalId, long stdoutBytes, long stderrBytes, DateTimeOffset lastProgressAt) { }
    public void AppendAcceptanceResult(GoalId goalId, bool pass, IReadOnlyList<string> failures) { }
    public void AppendAcceptanceCriterionWaived(GoalId goalId, string criterion, string actor, DateTimeOffset recordedAt, string reason, string capturedAcceptanceCriteriaHash) { }
    public void AppendGoalLanded(GoalId goalId, string integrationBranch, string goalBranch) { }
    public void AppendGoalLandedFromAncestry(GoalId goalId, string goalBranch, string branchTip, string mainSha) { }
    public void AppendGoalLandedFromMergeEvidence(GoalId goalId, string goalBranch, string integrateSha, string mainSha) { }
    public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, string reason, string source) { }
    public void AppendGoalEscalated(GoalId goalId, GoalLifecycleState state, GoalStatus status, string reason, string source) { }
    public void AppendGoalEvictedFromConductor(GoalId goalId, GoalStatus status, string trigger) { }
    public void AppendCleanedUp(GoalId goalId) { }
    public void AppendProgressiveReviewGlanceReceipt(
        GoalId goalId,
        TaskId taskId,
        string trigger,
        string inputsHash,
        string verdict,
        string note,
        int inputTokens,
        int outputTokens,
        int totalTokens,
        TimeSpan wallTime,
        string? model,
        string? profile) { }
    public void AppendProgressiveReviewGlanceGuardReceipt(
        GoalId goalId,
        TaskId taskId,
        ProgressiveReviewGlanceGuardReceipt receipt) { }
    public void AppendProgressiveReviewGlanceCircuitReceipt(
        GoalId goalId,
        TaskId taskId,
        ProgressiveReviewGlanceCircuitReceipt receipt) { }
    public void AppendProgressiveReviewGlanceSummary(
        GoalId goalId,
        int totalGlances,
        int onTrack,
        int concern,
        int fundamentalMisdirection,
        int invalid,
        int totalTokens) { }
}
