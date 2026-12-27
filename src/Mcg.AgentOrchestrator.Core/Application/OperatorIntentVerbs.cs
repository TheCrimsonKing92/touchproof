using System.Text.Json.Serialization;

namespace Mcg.AgentOrchestrator.Core;

public static class OperatorIntentVerbs
{
    public const string GoalCreate = "goal-create";
    public const string RevertedLandingRefile = "reverted-landing-refile";
    public const string IntegrationScope = "integration-scope";
    public const string TaskGraphRepair = "repair-task-graph";
    public const string GoalPriority = "goal-priority";
    public const string GoalNote = "goal-note";
    public const string ProviderReset = "provider-reset";
    public const string ClaudeUsageBackfill = "claude-usage-backfill";
    public const string DriverSessionRegister = "driver-session-register";
    public const string DriverUsageRecord = "driver-usage-record";
    public const string GateCancel = "gate-cancel";
    public const string MainFix = "main-fix";
    public const string ObligationRebind = "obligation-rebind";
    public const string MultiRepositoryLandingRepair = "repair-multi-repository-landing";
    public const string GoalIsolation = "goal-isolation";
    public const string Progress = "progress";
    public const string Retry = "retry";
    public const string CancelDispatch = "cancel-dispatch";
    public const string Answer = "answer";
    public const string HumanInputDismiss = "human-input-dismiss";
    public const string VerifyManual = "verify-manual";
    public const string Adjudicate = "adjudicate";
    public const string AttributionResolve = "resolve-attribution";
    public const string ApprovePolicyChange = "approve-policy-change";
    public const string CriterionEvidenceMap = "criterion-evidence-map";
    public const string CriterionEvidenceRecord = "criterion-evidence-record";
    public const string CriterionEvidenceSupersede = "criterion-evidence-supersede";
    public const string CriterionEvidenceRepair = "criterion-evidence-repair";
    public const string CriterionEvidenceRephase = "criterion-evidence-rephase";
    public const string CriterionEvidenceBindPublication = "criterion-evidence-bind-publication";
    public const string LessonRecord = "lesson-record";
    public const string LessonRetire = "lesson-retire";
    public const string DirectiveRecord = "directive-record";
    public const string DirectiveRetire = "directive-retire";
    public const string DirectiveHandoff = "directive-handoff";
    public const string EscapeRecord = "escape-record";
    public const string ExperimentApplyFlag = "experiment-apply-flag";
    public const string ExperimentRevertFlag = "experiment-revert-flag";
    public const string ExperimentToggleFlag = "experiment-toggle-flag";
    public const string ExperimentDecide = "experiment-decide";
    public const string EpicOutcomeDefine = "epic-outcome-define";
    public const string EpicOutcomeRecord = "epic-outcome-record";
    public const string ExecutorSetSlots = "executor-set-slots";
    public const string ExecutorSetEnabled = "executor-set-enabled";
    public const string FocusedEvidenceSet = "focused-evidence-set";
}

public static class OperatorIntentScopes
{
    public const string Workspace = "@workspace";
}

public sealed record EpicOutcomeDefineOperatorIntentPayload(string EpicId, EpicOutcomeDefinition Definition);
public sealed record EpicOutcomeRecordOperatorIntentPayload(string EpicId, EpicOutcomeEvidence Evidence);
public sealed record ExecutorSetSlotsOperatorIntentPayload(string ExecutorId, int Slots);
public sealed record ExecutorSetEnabledOperatorIntentPayload(string ExecutorId, bool? Enabled);
public sealed record FocusedEvidenceSetOperatorIntentPayload(string? Mode, int? SampleEvery);
public sealed record ProviderResetOperatorIntentPayload(string BindingKey, DateTimeOffset ResetAt, string Rationale)
{
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal SubscriptionLimitEvidence.ProviderBindingKey? BindingIdentity { get; init; }
}
public sealed record ClaudeUsageBackfillOperatorIntentPayload(IReadOnlyList<ClaudeUsageBackfillFill> Fills);
public sealed record DriverUsageRecordOperatorIntentPayload(string AssociationId);
public sealed record ClaudeUsageBackfillFill(
    string GoalId, DateTimeOffset DispatchedAt, long InputTokens, long CachedInputTokens, long OutputTokens);
public sealed record GateCancelOperatorIntentPayload(string Reason, string? AttemptId);
public sealed record MainFixOperatorIntentPayload(string Commit, string Note);
public sealed record ObligationRebindOperatorIntentPayload(string OldClass, string NewClass, string Reason);

public enum OperatorActorKind
{
    Human = 1,
    Agent = 2
}

public enum OperatorAnswerTargetKind
{
    Clarification = 1,
    HumanInput = 2
}

public sealed record HumanInputDismissOperatorIntentPayload(string RequestId);

public enum OperatorEvidenceVerdict
{
    Passed = 1,
    Failed = 2
}

public sealed record AnswerOperatorIntentPayload(
    OperatorAnswerTargetKind TargetKind,
    string TargetId,
    string GoalId,
    string Text,
    OperatorActorKind ActorKind,
    IReadOnlyList<string>? EvidenceReferences = null,
    string? Precedent = null,
    string? RouteRole = null,
    string? RouteCause = null,
    PlannerBriefAmendmentDisposition? AmendmentDisposition = null,
    OperatorScopeGrant? ScopeGrant = null,
    OperatorCriterionOwnerMapping? CriterionOwnerMapping = null,
    IReadOnlyList<OperatorScopeGrant>? AdditionalScopeGrants = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OperatorEvidenceVerdict? Verdict = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OperatorScopeGrantAllListed? ScopeGrantAllListed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SupersedeReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorkingDirectory = null);

public sealed record OperatorScopeGrantAllListed(string Purpose);

public sealed record AdjudicateOperatorIntentPayload(
    string Shape,
    string Text,
    IReadOnlyList<string> EvidenceReferences,
    long ExpectedGoalStateVersion,
    string WorkingDirectory,
    string? Cause = null,
    string? Reversibility = null,
    string? Precedent = null,
    AdjudicationPreconditionFacts? Precondition = null,
    string? RulingText = null);

public sealed record AdjudicationPreconditionFacts(
    string TaskStatus,
    long? TaskDispatchedAtUtcTicks,
    long? TaskLatestRetryAtUtcTicks,
    string GoalStatus,
    string? GoalCandidateCommit);

public sealed record ApprovePolicyChangeOperatorIntentPayload(string CandidateSha, string Reason);

public sealed record ExperimentApplyFlagOperatorIntentPayload(string ExperimentId);
public sealed record ExperimentRevertFlagOperatorIntentPayload(string ExperimentId);
public sealed record ExperimentToggleFlagOperatorIntentPayload(string ExperimentId);
public sealed record ExperimentDecideOperatorIntentPayload(string ExperimentId, string Outcome, string Evidence, string Action);

public sealed record CancelDispatchOperatorIntentPayload(
    int ProcessId,
    DateTimeOffset ProcessStartedAt,
    string DispatchId,
    CompletionBuildEvidenceTarget? CompletionBuild = null);

// These payloads state an operator's attributed request. They do not mutate a
// goal until the conductor has durably applied the intent.
public sealed record CriterionEvidenceMappingOperatorIntentPayload(
    int CriterionIndex,
    int CriterionVersion,
    CriterionEvidenceOwner Owner,
    string RequiredScope,
    string FindingStableId,
    string CandidateSha);

public sealed record CriterionEvidenceReceiptOperatorIntentPayload(
    string ObligationId,
    CriterionEvidenceOwner Owner,
    string CandidateSha,
    string ReceiptId,
    string Scope,
    bool Passed,
    string Detail,
    CriterionPostLandingObservation? Observation = null);

public sealed record CriterionEvidenceRepairOperatorIntentPayload(
    string MalformedObligationId,
    int CriterionIndex,
    int CriterionVersion,
    CriterionEvidenceOwner Owner,
    string RequiredScope,
    string FindingStableId,
    string CandidateSha,
    string Reason);

public sealed record CriterionEvidenceSupersedeOperatorIntentPayload(string ObligationId, string Reason);

public sealed record CriterionEvidenceBindPublicationOperatorIntentPayload(string ObligationId, string Reason);

public sealed record CriterionEvidenceRephaseOperatorIntentPayload(
    string ObligationId,
    CriterionObservationKind ScopeKind,
    string Condition,
    string Target,
    string Reason);
