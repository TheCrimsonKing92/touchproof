using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum ConductorParallelAcceptanceAttemptOutcome
{
    Running,
    Passed,
    Failed,
    StaleCandidate,
    ProcessDied,
    CorruptArtifacts,
    Cancelled,
    BlockedBuildSlot,
    BlockedBuildLock,
    InfrastructureDeferred,
    GateEngineFault,
    LaunchFailed,
    Faulted,
    Reconciled,
    StructuralCoveragePermitUnavailable
}

internal enum WorkerRegistrationFaultDisposition
{
    None,
    BoundedRetry,
    Terminal
}

internal enum ProcessHandleFaultDisposition
{
    NotEnvironmental,
    BoundedRetry
}

internal sealed class RecordedAcceptanceFault(
    string message,
    string? originalType,
    string? originalStack,
    bool isProcessHandleFault) : InvalidOperationException(message)
{
    internal string? OriginalType { get; } = originalType;
    internal string? OriginalStack { get; } = originalStack;
    internal bool IsProcessHandleFault { get; } = isProcessHandleFault;
}

internal static class ParallelAcceptanceFaultCompletion
{
    private const int RetryCap = ConductorBatchLoop.ParallelAcceptanceTransientFailureCap;
    private const ConductorEscalationKind EscalationKind = ConductorEscalationKind.BackgroundAcceptanceFailed;

    internal static ConductorAdvanceResult Registration(
        ConductorDriver driver,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceAttempt attempt,
        string message)
    {
        var disposition = ConductorParallelAcceptanceAttemptCoordinator.ClassifyWorkerRegistrationFault(message);
        if (disposition == WorkerRegistrationFaultDisposition.BoundedRetry &&
            attempt.TransientFailureCount < RetryCap)
        {
            return ConductorBatchLoop.ParallelAcceptanceHeld(candidate, policy,
                $"Transient worker-process registration fault ({attempt.TransientFailureCount}/{RetryCap}); retry on next conduct tick. attempt={attempt.AttemptId}: {message}");
        }

        var reason = $"background acceptance worker-process registration fault: {message}";
        var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
            new(ParallelLandingAcceptanceEscalationCause.RegistrationFault, EscalationKind,
                AttemptId: attempt.AttemptId, RetryCount: attempt.TransientFailureCount,
                RetryCap: RetryCap, FaultDisposition: disposition.ToString()), reason).ToRecord();
        return driver.EscalateParallelLandingAcceptance(candidate, policy, reason, decision, EscalationKind);
    }

    internal static ConductorAdvanceResult WorkspaceProbe(
        ConductorDriver driver,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceAttempt attempt,
        string message)
    {
        var detail = ConductorDiagnosticText.BoundSingleLine(message);
        if (attempt.TransientFailureCount < RetryCap)
        {
            var notBefore = WorkspaceProbeFaultClassifier.NotBefore(
                attempt.CompletedAt ?? throw new InvalidOperationException("Terminal workspace-probe fault requires CompletedAt."),
                attempt.TransientFailureCount).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            return ConductorBatchLoop.ParallelAcceptanceHeld(candidate, policy,
                $"Transient workspace-probe timeout ({attempt.TransientFailureCount}/{RetryCap}); not_before={notBefore} attempt={attempt.AttemptId}: {detail}");
        }

        var reason = $"background acceptance workspace-probe timeout: {detail}";
        var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
            new(ParallelLandingAcceptanceEscalationCause.WorkspaceProbeFault, EscalationKind,
                AttemptId: attempt.AttemptId, RetryCount: attempt.TransientFailureCount, RetryCap: RetryCap),
            reason).ToRecord();
        return driver.EscalateParallelLandingAcceptance(candidate, policy, reason, decision, EscalationKind);
    }

    internal static ConductorAdvanceResult ProcessHandle(
        ConductorDriver driver,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceAttempt attempt,
        Exception fault)
    {
        if (ConductorParallelAcceptanceAttemptCoordinator.CanRegateProcessHandleFault(attempt))
        {
            return ConductorBatchLoop.ParallelAcceptanceHeld(candidate, policy, FormatReason(
                $"Transient process-handle fault ({attempt.TransientFailureCount}/{RetryCap}); " +
                $"retry on next conduct tick. attempt={attempt.AttemptId}: ", fault));
        }

        var reason = FormatReason("background acceptance process-handle fault: ", fault);
        var decision = ParallelLandingAcceptanceEscalationPolicy.Evaluate(
            new(ParallelLandingAcceptanceEscalationCause.ProcessHandleFault, EscalationKind,
                AttemptId: attempt.AttemptId, RetryCount: attempt.TransientFailureCount, RetryCap: RetryCap),
            reason).ToRecord();
        return driver.EscalateParallelLandingAcceptance(candidate, policy, reason, decision, EscalationKind);
    }

    internal static string FormatReason(string leadIn, Exception exception)
    {
        const string Unavailable = "<unavailable>";
        var recorded = exception as RecordedAcceptanceFault;
        var type = recorded is null ? exception.GetType().FullName ?? exception.GetType().Name
            : recorded.OriginalType ?? Unavailable;
        var firstFrame = (recorded is null ? exception.StackTrace : recorded.OriginalStack).AsSpan();
        var lineEnd = firstFrame.IndexOfAny('\r', '\n');
        if (lineEnd >= 0)
        {
            firstFrame = firstFrame[..lineEnd];
        }

        firstFrame = firstFrame.TrimStart();
        var parameters = firstFrame.IndexOf('(');
        var method = parameters > 3 && firstFrame.StartsWith("at ", StringComparison.Ordinal)
            ? firstFrame[3..parameters].TrimEnd().ToString()
            : Unavailable;
        return ConductorDiagnosticText.BoundSingleLine(
            $"{leadIn}{type} {method} {ConductorDiagnosticText.SanitizeReason(exception.Message)}");
    }
}

internal enum ConductorEvidenceAttemptOutcome
{
    Passed,
    Failed,
    Superseded,
    Faulted,
    Cancelled,
    LaunchFailed,
    BlockedBuildSlot,
    BlockedBuildLock,
    InfrastructureDeferred,
    GateEngineFault,
    CorruptArtifacts,
    Unknown,
    StructuralCoveragePermitUnavailable
}

internal enum ConductorEvidenceSupersessionCause
{
    RetryInvalidated,
    CandidateChanged,
    FindingRoundChanged,
    FocusedRequestChanged,
    GoalMovedOn,
    CoordinatorReplacement,
    OperatorRegate,
    ManifestChanged
}

internal enum ConductorParallelAcceptanceAttemptDecisionKind
{
    Started,
    Running,
    Completed,
    TerminalWithoutRun
}

internal enum AcceptanceBuildPermitWaitReason
{
    AllPermitsBusy,
    DesignatedPermitBusyWhileFree
}

internal enum AcceptanceStableSlotExhaustionPolicy
{
    Fail,
    DegradeToSerial
}

internal class AcceptanceArtifactWriterLeaseBusyException : Exception
{
    public AcceptanceArtifactWriterLeaseBusyException(string goalDirectory, string? observedAttemptId = null)
        : this(goalDirectory, observedAttemptId,
            observedAttemptId is null
                ? $"Acceptance artifact writer lease is held before a canonical attempt is observable in '{goalDirectory}'."
                : $"Acceptance artifact writer lease is held while observed attempt '{observedAttemptId}' is not live in '{goalDirectory}'.")
    {
    }

    protected AcceptanceArtifactWriterLeaseBusyException(string goalDirectory, string? observedAttemptId, string message)
        : base(message)
    {
        GoalDirectory = goalDirectory;
        ObservedAttemptId = observedAttemptId;
    }

    public string GoalDirectory { get; }

    public string? ObservedAttemptId { get; }
}

internal sealed record ConductorParallelAcceptanceAttempt(
    string AttemptId,
    string GoalId,
    string GoalPrefix,
    int SlotIndex,
    string? BranchHeadSha,
    string? MainHeadSha,
    DateTimeOffset StartedAt,
    DateTimeOffset LastHeartbeatAt,
    int OwnerProcessId,
    ConductorParallelAcceptanceAttemptOutcome Outcome,
    string StdoutPath,
    string StderrPath,
    string ExitCodePath,
    string HeartbeatPath,
    string ResultPath,
    string MetadataPath,
    string? ExecutionDirectory = null,
    string? PolicyName = null,
    IReadOnlyList<string>? ScopePaths = null,
    DateTimeOffset? CompletedAt = null,
    DateTimeOffset? ReconciledAt = null,
    string? Detail = null,
    int TransientFailureCount = 0,
    IReadOnlyList<string>? TestResultPaths = null,
    IReadOnlyList<string>? LeaseReceipts = null,
    int ReplayedLeaseReceiptCount = 0,
    string Kind = ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind,
    string? FocusedEvidenceRequest = null,
    int Ordinal = 0,
    long? MonotonicStartedTimestamp = null,
    long? MonotonicTimestampFrequency = null,
    string? ConductEventLogPath = null,
    string? SupersededBy = null,
    ConductorEvidenceSupersessionCause? SupersessionCause = null,
    AcceptanceBuildPermitWaitReason? BuildPermitWaitReason = null,
    string? FocusedEvidenceBatchId = null,
    IReadOnlyList<string>? FocusedEvidenceMemberRequests = null,
    string? FocusedEvidenceRequestDisposition = null,
    string? FindingRoundFingerprint = null,
    IReadOnlyList<FindingEvidenceRequestDisposition>? FocusedEvidenceRequestDispositions = null,
    string? FocusedEvidenceReceiptId = null,
    string? PolicyJson = null,
    AcceptanceStableSlotExhaustionPolicy? StableSlotExhaustionPolicy = null,
    string ExecutionProtocol = "out-of-process",
    // The conductor generation that started this attempt, and the one that later adopted it across a
    // renewal. Null means an attempt written before generation identity was recorded: unknown, not mine.
    int? ConductorGenerationId = null,
    int? AdoptedByGenerationId = null,
    bool FocusedEvidenceRunsBaselineArm = false,
    FocusedEvidenceRunResult? CandidateEvidenceBeforeBaseline = null,
    string? SupersedingMainHeadSha = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [property: JsonConverter(typeof(FindingEvidenceNegativeControlJsonConverter))]
    FindingEvidenceNegativeControl? FocusedEvidenceNegativeControl = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? FocusedEvidenceRevertPaths = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    FindingEvidenceMutation? FocusedEvidenceMutation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? FocusedEvidenceRepository = null)
{
    public int? BriefVersion { get; init; }

    internal SoloGateOutcomeProvenance? RecordedGateProvenance(string attemptId) =>
        AttemptId == attemptId && CompletedAt is not null ? GateProvenanceFor(Outcome) : null;

    internal SoloGateOutcomeProvenance? GateProvenanceFor(ConductorParallelAcceptanceAttemptOutcome outcome)
    {
        if (Kind != AcceptanceGateOutcomeLedger.GateKind ||
            outcome is not (ConductorParallelAcceptanceAttemptOutcome.Passed or ConductorParallelAcceptanceAttemptOutcome.Failed))
            return null;
        var launchMain = HolderCandidateKey?.Split(':') is [var goalId, _, var main] &&
            goalId == GoalId && main != "unknown-main" ? main : null;
        return new(StartedAt, launchMain, outcome.ToString());
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AcceptanceLaneWaitJsonConverter))]
    public IReadOnlyList<AcceptanceLaneWaitOccurrence>? LaneWaits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AcceptanceFailureTimelineJsonConverter))]
    public AcceptanceFailureTimeline? FailureTimeline { get; init; }
    public string? IntegrationBranch { get; init; }
    public string? StateDirectory { get; init; }
    public string? ProjectName { get; init; }
    public string? ReplayContextFingerprint { get; init; }
    public string? EffectiveManifestIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceDeveloperRoundLink? DeveloperRoundLink { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PreReviewEvidenceRelaunchProvenance? RelaunchProvenance { get; init; }
    // Invalidating landing authority does not turn a successful gate into a failed attempt.
    public DateTimeOffset? RegateRequestedAt { get; init; }
    public string? ReplayResultFingerprint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplayRejectedPriorAttemptId { get; init; }
    // Durable passed-result recovery can also reconstruct an early result that skipped verification.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplayRejectedVerifierResultRecorded { get; init; }
    public string? FocusedExecutionBasisIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FindingEvidenceOutcomeReason? FocusedEvidenceOutcomeReason { get; init; }
    public FindingEvidenceReceipt? OriginalFocusedReceipt { get; init; }
    public SourceRevertedCandidateObservation? PartialSourceRevertCandidate { get; init; }
    public DateTimeOffset? PartialSourceRevertRestorationCompletedAt { get; init; }
    public DateTimeOffset? ReplayLandedAt { get; init; }
    public DateTimeOffset? OwnerProcessStartedAt { get; init; }
    public string? OwnerExecutablePath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceVerifierAssemblyIdentity? VerifierAssemblyIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FindingEvidenceCandidateIdentity? CandidateIdentity { get; init; }
    public DateTimeOffset? InvalidatedAt { get; init; }
    public int HolderContractVersion { get; init; }
    // The candidate the durable holder lease and job were bound to at launch. Terminal persistence
    // rewrites the heads to the integrated candidate, which must not change the lease identity.
    public string? HolderCandidateKey { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FocusedEvidenceDeadlineCheckTimeoutSeconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FocusedEvidenceDeadlineGraceSeconds { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FocusedEvidenceDeadlineCleanupMarginSeconds { get; init; }

    internal bool RunsFocusedEvidenceBaselineArm => FocusedEvidenceRunsBaselineArm ||
        FocusedEvidenceBatchId?.EndsWith("-baseline-arm", StringComparison.Ordinal) == true;

    public string CandidateKey => $"{GoalId}:{BranchHeadSha ?? "unknown-branch"}:{MainHeadSha ?? "unknown-main"}";
}

internal sealed record ConductorFocusedEvidenceRequestContext(
    string FindingRoundFingerprint,
    string BatchId,
    IReadOnlyList<FindingEvidenceRequestDisposition> RequestDispositions,
    bool RunBaselineArm = false,
    FocusedEvidenceRunResult? CandidateEvidenceBeforeBaseline = null,
    FindingEvidenceNegativeControl? NegativeControl = null,
    IReadOnlyList<string>? RevertPaths = null, FindingEvidenceMutation? Mutation = null,
    string? ExecutionBasisIdentity = null, string? ReceiptId = null,
    KeyedRepositoryEvidenceTarget? RepositoryTarget = null,
    AcceptanceGateEngineSettings? ProjectResolutionSettings = null)
{
    internal AcceptanceGateEngineSettings? DeadlineEngineSettings { get; init; }
}

internal sealed record ConductorParallelAcceptanceAttemptDecision(
    ConductorParallelAcceptanceAttemptDecisionKind Kind,
    ConductorParallelAcceptanceAttempt Attempt,
    ConductorParallelAcceptanceRunResult? Run = null)
{
    public GateReceiptRepeatRunMeasurement? RepeatRunMeasurement { get; init; }

    public static ConductorParallelAcceptanceAttemptDecision Started(ConductorParallelAcceptanceAttempt attempt) =>
        new(ConductorParallelAcceptanceAttemptDecisionKind.Started, attempt);

    public static ConductorParallelAcceptanceAttemptDecision Running(ConductorParallelAcceptanceAttempt attempt) =>
        new(ConductorParallelAcceptanceAttemptDecisionKind.Running, attempt);

    public static ConductorParallelAcceptanceAttemptDecision Completed(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceRunResult run) =>
        new(ConductorParallelAcceptanceAttemptDecisionKind.Completed, attempt, run);

    public static ConductorParallelAcceptanceAttemptDecision Replayed(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceRunResult run) =>
        Completed(attempt, run) with { RepeatRunMeasurement = GateReceiptRepeatRunMeasurement.Zero(attempt.AttemptId) };

    public static ConductorParallelAcceptanceAttemptDecision TerminalWithoutRun(
        ConductorParallelAcceptanceAttempt attempt) =>
        new(ConductorParallelAcceptanceAttemptDecisionKind.TerminalWithoutRun, attempt);
}

internal sealed record ConductorParallelAcceptanceOwnedProcessLaunch(
    ConductorParallelAcceptanceAttempt Attempt,
    Action<int> ExecuteInCurrentProcess,
    DotnetBuildStorageRoot? BuildStorageRoot);

internal sealed record ConductorParallelAcceptanceOwnedProcessLaunchResult(
    int ProcessId, DateTimeOffset? StartedAt = null, string? ExecutablePath = null);

internal delegate ConductorParallelAcceptanceRunResult ConductorParallelAcceptanceRunAcceptance(
    ConductorParallelAcceptanceCandidate candidate,
    ConductorAutonomyPolicy policy,
    DotnetBuildEnvironmentLease? stableSlotLease,
    CancellationToken cancellationToken,
    AcceptanceRunExecutionOptions executionOptions);

internal delegate ConductorParallelAcceptanceRunResult? ConductorParallelAcceptanceTryRunPreSlot(
    ConductorParallelAcceptanceCandidate candidate,
    ConductorAutonomyPolicy policy);

internal sealed class ConductorParallelAcceptanceAttemptCompletionGateViolationException(string message)
    : InvalidOperationException(message);

internal sealed class ConductorParallelAcceptanceAttemptCompletionGateForTests
{
    internal const int Capacity = 2;

    private readonly object _gate = new();
    private readonly Dictionary<string, HeldAttempt> _heldAttempts = new(StringComparer.Ordinal);

    internal ConductorParallelAcceptanceAttemptCompletionGateForTests()
    {
        if (Capacity != ConductorBatchLoop.DefaultParallelAcceptanceCapacity)
        {
            throw new InvalidOperationException(
                $"The test completion gate capacity {Capacity} no longer matches the production parallel-acceptance capacity " +
                $"{ConductorBatchLoop.DefaultParallelAcceptanceCapacity}; widen the test gate deliberately with the production change.");
        }
    }

    internal int HeldCount
    {
        get
        {
            lock (_gate)
            {
                return _heldAttempts.Count;
            }
        }
    }

    internal Handle HoldForTests(ConductorParallelAcceptanceAttempt attempt, Action complete)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(complete);

        lock (_gate)
        {
            if (_heldAttempts.Count >= Capacity)
            {
                throw new ConductorParallelAcceptanceAttemptCompletionGateViolationException(
                    $"Test acceptance-attempt completion gate capacity {Capacity} is exhausted.");
            }

            if (_heldAttempts.ContainsKey(attempt.AttemptId))
            {
                throw new ConductorParallelAcceptanceAttemptCompletionGateViolationException(
                    $"Acceptance attempt '{attempt.AttemptId}' is already held by the test completion gate.");
            }

            _heldAttempts.Add(attempt.AttemptId, new HeldAttempt(attempt, complete));
            return new Handle(this, attempt);
        }
    }

    internal Handle RequiredHandleForTests(string goalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);

        lock (_gate)
        {
            var match = _heldAttempts.Values.SingleOrDefault(held =>
                string.Equals(held.Attempt.GoalId, goalId, StringComparison.Ordinal));
            return match is null
                ? throw new InvalidOperationException($"No held acceptance attempt exists for goal '{goalId}'.")
                : new Handle(this, match.Attempt);
        }
    }

    internal void CompleteAllForTests()
    {
        List<Exception>? failures = null;
        while (true)
        {
            string? attemptId;
            lock (_gate)
            {
                attemptId = _heldAttempts.Keys.FirstOrDefault();
            }

            if (attemptId is null)
            {
                break;
            }

            try
            {
                CompleteForTests(attemptId);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("One or more held test acceptance attempts failed during cleanup.", failures);
        }
    }

    private void CompleteForTests(string attemptId)
    {
        HeldAttempt held;
        lock (_gate)
        {
            if (!_heldAttempts.Remove(attemptId, out held!))
            {
                throw new InvalidOperationException(
                    $"Acceptance attempt '{attemptId}' is not held or has already completed.");
            }
        }

        held.Complete();
    }

    private sealed record HeldAttempt(ConductorParallelAcceptanceAttempt Attempt, Action Complete);

    internal sealed class Handle
    {
        private readonly ConductorParallelAcceptanceAttemptCompletionGateForTests _owner;

        internal Handle(
            ConductorParallelAcceptanceAttemptCompletionGateForTests owner,
            ConductorParallelAcceptanceAttempt attempt)
        {
            _owner = owner;
            Attempt = attempt;
        }

        internal ConductorParallelAcceptanceAttempt Attempt { get; }

        internal void CompleteForTests() => _owner.CompleteForTests(Attempt.AttemptId);
    }
}

internal sealed partial class ConductorParallelAcceptanceAttemptCoordinator
{
    internal const string OwnedProcessSubcommandName = "__acceptance-gate-attempt";
    internal const string GateDispatchKind = AcceptanceAttemptResultRecord.GateDispatchKind;
    internal const string PreReviewEvidenceDispatchKind = "pre-review-evidence";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly object MetadataWriteGate = new();
    internal string? ProjectHomeDirectory { get; set; }
    internal FocusedEvidenceDeadlineCaptureStep? DeadlineCapture { get; set; }
    private static readonly ConcurrentDictionary<int, HandleListLaunchedProcess> OwnedProcessDrains = new();
    internal const int RetainedAttemptCountPerGoal = 20;
    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(15);

    private readonly string _rootDirectory;
    private readonly string? _executionDirectory;
    private readonly string? _stateDirectory;
    private readonly string? _projectName;
    private readonly string _integrationBranch;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeProvider _timeProvider;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Func<ConductorParallelAcceptanceOwnedProcessLaunch, ConductorParallelAcceptanceOwnedProcessLaunchResult> _launchOwnedProcess;
    private readonly bool _runInline;
    private readonly ConductorParallelAcceptanceTryRunPreSlot? _tryRunPreSlot;
    private readonly Func<IDictionary<string, string?>>? _createGateToolEnvironmentForTests;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _recentHeartbeatGrace;
    private readonly Action<ConductorParallelAcceptanceAttempt, string>? _heartbeatWritten;
    private readonly ConductorParallelAcceptanceAttemptCompletionGateForTests? _attemptCompletionGateForTests;
    private readonly Action<ConductorParallelAcceptanceAttempt, string>? _cleanupObservedForTests;
    private readonly Action<ConductorParallelAcceptanceAttempt>? _resultPublishedForTests;
    private readonly Action? _attemptWriterLeaseAcquiringForTests;
    private readonly Func<ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceCandidate, DotnetBuildEnvironmentLease?> _acquireStableSlotLease;
    private readonly IReadOnlyDictionary<string, TextWriter>? _attemptLogWriters;
    private readonly TimeSpan _buildPermitBusyTimeout;
    private readonly Action<TimeSpan>? _buildPermitSleep;
    private readonly ConductEventLogWriter? _conductEventLogWriter;
    private readonly DotnetBuildStorageRoot? _buildStorageRoot;
    internal Func<string?>? GetMainFullVerificationRunId { get; set; }
    internal Action<Exception>? ReportAdmissionCensusFailure { get; set; }
    private readonly int _conductorGenerationId;
    private readonly Func<string, TimeSpan, IDisposable?> _tryAcquireAttemptWriterLease;
    private readonly Func<string, string, string?, CancellationToken, DotnetBuildEnvironmentLease> _acquireCohortStableSlotRound;
    private readonly Func<TimeSpan, CancellationToken, Task>? _cohortStableSlotRoundDelay;
    private readonly Func<ConductorParallelAcceptanceAttempt, SpawnTrackedProcessStatus> _classifyHolder;
    private readonly SettledAttemptCensusMemo _settledCensusMemo = new();
    private readonly LiveAcceptanceAttemptIndex _liveAttemptIndex;
    private readonly Action<string>? _attemptMetadataReadObserver;
    private readonly Action<string>? _attemptEnumerationObserver;
    private readonly Func<GoalId, WorkerBuildCapacitySnapshot>? _readPreReviewEvidenceCapacity;
    private readonly GateBuildSlotWait? _gateBuildSlotWait;
    private readonly (Assembly App, Assembly Infrastructure)? _verifierAssembliesForTests;
    private readonly Func<string, string[], GitCli.GitResult>? _candidateIdentityGitForTests;
    private readonly Action<string, PassedReceiptReplayVerdict>? _replayVerdictObservedForTests;
    private long _settledCensusSkipCount;
    internal long SettledCensusSkipCount => Interlocked.Read(ref _settledCensusSkipCount);

    internal ConductorParallelAcceptanceAttemptCoordinator(
        string rootDirectory, string integrationBranch,
        string? executionDirectory = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<int, bool>? isProcessAlive = null,
        Func<ConductorParallelAcceptanceOwnedProcessLaunch, ConductorParallelAcceptanceOwnedProcessLaunchResult>? launchOwnedProcess = null,
        bool runInline = false,
        ConductorParallelAcceptanceTryRunPreSlot? tryRunPreSlot = null,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? recentHeartbeatGrace = null,
        Action<ConductorParallelAcceptanceAttempt, string>? heartbeatWritten = null,
        ConductorParallelAcceptanceAttemptCompletionGateForTests? attemptCompletionGateForTests = null,
        Action<ConductorParallelAcceptanceAttempt, string>? cleanupObservedForTests = null,
        Func<ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceCandidate, DotnetBuildEnvironmentLease?>? acquireStableSlotLease = null,
        ConductEventLogWriter? conductEventLogWriter = null,
        TimeProvider? timeProvider = null,
        TimeSpan? buildPermitBusyTimeout = null,
        Action<TimeSpan>? buildPermitSleep = null,
        Action? attemptWriterLeaseAcquiringForTests = null,
        IReadOnlyDictionary<string, TextWriter>? attemptLogWriters = null,
        Action<ConductorParallelAcceptanceAttempt>? resultPublishedForTests = null,
        DotnetBuildStorageRoot? buildStorageRoot = null,
        // Retained for legacy artifacts; the holder lease binds the full conductor identity.
        int? conductorGenerationId = null,
        Func<string, TimeSpan, IDisposable?>? tryAcquireAttemptWriterLease = null,
        Func<string, string, string?, CancellationToken, DotnetBuildEnvironmentLease>? acquireCohortStableSlotRound = null,
        Func<TimeSpan, CancellationToken, Task>? cohortStableSlotRoundDelay = null,
        string? stateDirectory = null,
        string? projectName = null,
        Func<ConductorParallelAcceptanceAttempt, SpawnTrackedProcessStatus>? classifyHolder = null,
        AcceptanceHolderLease? holderLease = null,
        SpawnProcessIdentity? generationIdentity = null,
        Func<int, bool>? isHolderProcessAbsent = null,
        Func<DateTimeOffset?>? hostBootTime = null,
        Action<string>? attemptMetadataReadObserver = null,
        Func<GoalId, WorkerBuildCapacitySnapshot>? readPreReviewEvidenceCapacity = null,
        Func<IDictionary<string, string?>>? createGateToolEnvironmentForTests = null,
        GateBuildSlotWait? gateBuildSlotWait = null,
        (Assembly App, Assembly Infrastructure)? verifierAssembliesForTests = null,
        Func<string, string[], GitCli.GitResult>? candidateIdentityGitForTests = null,
        Action<string, PassedReceiptReplayVerdict>? replayVerdictObservedForTests = null,
        Action<string>? attemptEnumerationObserver = null)
    {
        if (runInline && attemptCompletionGateForTests is not null)
        {
            throw new ArgumentException(
                "The test completion gate can only hold attempts on the existing non-inline path.",
                nameof(attemptCompletionGateForTests));
        }

        _rootDirectory = rootDirectory;
        _liveAttemptIndex = new(rootDirectory);
        _attemptMetadataReadObserver = attemptMetadataReadObserver;
        _attemptEnumerationObserver = attemptEnumerationObserver;
        _readPreReviewEvidenceCapacity = readPreReviewEvidenceCapacity;
        _createGateToolEnvironmentForTests = createGateToolEnvironmentForTests;
        _verifierAssembliesForTests = verifierAssembliesForTests;
        _candidateIdentityGitForTests = candidateIdentityGitForTests;
        _replayVerdictObservedForTests = replayVerdictObservedForTests;
        _executionDirectory = executionDirectory;
        _stateDirectory = stateDirectory;
        _projectName = projectName;
        _integrationBranch = integrationBranch;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _utcNow = utcNow ?? _timeProvider.GetUtcNow;
        _isProcessAlive = isProcessAlive ?? IsProcessAlive;
        _isHolderProcessAbsent = isHolderProcessAbsent ?? AcceptanceHolderIdentity.IsProcessAbsent;
        _hostBootTime = hostBootTime ?? (() => null); // Production factories pass the real boot time.
        // An injected liveness probe models a process in existing in-process fixtures. Production
        // always uses the full recorded identity; new identity fixtures inject classification directly.
        _classifyHolder = classifyHolder ?? (isProcessAlive is not null
            ? attempt => isProcessAlive(attempt.OwnerProcessId)
                ? SpawnTrackedProcessStatus.LiveMatch : SpawnTrackedProcessStatus.DeadOrRecycled
            : attempt => AcceptanceHolderIdentity.Classify(attempt.OwnerProcessId,
                attempt.OwnerProcessStartedAt, attempt.OwnerExecutablePath));
        _launchOwnedProcess = launchOwnedProcess ?? LaunchExternalOwnedProcess;
        _runInline = runInline;
        _tryRunPreSlot = tryRunPreSlot;
        _heartbeatInterval = heartbeatInterval ?? DefaultHeartbeatInterval;
        _recentHeartbeatGrace = recentHeartbeatGrace ?? DispatchRecoveryPolicy.DefaultRecentHeartbeatGrace;
        _heartbeatWritten = heartbeatWritten;
        _attemptCompletionGateForTests = attemptCompletionGateForTests;
        _cleanupObservedForTests = cleanupObservedForTests;
        _resultPublishedForTests = resultPublishedForTests;
        _attemptWriterLeaseAcquiringForTests = attemptWriterLeaseAcquiringForTests;
        _acquireStableSlotLease = acquireStableSlotLease ?? AcquireAttemptStableSlotLease;
        _acquireCohortStableSlotRound = acquireCohortStableSlotRound ??
            ((identity, label, treeReference, token) => AcquireCohortStableSlotLease(identity, token, holderLabel: label, treeReference: treeReference));
        _cohortStableSlotRoundDelay = cohortStableSlotRoundDelay;
        _attemptLogWriters = attemptLogWriters;
        _conductEventLogWriter = conductEventLogWriter;
        // Only an explicit operation setting crosses the hermetic child boundary.
        // An absent setting retains the existing per-process default resolution.
        _buildStorageRoot = buildStorageRoot;
        _gateBuildSlotWait = gateBuildSlotWait ??
            (!runInline && launchOwnedProcess is null && attemptCompletionGateForTests is null &&
             acquireStableSlotLease is null && stateDirectory is not null && readPreReviewEvidenceCapacity is null
                ? new GateBuildSlotWait(
                    buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(),
                    _timeProvider, conductEventLogWriter, stateDirectory: stateDirectory)
                : null);
        _buildPermitBusyTimeout = buildPermitBusyTimeout ?? DotnetBuildEnvironmentManager.DefaultSlotBusyPollTimeout;
        _buildPermitSleep = buildPermitSleep;
        _conductorGenerationId = conductorGenerationId ?? Environment.ProcessId;
        _holderLease = holderLease;
        var usesOwnedChild = !_runInline && launchOwnedProcess is null && attemptCompletionGateForTests is null;
        _usesDurableHolderLease = holderLease is not null || usesOwnedChild;
        DeadlineCapture = usesOwnedChild ? new() : null;
        _generationIdentity = generationIdentity ?? AcceptanceHolderLease.CurrentGeneration();
        _tryAcquireAttemptWriterLease = tryAcquireAttemptWriterLease ??
            ((directory, wait) => StorageRetentionMaintenance.TryAcquireAttemptWriterLease(directory, wait));
    }

    internal ConductorParallelAcceptanceAttemptDecision Evaluate(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy = AcceptanceStableSlotExhaustionPolicy.Fail)
        => EvaluateCore(
            candidate,
            policy,
            runAcceptance,
            GateDispatchKind,
            focusedEvidenceRequest: null,
            requestContext: null,
            stableSlotExhaustionPolicy);

    internal IReadOnlyList<ConductorParallelAcceptanceAttempt> GetUnreconciledAttempts(
        IEnumerable<string> goalIds)
    {
        ArgumentNullException.ThrowIfNull(goalIds);

        var attempts = new List<ConductorParallelAcceptanceAttempt>();
        foreach (var goalId in goalIds.Distinct(StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(goalId);
            var directory = Path.Combine(_rootDirectory, goalId);
            if (!Directory.Exists(directory))
            {
                _settledCensusMemo.DropMissing(directory, []);
                continue;
            }

            // Materialize a complete enumeration before pruning. FileInfo metadata is
            // supplied by directory enumeration; keep that stamp even if evaluation rewrites it.
            _attemptEnumerationObserver?.Invoke(Path.GetFullPath(directory));
            var entries = new DirectoryInfo(directory).EnumerateFiles("*.attempt.json")
                .Select(file => (Path: file.FullName, LastWriteUtc: file.LastWriteTimeUtc, file.Length)).ToArray();
            _settledCensusMemo.DropMissing(directory, entries.Select(entry => entry.Path));
            foreach (var entry in entries)
            {
                var path = entry.Path;
                if (_settledCensusMemo.IsSettled(path, entry.LastWriteUtc, entry.Length))
                {
                    Interlocked.Increment(ref _settledCensusSkipCount);
                    continue;
                }
                _attemptMetadataReadObserver?.Invoke(path);
                var attempt = ReadCanonicalAttempt(path, goalId);
                if (!IsReconciled(attempt) || IsCapacityReservingAttempt(attempt))
                {
                    attempts.Add(attempt);
                }
                else if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
                {
                    _settledCensusMemo.Record(path, entry.LastWriteUtc, entry.Length);
                }
            }
        }

        return attempts
            .OrderBy(attempt => attempt.GoalId, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.StartedAt)
            .ThenBy(attempt => attempt.AttemptId, StringComparer.Ordinal)
            .ToArray();
    }

    private IReadOnlyList<ConductorParallelAcceptanceAttempt> GetIndexedUnreconciledAttempts()
    {
        if (!Directory.Exists(_rootDirectory)) return [];

        var snapshot = _liveAttemptIndex.Read();
        if (snapshot is not { Initialized: true }) return RebuildLiveAttemptIndex(snapshot);

        var attempts = new List<ConductorParallelAcceptanceAttempt>();
        var stale = new Dictionary<LiveAcceptanceAttemptIndex.Entry, LiveAcceptanceAttemptIndex.MetadataStamp?>();
        // Capacity checks can acquire the attempt writer lease and write metadata.
        // Run them outside the index mutex, which is innermost on metadata publication.
        foreach (var entry in snapshot.Entries)
        {
            var path = _liveAttemptIndex.GetMetadataPath(entry);
            var stamp = LiveAcceptanceAttemptIndex.ReadMetadataStamp(path);
            if (stamp is null)
            {
                stale.Add(entry, null);
                continue;
            }

            _attemptMetadataReadObserver?.Invoke(path);
            var attempt = TryReadAttemptFile(path);
            if (attempt is null)
            {
                if (LiveAcceptanceAttemptIndex.ReadMetadataStamp(path) is not null)
                    throw new InvalidDataException($"Acceptance attempt metadata '{path}' is unreadable.");
                stale.Add(entry, null);
                continue;
            }
            if (!string.Equals(attempt.GoalId, entry.GoalId, StringComparison.Ordinal) ||
                !string.Equals(attempt.AttemptId, entry.AttemptId, StringComparison.Ordinal))
                return RebuildLiveAttemptIndex(snapshot);

            if (!IsReconciled(attempt) || IsCapacityReservingAttempt(attempt))
                attempts.Add(attempt);
            else
                stale.Add(entry, stamp);
        }

        if (stale.Count > 0) _liveAttemptIndex.TryPrune(snapshot, stale);
        return attempts
            .OrderBy(attempt => attempt.GoalId, StringComparer.Ordinal)
            .ThenBy(attempt => attempt.StartedAt)
            .ThenBy(attempt => attempt.AttemptId, StringComparer.Ordinal)
            .ToArray();
    }

    private IReadOnlyList<ConductorParallelAcceptanceAttempt> RebuildLiveAttemptIndex(
        LiveAcceptanceAttemptIndex.Snapshot? observed)
    {
        _attemptEnumerationObserver?.Invoke(Path.GetFullPath(_rootDirectory));
        var attempts = GetUnreconciledAttempts(Directory.EnumerateDirectories(_rootDirectory)
            .Where(directory => !_liveAttemptIndex.IsRecoveryDirectory(directory))
            .Select(Path.GetFileName).OfType<string>());
        _liveAttemptIndex.TryRebuild(observed, attempts.Select(attempt =>
            new LiveAcceptanceAttemptIndex.Entry(attempt.GoalId, attempt.AttemptId)).ToArray());
        return attempts;
    }

    internal ConductorParallelAcceptanceAttemptDecision ObserveExistingAttempt(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(candidate);

        var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
        if (!string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Acceptance attempt identity changed at canonical metadata path '{attempt.MetadataPath}'.");
        }

        // Reconciled legacy entries are selected only for their independent settlement fence,
        // never for verdict replay. If settlement raced enumeration, the next census drops them.
        if (_usesDurableHolderLease && current.HolderContractVersion == 0 &&
            current.ExecutionProtocol == "out-of-process" && IsReconciled(current))
            return ConductorParallelAcceptanceAttemptDecision.Running(current);

        if (TryStopOverdueFocusedEvidence(current) is { } overdue)
            return overdue;

        if (current.HolderContractVersion == 1 && IsCapacityReservingAttempt(current))
        {
            var binding = AcceptanceHolderBinding.For(current);
            try
            {
                if (AcceptanceHolderLease.IsMissing(binding))
                    return ConductorParallelAcceptanceAttemptDecision.Running(current);
                if (current.OwnerProcessStartedAt is { } started && current.OwnerExecutablePath is { } image)
                    HolderLease.ValidateRecordedHolder(binding, new(current.OwnerProcessId, started, image));
                _ = HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(current.Kind));
            }
            catch (Exception ex) when (IsMissingHolderRead(ex, binding))
            {
                _ = MissingHolderReservesCapacity(current);
            }
            catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is { } fault)
            {
                RecordHolderHold(current, fault);
            }
            return ConductorParallelAcceptanceAttemptDecision.Running(current);
        }
        current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
        // A stale census selection can outlive its holder. Defer to the next census without replaying its verdict.
        if (IsReconciledMissingHolder(current))
            return ConductorParallelAcceptanceAttemptDecision.Running(current);

        if (current.SupersedingMainHeadSha is not null)
        {
            var superseded = TryCompleteSupersededAttempt(current, candidate);
            return superseded is { Kind: ConductorParallelAcceptanceAttemptDecisionKind.Completed }
                ? EnsureRepeatRunMeasurement(superseded)
                : superseded ?? ConductorParallelAcceptanceAttemptDecision.Running(current);
        }

        if (IsCapacityReservingInvalidatedAttempt(current))
        {
            return ConductorParallelAcceptanceAttemptDecision.Running(current);
        }

        if (IsReconciled(current))
        {
            if (IsTerminalWithoutRunOutcome(current.Outcome))
            {
                return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
            }

            throw new InvalidDataException(
                $"Acceptance attempt '{current.AttemptId}' was selected for observation after reconciliation.");
        }

        if (IsTerminalWithoutRunOutcome(current.Outcome))
        {
            return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
        }

        var decision = TryCompleteRunningAttempt(current, candidate) ??
            ConductorParallelAcceptanceAttemptDecision.Running(current);
        return decision with
        {
            Attempt = decision.Attempt with { MetadataPath = current.MetadataPath }
        };
    }

    private ConductorParallelAcceptanceAttemptDecision? TryStopOverdueFocusedEvidence(
        ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.Kind != PreReviewEvidenceDispatchKind || attempt.HolderContractVersion != 1 ||
            attempt.ExecutionProtocol != "out-of-process" || IsReconciled(attempt))
            return null;

        var now = _utcNow();
        var cancellationRecorded = FocusedEvidenceAttemptDeadline.IsOverdueCancellation(attempt);
        if (!cancellationRecorded && FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(attempt),
                new FocusedEvidenceAttemptTransitions.DeadlineReached(), now).Result != FocusedEvidenceAttemptTransitions.Result.Applied)
            return null;
        if (HasPublishedFocusedEvidence(attempt))
            return null;
        // Without the holder file, unfinished cancellation publication must keep fencing capacity.
        if (cancellationRecorded && AcceptanceHolderLease.IsMissing(AcceptanceHolderBinding.For(attempt)))
            return null;

        if (!cancellationRecorded)
        {
            var binding = AcceptanceHolderBinding.For(attempt);
            try
            {
                var lease = HolderLease;
                var identity = attempt.OwnerProcessStartedAt is { } started && attempt.OwnerExecutablePath is { } image
                    ? new SpawnProcessIdentity(attempt.OwnerProcessId, started, image)
                    : null;
                if (identity is not null) lease.ValidateRecordedHolder(binding, identity);
                if (HasPublishedFocusedEvidence(attempt) ||
                    !lease.Cancel(binding, _generationIdentity, FocusedEvidenceAttemptDeadline.OverdueDetailPrefix, identity))
                    return null;
                // Cancel also succeeds for a lease already settled by another path.
                var settled = lease.Read(binding);
                if (settled.Phase != "Cancelled" ||
                    settled.Receipts.LastOrDefault()?.Reason.StartsWith(
                        FocusedEvidenceAttemptDeadline.OverdueDetailPrefix + ":", StringComparison.Ordinal) != true)
                    return null;
            }
            catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is { } fault)
            {
                RecordHolderHold(attempt, fault);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordHolderHold(attempt, $"holder-lease-unavailable:{ex.GetType().Name}");
                return null;
            }
        }

        // The child owns its writer lease while running. Cancel and settle the job before
        // acquiring the writer so that a stopped holder can no longer publish artifacts.
        using var writer = _tryAcquireAttemptWriterLease(Path.GetDirectoryName(attempt.MetadataPath)!, TimeSpan.Zero);
        if (writer is null)
            return ConductorParallelAcceptanceAttemptDecision.Running(attempt);

        lock (MetadataWriteGate)
        {
            var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
            if (current.AttemptId != attempt.AttemptId || IsReconciled(current) || HasPublishedFocusedEvidence(current))
                return null;

            var decision = FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                new FocusedEvidenceAttemptTransitions.DeadlineReached(), now);
            if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Applied)
            {
                current = decision.State.Attempt!;
                WriteAttemptFile(current);
            }
            if (!FocusedEvidenceAttemptDeadline.IsOverdueCancellation(current))
                return null;

            // Also finishes the exit artifact if a preceding observer wrote the metadata and stopped here.
            File.WriteAllText(current.ExitCodePath, "1");
            return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
        }
    }

    private static bool HasPublishedFocusedEvidence(ConductorParallelAcceptanceAttempt attempt) =>
        File.Exists(attempt.ResultPath) || File.Exists(attempt.ExitCodePath);

    internal DotnetBuildEnvironmentLease AcquireCohortStableSlotLease(
        string cohortId,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        string? holderLabel = null,
        BuildSlotRequesterKind requesterKind = BuildSlotRequesterKind.Cohort,
        string? treeReference = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cohortId);
        var claimant = new BuildPermitClaimant("gate:" + (holderLabel ?? cohortId),
            BuildPermitClaimantKind.Gate, Environment.ProcessId, OwnerBound: false);
        var lease = DotnetBuildEnvironmentManager.AcquireFirstAvailableStableSlotExecutionLock(
            timeout ?? DotnetBuildEnvironmentManager.DefaultSlotBusyPollTimeout,
            cancellationToken: cancellationToken,
            slotCount: DotnetBuildEnvironmentManager.StableSlotCount,
            storageRoot: _buildStorageRoot,
            holderLabel: holderLabel,
            claimant: claimant,
            slotWait: BuildSlotWaitConductEvents.CreateObservation(_conductEventLogWriter, null, requesterKind, claimant.Key),
            treeReference: treeReference);
        Console.WriteLine(
            $"ACCEPTANCE_LEASE_ACQUIRE cohort={cohortId} permit=acceptance-{lease.Environment.BuildPermitIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} holderPid={Environment.ProcessId}");
        return lease;
    }

    internal DotnetBuildEnvironmentLease? AcquireCohortStableSlotLeaseInRounds(
        string cohortId, string holderLabel, int roundCount, CancellationToken cancellationToken, string? treeReference = null) =>
        new CohortStableSlotAcquisitionRounds(roundCount, _cohortStableSlotRoundDelay,
            _buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(), _timeProvider).Acquire(
            cohortId, token => _acquireCohortStableSlotRound(cohortId, holderLabel, treeReference, token), cancellationToken);

    internal (ConductorParallelAcceptanceAttemptDecision? Attempt, ConductorAdvanceOutcome.Held? Hold) EvaluatePreReviewLaunch(
        Goal goal,
        PreReviewEvidenceContext context,
        ConductorAutonomyPolicy policy,
        GoalLifecycleState fromState,
        Func<Goal, AcceptanceGateEngineSettings> getSettings,
        Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult> runFocusedEvidence,
        Func<string, string, ConductorAdvanceOutcome.Held> refusalHold)
    {
        var (candidate, requestContext) = ConductorTickStepLedger.MeasureWalkSubstep("candidate-evidence-launch-context-read",
            () => FocusedEvidenceAttemptDeadline.CreatePreReviewRequest(goal, context, policy, getSettings));
        try
        {
            return (EvaluateFocusedEvidence(candidate, policy, context.FocusedRequest!, runFocusedEvidence, requestContext), null);
        }
        catch (FocusedEvidenceDeadlineCapturePendingException ex) when
            (ex.Decision.Effect == FocusedEvidenceAttemptTransitions.Effect.HoldCapture)
        {
            var decision = new PolicyDecisionRecord("pre-review-evidence-launch", "Hold", 0,
                FocusedEvidenceDeadlineCapturePendingException.ReasonCode, ex.Decision.Detail!,
                [new("goalId", goal.Id.Value), new("candidateSha", context.CandidateSha!)]);
            return (null, new ConductorAdvanceOutcome.Held(fromState, decision.Reason) { Decision = decision, WakeCondition = ex.WakeCondition });
        }
        catch (Exception ex) when (ex is AcceptanceArtifactWriterLeaseBusyException or PreReviewEvidenceBuildSlotsBusyException)
        {
            var condition = ex is PreReviewEvidenceBuildSlotsBusyException ? "build-slots-busy" : "writer-busy";
            return (null, refusalHold(condition, FocusedEvidenceLaunchRefusal.Describe(ex, "pre-review evidence")));
        }
    }

    internal ConductorParallelAcceptanceAttemptDecision EvaluateFocusedEvidence(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        string request,
        Func<Goal, string, DotnetBuildEnvironmentLease?, CancellationToken, FocusedEvidenceRunResult> runFocusedEvidence,
        ConductorFocusedEvidenceRequestContext? requestContext = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request);
        ArgumentNullException.ThrowIfNull(runFocusedEvidence);
        var decision = EvaluateCore(
            candidate,
            policy,
            (attemptCandidate, _, lease, cancellationToken, _) => ConductorParallelAcceptanceRunResult.Focused(
                attemptCandidate,
                runFocusedEvidence.Target is SourceRevertFocusedRunner scoped
                    ? scoped.RunWithContinuation(attemptCandidate.Goal, request, lease, cancellationToken,
                        CreateSourceRevertContinuation(ReadCanonicalAttempt(TryReadLatest(candidate.Goal.Id.Value)!.MetadataPath,
                            candidate.Goal.Id.Value), candidate, requestContext?.RunBaselineArm ?? false))
                    : runFocusedEvidence(attemptCandidate.Goal, request, lease, cancellationToken)),
            PreReviewEvidenceDispatchKind,
            request,
            requestContext,
            AcceptanceStableSlotExhaustionPolicy.Fail);
        DeadlineCapture?.Discard(candidate.Goal.Id);
        return decision;
    }

    private ConductorParallelAcceptanceAttemptDecision EvaluateCore(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy)
    {
        var current = TryReadLatest(candidate.Goal.Id.Value);
        if (current is not null && TryStopOverdueFocusedEvidence(current) is { } overdue)
        {
            if (overdue.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Running)
                return overdue;
            current = overdue.Attempt;
        }
        if (current is not null && (IsLiveInvalidatedAttempt(current) || IsLiveAttempt(current)))
        {
            return ConductorParallelAcceptanceAttemptDecision.Running(current);
        }

        // Before any path that can reach Launch: an attempt left running by a dead generation whose gate
        // child is still alive is adopted, not replaced. Its verdict is applied from artifacts by the
        // existing completion path once the child publishes them, so the retry budget is charged once.
        if (current is not null &&
            MatchesCandidate(current, candidate, dispatchKind, focusedEvidenceRequest, requestContext) &&
            TryAdoptOrphanAttempt(current) is { } adopted)
        {
            return ConductorParallelAcceptanceAttemptDecision.Running(adopted);
        }

        if (current is not null &&
            (current.HolderContractVersion == 1 || _usesDurableHolderLease && IsReconciled(current)) &&
            IsCapacityReservingAttempt(current))
            return ConductorParallelAcceptanceAttemptDecision.Running(current);

        _attemptWriterLeaseAcquiringForTests?.Invoke();
        var goalDirectory = Path.Combine(_rootDirectory, candidate.Goal.Id.Value);
        using var artifactLease = _tryAcquireAttemptWriterLease(goalDirectory, TimeSpan.Zero);
        if (artifactLease is null)
        {
            current = TryReadLatest(candidate.Goal.Id.Value);
            if (current is not null && (IsLiveInvalidatedAttempt(current) || IsLiveAttempt(current)))
            {
                return ConductorParallelAcceptanceAttemptDecision.Running(current);
            }

            throw new AcceptanceArtifactWriterLeaseBusyException(goalDirectory, current?.AttemptId);
        }

        current = TryReadLatest(candidate.Goal.Id.Value);
        if (current is not null && IsLiveInvalidatedAttempt(current))
        {
            return ConductorParallelAcceptanceAttemptDecision.Running(current);
        }

        if (dispatchKind == GateDispatchKind && candidate.Goal.Status != GoalStatus.Verified &&
            (current is null || !IsLiveAttempt(current)))
            _gateBuildSlotWait?.Release(candidate.Goal.Id);

        PreReviewEvidenceRelaunchProvenance? relaunchProvenance = null;
        (string PriorAttemptId, PassedReceiptReplayVerdict.Rejection Failure)? replayRejection = null;
        if (current is not null && IsReconciled(current))
        {
            if (TryHoldRefusedCarryRelaunch(
                    current, candidate, policy, dispatchKind,
                    out var refusedCarryDecision))
                return refusedCarryDecision;

            if (TryReusePassedReconciledAttempt(current, candidate, dispatchKind, focusedEvidenceRequest, requestContext,
                    out var replayFailure) is { } reused)
                return reused;
            if (replayFailure is not null)
                replayRejection = (current.AttemptId, replayFailure);

            if (current.RegateRequestedAt is not null ||
                current.Outcome == ConductorParallelAcceptanceAttemptOutcome.StaleCandidate &&
                current.SupersessionCause is not null)
            {
                HoldGateForBuildSlot(candidate, dispatchKind, stableSlotExhaustionPolicy);
                var successor = CreateLaunchAttempt(
                    candidate,
                    policy,
                    dispatchKind,
                    focusedEvidenceRequest,
                    requestContext,
                    stableSlotExhaustionPolicy,
                    BuildRelaunchProvenance(current, candidate, dispatchKind, focusedEvidenceRequest,
                        requestContext, PreReviewEvidenceRelaunchTrigger.RegateSupersession, out _),
                    supersededAttempt: current);
                return Launch(
                    candidate,
                    policy,
                    runAcceptance,
                    dispatchKind,
                    focusedEvidenceRequest,
                    requestContext,
                    stableSlotExhaustionPolicy,
                    successor,
                    replayRejection: replayRejection);
            }

            if (RetainedFailedFocusedEvidenceReader.TryRead(current, candidate, dispatchKind, focusedEvidenceRequest,
                    requestContext, out var reuseRefusal) is { } retained)
                return retained;

            relaunchProvenance = BuildRelaunchProvenance(current, candidate, dispatchKind, focusedEvidenceRequest,
                requestContext, IsTerminalWithoutRunOutcome(current.Outcome)
                    ? PreReviewEvidenceRelaunchTrigger.DidNotRunRetry
                    : PreReviewEvidenceRelaunchTrigger.ReconciledFallthrough, out var priorEvidence) is { } built
                ? built with { ReuseRefusal = reuseRefusal.ToWireValue() }
                : null;
            if (priorEvidence is not null && relaunchProvenance is { } proposed &&
                IdenticalEvidenceRelaunchGuard.ShouldRefuse(current.RelaunchProvenance, proposed, candidate.Goal))
            {
                // A distinct logical attempt lets normal reconciliation charge this run once, even after restart.
                var run = ConductorParallelAcceptanceRunResult.Focused(candidate, priorEvidence with
                {
                    Summary = $"evidence_source_attempt={current.AttemptId}; {priorEvidence.Summary}"
                });
                var artifact = ToArtifact(run);
                var reuse = CreateAttempt(candidate, policy, dispatchKind, focusedEvidenceRequest, requestContext,
                    stableSlotExhaustionPolicy, proposed) with
                {
                    // Reuse completes here, so no child will ever publish a holder lease.
                    ExecutionProtocol = "in-process",
                    HolderContractVersion = 0,
                    HolderCandidateKey = null,
                    Outcome = current.Outcome,
                    CompletedAt = _utcNow(),
                    Detail = $"identical-relaunch-reused prior_attempt={current.AttemptId}",
                    TestResultPaths = ResultTestPaths(run),
                    ReplayResultFingerprint = HashReplayResult(JsonSerializer.Serialize(artifact, JsonOptions))
                };
                WriteResult(reuse.ResultPath, artifact);
                _conductEventLogWriter?.AppendRequired(IdenticalEvidenceRelaunchGuard.RefusalReason, current.GoalId,
                    $"IDENTICAL_RELAUNCH_REFUSED goal={current.GoalId} prior_attempt={current.AttemptId} " +
                    $"reuse_attempt={reuse.AttemptId} head={candidate.BranchHeadSha} request={focusedEvidenceRequest} " +
                    $"prior_result_class={proposed.PriorResultClass.ToWireValue()} trigger={proposed.Trigger.ToWireValue()}",
                    reuse.CompletedAt, $"evidence:{reuse.AttemptId}:identical-relaunch-refused");
                Persist(reuse);
                return ConductorParallelAcceptanceAttemptDecision.Completed(reuse, run);
            }

            current = null;
        }

        if (current is not null && IsTerminalWithoutRunOutcome(current.Outcome))
        {
            if (!MatchesCandidate(current, candidate, dispatchKind, focusedEvidenceRequest, requestContext))
            {
                return ReplaceStaleAttempt(
                    current,
                    candidate,
                    policy,
                    runAcceptance,
                    dispatchKind,
                    focusedEvidenceRequest,
                    requestContext,
                    stableSlotExhaustionPolicy);
            }

            return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
        }

        if (current is not null && !IsReconciled(current))
        {
            var terminal = TryCompleteRunningAttempt(current, candidate);
            if (terminal?.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Running)
                return terminal;

            if (terminal is { Run: not null })
            {
                if (!MatchesCandidate(terminal.Attempt, candidate, dispatchKind, focusedEvidenceRequest, requestContext))
                {
                    return ReplaceStaleAttempt(
                        terminal.Attempt,
                        candidate,
                        policy,
                        runAcceptance,
                        dispatchKind,
                        focusedEvidenceRequest,
                        requestContext,
                        stableSlotExhaustionPolicy);
                }

                return terminal;
            }

            if (terminal is not null)
            {
                if (!MatchesCandidate(terminal.Attempt, candidate, dispatchKind, focusedEvidenceRequest, requestContext))
                {
                    return ReplaceStaleAttempt(
                        terminal.Attempt,
                        candidate,
                        policy,
                        runAcceptance,
                        dispatchKind,
                        focusedEvidenceRequest,
                        requestContext,
                        stableSlotExhaustionPolicy);
                }

                return terminal;
            }

            return ConductorParallelAcceptanceAttemptDecision.Running(current);
        }

        return Launch(
            candidate,
            policy,
            runAcceptance,
            dispatchKind,
            focusedEvidenceRequest,
            requestContext,
            stableSlotExhaustionPolicy,
            relaunchProvenance: relaunchProvenance,
            replayRejection: replayRejection);
    }

    private static bool MatchesCandidate(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext) =>
        string.Equals(attempt.CandidateKey, candidate.CandidateKey, StringComparison.Ordinal) &&
        string.Equals(
            string.IsNullOrWhiteSpace(attempt.Kind) ? GateDispatchKind : attempt.Kind,
            dispatchKind,
            StringComparison.Ordinal) &&
        SameFocusedEvidenceRequest(attempt, focusedEvidenceRequest, requestContext) &&
        string.Equals(
            attempt.FindingRoundFingerprint,
            requestContext?.FindingRoundFingerprint,
            StringComparison.Ordinal);

    private ConductorParallelAcceptanceAttemptDecision ReplaceStaleAttempt(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy)
    {
        var cause = SupersessionCauseFor(
            attempt, candidate, dispatchKind, focusedEvidenceRequest, requestContext);
        var provenance = BuildRelaunchProvenance(attempt, candidate, dispatchKind, focusedEvidenceRequest,
            requestContext, IsTerminalWithoutRunOutcome(attempt.Outcome)
                ? PreReviewEvidenceRelaunchTrigger.TerminalWithoutRunReplaced
                : PreReviewEvidenceRelaunchTrigger.StaleReplaced, out _);
        MarkStale(attempt, cause);
        if (!string.Equals(dispatchKind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal))
        {
            return Launch(
                candidate,
                policy,
                runAcceptance,
                dispatchKind,
                focusedEvidenceRequest,
                requestContext,
                stableSlotExhaustionPolicy);
        }

        ConductorParallelAcceptanceAttempt successor;
        using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-attempt-create"))
        {
            successor = CreateAttempt(candidate, policy, dispatchKind, focusedEvidenceRequest, requestContext,
                stableSlotExhaustionPolicy, provenance);
            CompleteSupersession(attempt, successor);
        }
        return Launch(
            candidate,
            policy,
            runAcceptance,
            dispatchKind,
            focusedEvidenceRequest,
            requestContext,
            stableSlotExhaustionPolicy,
            successor);
    }

    private static bool SameFocusedEvidenceRequest(
        ConductorParallelAcceptanceAttempt attempt,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext) =>
        string.Equals(attempt.FocusedEvidenceRequest, focusedEvidenceRequest, StringComparison.Ordinal) &&
        attempt.FocusedEvidenceNegativeControl == requestContext?.NegativeControl &&
        FindingEvidenceRevertPaths.SamePaths(attempt.FocusedEvidenceRevertPaths, requestContext?.RevertPaths) &&
        FindingEvidenceMutation.Same(attempt.FocusedEvidenceMutation, requestContext?.Mutation) &&
        string.Equals(attempt.FocusedEvidenceRepository, requestContext?.RepositoryTarget?.Key, StringComparison.Ordinal) &&
        string.Equals(attempt.FocusedExecutionBasisIdentity, requestContext?.ExecutionBasisIdentity, StringComparison.Ordinal);

    private PreReviewEvidenceRelaunchProvenance? BuildRelaunchProvenance(
        ConductorParallelAcceptanceAttempt prior,
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        PreReviewEvidenceRelaunchTrigger trigger,
        out FocusedEvidenceRunResult? evidence)
    {
        evidence = null;
        if (!string.Equals(dispatchKind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal))
            return null;

        try
        {
            var artifact = JsonSerializer.Deserialize<ConductorParallelAcceptanceRunArtifact>(
                ReadAllTextSharedWithRetry(prior.ResultPath), JsonOptions);
            if (artifact is { Kind: "focused-evidence", FocusedEvidence: { Checks: not null } result } &&
                string.Equals(artifact.BranchHeadSha, prior.BranchHeadSha, StringComparison.Ordinal) &&
                string.Equals(result.Request, prior.FocusedEvidenceRequest, StringComparison.Ordinal) &&
                (prior.ReplayResultFingerprint is null ||
                    HashReplayResult(JsonSerializer.Serialize(artifact, JsonOptions)) == prior.ReplayResultFingerprint))
                evidence = result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Provenance must not turn an unreadable predecessor artifact into a launch failure.
        }

        return new PreReviewEvidenceRelaunchProvenance(prior.AttemptId, prior.Outcome, prior.BranchHeadSha,
            !string.IsNullOrWhiteSpace(prior.BranchHeadSha) && !string.IsNullOrWhiteSpace(candidate.BranchHeadSha) &&
                string.Equals(prior.BranchHeadSha, candidate.BranchHeadSha, StringComparison.OrdinalIgnoreCase),
            SameFocusedEvidenceRequest(prior, focusedEvidenceRequest, requestContext) &&
                prior.RunsFocusedEvidenceBaselineArm == (requestContext?.RunBaselineArm ?? false), trigger,
            PreReviewEvidenceRelaunchProvenance.Classify(prior, evidence, IsTerminalWithoutRunOutcome(prior.Outcome)));
    }

    private static ConductorEvidenceSupersessionCause SupersessionCauseFor(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext)
    {
        if (!string.Equals(attempt.CandidateKey, candidate.CandidateKey, StringComparison.Ordinal))
        {
            return ConductorEvidenceSupersessionCause.CandidateChanged;
        }

        if (!SameFocusedEvidenceRequest(attempt, focusedEvidenceRequest, requestContext))
        {
            return ConductorEvidenceSupersessionCause.FocusedRequestChanged;
        }

        if (!string.Equals(
                attempt.FindingRoundFingerprint,
                requestContext?.FindingRoundFingerprint,
                StringComparison.Ordinal))
        {
            return ConductorEvidenceSupersessionCause.FindingRoundChanged;
        }

        return !string.Equals(attempt.Kind, dispatchKind, StringComparison.Ordinal)
            ? ConductorEvidenceSupersessionCause.GoalMovedOn
            : ConductorEvidenceSupersessionCause.CoordinatorReplacement;
    }

    internal void MarkReconciled(ConductorParallelAcceptanceAttempt attempt)
    {
        ConductorParallelAcceptanceAttempt current;
        lock (MetadataWriteGate)
        {
            current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
            if (!string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Acceptance attempt identity changed at canonical metadata path '{attempt.MetadataPath}'.");
            }
            var decision = FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                new FocusedEvidenceAttemptTransitions.OwningTick(), _utcNow());
            if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Replay)
                return;
            if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Rejected)
                throw new InvalidOperationException($"Cannot reconcile running focused-evidence attempt '{current.AttemptId}'.");
            WriteAttemptFile(decision.State.Attempt!);
        }
        if (current.Kind == PreReviewEvidenceDispatchKind && OwnsEvidencePermitTicket &&
            current.Outcome != ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot)
        {
            FocusedEvidencePermitTicket.Remove(
                _buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(),
                _timeProvider, new GoalId(current.GoalId));
        }
    }

    private bool OwnsEvidencePermitTicket =>
        _acquireStableSlotLease == (Func<ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceCandidate, DotnetBuildEnvironmentLease?>)AcquireAttemptStableSlotLease &&
        (_runInline || _launchOwnedProcess == (Func<ConductorParallelAcceptanceOwnedProcessLaunch, ConductorParallelAcceptanceOwnedProcessLaunchResult>)LaunchExternalOwnedProcess);

    internal bool RecordFocusedEvidenceRequestDispositions(
        ConductorParallelAcceptanceAttempt attempt,
        string findingRoundFingerprint,
        string receiptId,
        IReadOnlyList<FindingEvidenceRequestDisposition> dispositions)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentException.ThrowIfNullOrWhiteSpace(findingRoundFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentNullException.ThrowIfNull(dispositions);

        ConductorParallelAcceptanceAttempt updated;
        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath) ?? attempt;
            if (!string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal) ||
                !string.Equals(current.FindingRoundFingerprint, findingRoundFingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            updated = current with
            {
                FocusedEvidenceRequestDispositions = dispositions.ToArray(),
                FocusedEvidenceReceiptId = receiptId,
                LastHeartbeatAt = _utcNow()
            };
            WriteAttemptFile(updated);
        }

        if (_conductEventLogWriter is null)
        {
            return true;
        }

        var allRecorded = true;
        foreach (var disposition in dispositions)
        {
            allRecorded &= _conductEventLogWriter.AppendRequired(new ConductEvidenceLifecycleEvent(
                _utcNow(),
                "EVIDENCE_REQUEST_DISPOSITION",
                updated.GoalId,
                updated.GoalId,
                updated.AttemptId,
                updated.Ordinal,
                $"evidence:{updated.AttemptId}:request:{disposition.FindingStableId}:{disposition.Disposition}",
                CandidateSha: updated.BranchHeadSha,
                Policy: updated.PolicyName,
                BatchId: updated.FocusedEvidenceBatchId,
                MemberRequests: updated.FocusedEvidenceMemberRequests,
                RequestDisposition: disposition.Disposition,
                FindingRoundFingerprint: findingRoundFingerprint,
                FindingStableId: disposition.FindingStableId,
                RequestIdentity: disposition.RequestIdentity,
                ReceiptId: receiptId,
                RequestDispositions: [disposition]));
        }

        return allRecorded;
    }

    internal bool InvalidateCurrent(string goalId, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var id = new GoalId(goalId);
        DeadlineCapture?.Discard(id);
        _gateBuildSlotWait?.Release(id);
        lock (MetadataWriteGate)
        {
            var current = TryReadLatest(goalId);
            if (current is null || IsReconciled(current))
            {
                return false;
            }

            return MarkStaleUnderLock(
                current,
                reason.Trim(),
                ConductorEvidenceSupersessionCause.RetryInvalidated);
        }
    }

    internal bool TryGetLiveInvalidatedAttempt(
        string goalId,
        out ConductorParallelAcceptanceAttempt attempt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);

        var current = TryReadLatest(goalId);
        if (current is not null && IsLiveInvalidatedAttempt(current))
        {
            attempt = current;
            return true;
        }

        attempt = null!;
        return false;
    }

    internal bool HasLiveAttempt(string goalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goalId);

        var attempt = TryReadLatest(goalId);
        return attempt is not null && IsLiveAttempt(attempt);
    }

    internal void WithLiveInvalidatedOwner(
        ConductorParallelAcceptanceAttempt observed,
        Action<ConductorParallelAcceptanceAttempt> action)
    {
        lock (MetadataWriteGate)
        {
            var current = TryReadLatest(observed.GoalId);
            if (current is null || current.AttemptId != observed.AttemptId ||
                current.OwnerProcessId != observed.OwnerProcessId ||
                current.OwnerProcessStartedAt != observed.OwnerProcessStartedAt ||
                !string.Equals(current.OwnerExecutablePath, observed.OwnerExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                !IsLiveInvalidatedAttempt(current)) return;
            action(current);
        }
    }

    internal IReadOnlyList<ConductorParallelAcceptanceAttempt> GetCapacityReservingAttempts(IEnumerable<string> goalIds) =>
        GetUnreconciledAttempts(goalIds)
            .Where(IsCapacityReservingAttempt)
            .ToArray();

    // Admission owns the global slot census, including goals outside this conductor's selection.
    internal IReadOnlyList<ConductorParallelAcceptanceAttempt> GetAllCapacityReservingAttempts()
    {
        _gateBuildSlotWait?.ReconcileEligibility();
        return GetIndexedUnreconciledAttempts().Where(IsCapacityReservingAttempt).ToArray();
    }

    internal IReadOnlySet<string> GetLiveAttemptGoalIds(IEnumerable<string> goalIds) =>
        GetUnreconciledAttempts(goalIds)
            .Where(attempt => IsLiveAttempt(attempt) || IsLiveInvalidatedAttempt(attempt))
            .Select(attempt => attempt.GoalId)
            .ToHashSet(StringComparer.Ordinal);

    internal string DescribeFocusedEvidenceHold(ConductorParallelAcceptanceAttempt attempt)
    {
        var elapsed = DurationSeconds(attempt);
        var humanElapsed = elapsed is double seconds
            ? FocusedEvidenceAttemptTransitions.FormatElapsed(TimeSpan.FromSeconds(seconds))
            : "unknown";
        var bound = FocusedEvidenceAttemptTransitions.FormatElapsed(FocusedEvidenceAttemptDeadline.BoundFor(attempt));
        return $"PRE_REVIEW_FOCUSED_EVIDENCE_RUNNING: attempt {attempt.Ordinal}, {humanElapsed} elapsed of {bound} bound (attempt={attempt.AttemptId})";
    }

    private bool IsLiveAttempt(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running &&
        !attempt.ReconciledAt.HasValue &&
        !File.Exists(attempt.ResultPath) &&
        !File.Exists(attempt.ExitCodePath) &&
        (_classifyHolder(attempt) != SpawnTrackedProcessStatus.DeadOrRecycled) &&
        !IsHeartbeatStale(attempt);

    private bool IsLiveInvalidatedAttempt(ConductorParallelAcceptanceAttempt attempt) =>
        !File.Exists(attempt.ExitCodePath) &&
        (_classifyHolder(attempt) != SpawnTrackedProcessStatus.DeadOrRecycled) &&
        (attempt.SupersedingMainHeadSha is not null && !attempt.ReconciledAt.HasValue ||
         attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.StaleCandidate &&
         attempt.ReconciledAt.HasValue && !IsHeartbeatStale(attempt));

    private bool IsCapacityReservingAttempt(ConductorParallelAcceptanceAttempt attempt)
    {
        // Results, reconciliation, heartbeat age and lease expiry are not holder settlement.
        // Unknown includes legacy/missing identity and inspection failure, so it retains capacity.
        if (attempt.ExecutionProtocol == "in-process")
            return attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running && !IsReconciled(attempt);
        if (attempt.HolderContractVersion != 1)
            return ReservesLegacyHolder(attempt);
        if (MissingHolderLeaseReservation(attempt, AcceptanceHolderBinding.For(attempt)) is { } missing)
            return missing;

        // Capacity observation can otherwise mistake an already stopped overdue holder for a
        // generic process death if its writer lease was busy at the point of cancellation.
        return TryStopOverdueFocusedEvidence(attempt) is { } overdue
            ? overdue.Kind == ConductorParallelAcceptanceAttemptDecisionKind.Running
            : ReservesHolderLease(attempt);
    }

    private bool IsCapacityReservingInvalidatedAttempt(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.StaleCandidate &&
        attempt.ReconciledAt.HasValue &&
        !File.Exists(attempt.ExitCodePath) &&
        (_classifyHolder(attempt) != SpawnTrackedProcessStatus.DeadOrRecycled);

    internal IReadOnlyList<string> TakePendingLeaseReceipts(ConductorParallelAcceptanceAttempt attempt)
    {
        var goalDirectory = Path.GetDirectoryName(attempt.MetadataPath) ?? _rootDirectory;
        using var artifactLease = _tryAcquireAttemptWriterLease(goalDirectory, TimeSpan.Zero);
        if (artifactLease is null)
        {
            // Retention may be selecting terminal metadata for deletion. Leave the replay count
            // untouched so a later tick can retry after the cross-process writer boundary clears.
            return [];
        }

        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath) ?? attempt;
            var receipts = current.LeaseReceipts ?? [];
            var replayedCount = Math.Clamp(current.ReplayedLeaseReceiptCount, 0, receipts.Count);
            if (replayedCount >= receipts.Count)
            {
                return [];
            }

            var pending = receipts.Skip(replayedCount).ToArray();
            WriteAttemptFile(current with
            {
                ReplayedLeaseReceiptCount = receipts.Count,
                LastHeartbeatAt = _utcNow()
            });
            return pending;
        }
    }

    private void HoldGateForBuildSlot(
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy)
    {
        if (dispatchKind != GateDispatchKind || candidate.Goal.Status != GoalStatus.Verified || _gateBuildSlotWait is null)
            return;

        if (stableSlotExhaustionPolicy == AcceptanceStableSlotExhaustionPolicy.DegradeToSerial)
        {
            _gateBuildSlotWait.EndForSerialFallback(candidate.Goal.Id);
            return;
        }

        if (!_gateBuildSlotWait.ShouldWait(candidate.Goal.Id))
            return;

        // A build-capacity hold does not count as a missed admission during activation.
        if (ActivationAdmissionProbeScope.Current.Value is not null)
            ActivationAdmissionProbeScope.RecordSolo(candidate.Goal.Id,
                new(ConductorBatchLoop.SoloAcceptanceAdmissionKind.Capacity));

        throw new GateAwaitingBuildSlotException(Path.Combine(_rootDirectory, candidate.Goal.Id.Value));
    }

    private ConductorParallelAcceptanceAttempt CreateLaunchAttempt(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy,
        PreReviewEvidenceRelaunchProvenance? relaunchProvenance,
        ConductorParallelAcceptanceAttempt? supersededAttempt = null)
    {
        try
        {
            FocusedEvidenceDeadlineCaptureStep.Values? deadline = null;
            if (dispatchKind == PreReviewEvidenceDispatchKind && _usesDurableHolderLease && !_runInline)
            {
                using var captureTiming = OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-deadline-capture");
                var target = requestContext?.RepositoryTarget;
                var request = new FocusedEvidenceDeadlineCaptureStep.Request(
                    new(candidate.Goal.Id, candidate.CandidateKey, candidate.Goal.AuthoritativeBrief.Version, focusedEvidenceRequest!,
                        requestContext?.FindingRoundFingerprint, requestContext?.BatchId, supersededAttempt?.AttemptId,
                        target?.Key, target?.WorktreePath, _executionDirectory, target?.ProjectHomeDirectory ?? ProjectHomeDirectory),
                    target?.EngineSettings ?? requestContext?.DeadlineEngineSettings ?? requestContext?.ProjectResolutionSettings,
                    FocusedEvidenceAttemptDeadline.PriorLaunchPendingHoldAge(candidate.Goal, _utcNow()));
                deadline = DeadlineCapture is { } step
                    ? step.TryTake(request, out var requestKey, out var hold) ??
                        throw new FocusedEvidenceDeadlineCapturePendingException(new(request.Key.GoalId, requestKey), hold!)
                    : FocusedEvidenceDeadlineCaptureStep.Compute(request, CancellationToken.None);
            }

            using var createTiming = OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-attempt-create");
            var attempt = CreateAttempt(candidate, policy, dispatchKind, focusedEvidenceRequest, requestContext,
                stableSlotExhaustionPolicy, relaunchProvenance);
            if (deadline is not null)
            {
                attempt = attempt with
                {
                    FocusedEvidenceDeadlineCheckTimeoutSeconds = deadline.CheckTimeoutSeconds,
                    FocusedEvidenceDeadlineGraceSeconds = deadline.GraceSeconds,
                    FocusedEvidenceDeadlineCleanupMarginSeconds = deadline.CleanupMarginSeconds
                };
            }
            if (supersededAttempt is not null)
                CompleteSupersession(supersededAttempt, attempt);
            return attempt;
        }
        catch when (dispatchKind == GateDispatchKind)
        {
            ReleaseUnusedGateTicket(candidate.Goal.Id);
            throw;
        }
    }

    private static IDisposable? OpenEvidenceLaunchSubstep(string dispatchKind, string name) =>
        dispatchKind == PreReviewEvidenceDispatchKind ? ConductorTickStepLedger.OpenWalkSubstep(name) : null;

    private ConductorParallelAcceptanceAttemptDecision Launch(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy,
        ConductorParallelAcceptanceAttempt? reservedAttempt = null,
        PreReviewEvidenceRelaunchProvenance? relaunchProvenance = null,
        (string PriorAttemptId, PassedReceiptReplayVerdict.Rejection Failure)? replayRejection = null)
    {
        if (reservedAttempt is null)
            HoldGateForBuildSlot(candidate, dispatchKind, stableSlotExhaustionPolicy);

        if (dispatchKind == PreReviewEvidenceDispatchKind && reservedAttempt is null &&
            _readPreReviewEvidenceCapacity is not null)
        {
            using var capacityTiming = OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-capacity");
            var snapshot = _readPreReviewEvidenceCapacity(candidate.Goal.Id);
            if (!PreReviewEvidenceLaunchCapacity.MayStart(snapshot))
                throw new PreReviewEvidenceBuildSlotsBusyException(candidate.Goal.Id, snapshot);
        }

        var attempt = reservedAttempt ?? CreateLaunchAttempt(
            candidate,
            policy,
            dispatchKind,
            focusedEvidenceRequest,
            requestContext,
            stableSlotExhaustionPolicy,
            relaunchProvenance);
        if (replayRejection is { } rejectedReplay)
            attempt = attempt with { ReplayRejectedPriorAttemptId = rejectedReplay.PriorAttemptId };

        try
        {
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-attempt-persist"))
                Persist(attempt);
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-holder-lease"))
            {
                if (attempt.HolderContractVersion == 1)
                    HolderLease.Reserve(AcceptanceHolderBinding.For(attempt), _generationIdentity, AttributionOwner(attempt.Kind));
                if (attempt.Kind == GateDispatchKind)
                    ConductorBatchLoop.NoteActivationProbeAdmission(AcceptanceHolderBinding.For(attempt), attempt.ResultPath);
                if (attempt.Kind == PreReviewEvidenceDispatchKind && OwnsEvidencePermitTicket)
                {
                    FocusedEvidencePermitTicket.Adopt(
                        _buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(),
                        _timeProvider, candidate.Goal.Id, Environment.ProcessId);
                }
            }
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-events"))
            {
                EmitEvidenceStart(attempt);
                PreReviewEvidenceAttemptPileUp.WarnIfHigh(_conductEventLogWriter, attempt, _utcNow());
                if (attempt.RelaunchProvenance is { } provenance)
                    _conductEventLogWriter?.AppendRequired(PreReviewEvidenceRelaunchProvenance.EventKind,
                        attempt.GoalId, provenance.EventDetail(attempt), attempt.StartedAt,
                        $"evidence:{attempt.AttemptId}:relaunch-provenance");
                if (replayRejection is { } rejection)
                    _conductEventLogWriter?.AppendRequired("gate-receipt-replay-rejected", attempt.GoalId,
                        JsonSerializer.Serialize(new
                        {
                            attempt = attempt.AttemptId, priorAttempt = rejection.PriorAttemptId,
                            predicate = rejection.Failure.Predicate.ToString(), expected = rejection.Failure.Expected,
                            actual = rejection.Failure.Actual, path = rejection.Failure.Path
                        }),
                        attempt.StartedAt, $"evidence:{attempt.AttemptId}:replay-rejection");
            }
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-heartbeat"))
            {
                WriteHeartbeat(attempt, "starting");
                File.AppendAllText(attempt.StdoutPath, $"{attempt.Kind} attempt {attempt.AttemptId} started for {attempt.GoalPrefix} slot-{attempt.SlotIndex}{Environment.NewLine}");
            }

            if (_runInline)
            {
                RunAttempt(attempt, candidate, policy, runAcceptance);
                var completed = TryReadLatest(candidate.Goal.Id.Value) ?? attempt;
                return TryCompleteRunningAttempt(completed, candidate)
                    ?? ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(completed);
            }

            if (_attemptCompletionGateForTests is not null)
            {
                var held = TryPersistOwnerProcess(attempt, Environment.ProcessId);
                if (held.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running)
                {
                    WriteHeartbeat(held, "running");
                }

                _attemptCompletionGateForTests.HoldForTests(
                    held,
                    () => RunAttemptWithArtifactLease(held, candidate, policy, runAcceptance));
                return ConductorParallelAcceptanceAttemptDecision.Started(held);
            }

            ConductorParallelAcceptanceOwnedProcessLaunchResult launch;
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-process-start"))
            {
                launch = _launchOwnedProcess(new ConductorParallelAcceptanceOwnedProcessLaunch(
                    attempt,
                    childPid =>
                    {
                        var activeAttempt = TryPersistOwnerProcess(attempt, childPid);
                        if (activeAttempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
                        {
                            return;
                        }

                        RunAttemptWithArtifactLease(activeAttempt, candidate, policy, runAcceptance);
                    },
                    _buildStorageRoot));
            }
            ConductorParallelAcceptanceAttempt launched;
            using (OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-attempt-persist"))
            {
                launched = TryPersistOwnerProcess(attempt, launch.ProcessId,
                    launch.StartedAt is { } startedAt && launch.ExecutablePath is { } image
                        ? new SpawnProcessIdentity(launch.ProcessId, startedAt, image) : null,
                    captureIdentity: false);
            }
            if (launched.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                using var heartbeatTiming = OpenEvidenceLaunchSubstep(dispatchKind, "candidate-evidence-launch-heartbeat");
                WriteHeartbeat(launched, "running");
            }

            return ConductorParallelAcceptanceAttemptDecision.Started(launched);
        }
        catch (ConductorParallelAcceptanceAttemptCompletionGateViolationException ex)
        {
            CompleteLaunchFailure(
                attempt,
                ex,
                $"test completion gate rejected attempt: {ex.Message}{Environment.NewLine}");
            throw;
        }
        catch (Exception ex)
        {
            var failed = CompleteLaunchFailure(
                attempt,
                ex,
                $"launch failed: {ex}{Environment.NewLine}");
            return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(failed);
        }
    }

    internal void RunAttemptForTests(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance)
    {
        RunAttemptWithArtifactLease(attempt, candidate, policy, runAcceptance);
    }

    internal static int RunOwnedProcess(
        string metadataPath,
        TimeSpan? attemptWriterLeaseTimeout = null,
        Func<bool>? lowerCurrentProcessPriority = null,
        Func<int, uint, uint, bool>? optOutExecutionThrottling = null)
    {
        ConductorParallelAcceptanceAttempt? attempt = null;
        IDisposable? artifactLease = null;
        IReadOnlyDictionary<string, TextWriter>? attemptLogWriters = null;
        try
        {
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "process-started");
            attempt = JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(
                ReadAllTextSharedWithRetry(metadataPath),
                JsonOptions);
            if (attempt is null)
            {
                throw new InvalidOperationException("acceptance attempt metadata was empty");
            }
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "metadata-read");

            ApplyOwnedProcessPriority(
                attempt,
                lowerCurrentProcessPriority ?? ProcessTreeGuiSuppression.TryLowerCurrentProcessToBelowNormal);
            ApplyOwnedProcessExecutionQos(attempt, optOutExecutionThrottling ?? ProcessExecutionThrottlingOptOut.TrySet);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "priority-applied");

            artifactLease = StorageRetentionMaintenance.AcquireAttemptWriterLease(
                Path.GetDirectoryName(metadataPath) ?? throw new InvalidOperationException(
                    "acceptance attempt metadata path has no parent directory"),
                attemptWriterLeaseTimeout);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "writer-lease-acquired");
            var workspace = OwnedChildWorkspaceResolver.ForParallelAcceptanceAttempt(attempt);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "workspace-resolved");
            using var heartbeatOwner = GateHeartbeatOwner.Push(workspace.OrchestratorDirectory);
            using var holderContainment = attempt.HolderContractVersion == 1
                ? new AcceptanceHolderLease().Claim(AcceptanceHolderBinding.For(attempt),
                    AcceptanceHolderLease.CurrentGeneration(), workspace) : null;
            attemptLogWriters = RedirectConsole(attempt);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "console-redirected");
            var stateRepository = SqliteOrchestratorStateRepository.OpenReadOnly(workspace.SqliteStatePath);
            var kernel = stateRepository.LoadGoalsAsync([new GoalId(attempt.GoalId)]).GetAwaiter().GetResult();
            var goal = kernel.Goals.FirstOrDefault(g => g.Id.Value == attempt.GoalId)
                ?? throw new InvalidOperationException($"goal {attempt.GoalPrefix} was not found for acceptance attempt");
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "state-loaded");
            var providers = ProviderRegistryFactory.CreateDefaultProviders();
            var agentFallback = ProviderRegistryFactory.IsLlamaCppReachable() ? AgentCatalog.LlamaCppDefault() : null;
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "providers-created");
            var agents = AgentCatalogStore.Load(workspace.AgentCatalogPath, agentFallback).Agents;
            var profiles = WorkerProfileStore.Load(workspace.WorkerProfilePath);
            var driver = new ConductorDriver(
                kernel,
                workspace,
                new GoalAcceptanceVerifier(CrosswalkExecutableComposition.ForProcess,
                    DotnetBuildEnvironmentManager.CaptureStorageRoot(), workspace.OrchestratorDirectory),
                agents,
                profiles,
                providers,
                cleanupHooks: WorktreeCleanupContext.Load(
                    attentionStoreDirectory: workspace.OrchestratorDirectory).Hooks);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "driver-created");
            var policy = ResolveAttemptPolicy(attempt);
            var candidate = ConductorParallelAcceptanceCandidate.Create(
                goal,
                attempt.SlotIndex,
                attempt.ScopePaths ?? [],
                attempt.BranchHeadSha,
                attempt.MainHeadSha);
            var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                Path.GetDirectoryName(Path.GetDirectoryName(attempt.MetadataPath) ?? string.Empty) ?? workspace.ExecutionDirectory, workspace.IntegrationBranch,
                workspace.ExecutionDirectory,
                tryRunPreSlot: driver.RunParallelLandingAcceptancePreSlot,
                conductEventLogWriter: string.IsNullOrWhiteSpace(attempt.ConductEventLogPath)
                    ? null
                    : new ConductEventLogWriter(attempt.ConductEventLogPath),
                attemptLogWriters: attemptLogWriters) { ProjectHomeDirectory = workspace.ProjectHomeDirectoryOrNull };
            var activeAttempt = coordinator.TryPersistOwnerProcess(attempt, Environment.ProcessId);
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "owner-persisted");
            if (activeAttempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                return 0;
            }

            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "run-attempt-started");
            if (string.Equals(activeAttempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(activeAttempt.FocusedEvidenceRequest))
                {
                    throw new InvalidOperationException("pre-review evidence attempt metadata did not contain a request");
                }

                var repositoryTarget = driver.ResolveAttemptEvidenceTarget(goal, activeAttempt);
                RunPreReviewEvidenceAttempt(
                    coordinator, activeAttempt, candidate, policy,
                    (attemptCandidate, request, lease, runBaselineArm, cancellationToken, continuation) =>
                        continuation is not null
                        ? driver.RunContinuableSourceRevertEvidence(attemptCandidate, request, lease, cancellationToken,
                            activeAttempt.FocusedEvidenceRevertPaths!, continuation, repositoryTarget)
                        : driver.RunPreReviewBaselineArmFocusedEvidence(
                            attemptCandidate, request, lease, runBaselineArm, cancellationToken,
                            activeAttempt.FocusedEvidenceNegativeControl, activeAttempt.FocusedEvidenceRevertPaths, activeAttempt.FocusedEvidenceMutation, repositoryTarget));
            }
            else
            {
                var omitStableSlotIndexWithoutLease =
                    activeAttempt.StableSlotExhaustionPolicy ==
                    AcceptanceStableSlotExhaustionPolicy.DegradeToSerial;
                coordinator.RunAttempt(
                    activeAttempt,
                    candidate,
                    policy,
                    (attemptCandidate, attemptPolicy, lease, cancellationToken, executionOptions) =>
                        driver.RunParallelLandingAcceptance(
                            attemptCandidate,
                            attemptPolicy,
                            lease,
                            cancellationToken,
                            executionOptions,
                            omitStableSlotIndexWithoutLease));
            }
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "run-attempt-returned");
            return 0;
        }
        catch (Exception ex)
        {
            AcceptanceAttemptOwnedPhaseTrail.Mark(metadataPath, "failed", $"exception={ex.GetType().Name}");
            if (attempt is not null && !string.IsNullOrWhiteSpace(attempt.IntegrationBranch))
            {
                var coordinator = new ConductorParallelAcceptanceAttemptCoordinator(
                    Path.GetDirectoryName(Path.GetDirectoryName(attempt.MetadataPath) ?? string.Empty) ?? Environment.CurrentDirectory, attempt.IntegrationBranch,
                    attempt.ExecutionDirectory,
                    conductEventLogWriter: string.IsNullOrWhiteSpace(attempt.ConductEventLogPath)
                        ? null
                        : new ConductEventLogWriter(attempt.ConductEventLogPath),
                    attemptLogWriters: attemptLogWriters);
                coordinator.CompleteOwnedProcessFailure(
                    attempt with { OwnerProcessId = Environment.ProcessId },
                    ex);
            }
            else
            {
                Console.Error.WriteLine(ex);
            }

            return 1;
        }
        finally
        {
            artifactLease?.Dispose();
        }
    }

    internal static void RunPreReviewEvidenceAttempt(
        ConductorParallelAcceptanceAttemptCoordinator coordinator,
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        Func<ConductorParallelAcceptanceCandidate, string, DotnetBuildEnvironmentLease?, bool, CancellationToken,
            ConductorParallelAcceptanceRunResult> runner)
        => RunPreReviewEvidenceAttempt(coordinator, attempt, candidate, policy,
            (c, request, lease, baseline, token, _) => runner(c, request, lease, baseline, token));

    internal static void RunPreReviewEvidenceAttempt(
        ConductorParallelAcceptanceAttemptCoordinator coordinator,
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        Func<ConductorParallelAcceptanceCandidate, string, DotnetBuildEnvironmentLease?, bool, CancellationToken,
            SourceRevertedEvidenceContinuation?, ConductorParallelAcceptanceRunResult> runner)
    {
        if (!string.Equals(attempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(attempt.FocusedEvidenceRequest))
        {
            throw new InvalidOperationException("pre-review evidence attempt metadata did not contain a request");
        }

        var runBaselineArm = attempt.RunsFocusedEvidenceBaselineArm;
        coordinator.RunAttempt(
            attempt, candidate, policy,
            (attemptCandidate, _, lease, cancellationToken, _) =>
                runner(attemptCandidate, attempt.FocusedEvidenceRequest, lease, runBaselineArm, cancellationToken,
                    coordinator.CreateSourceRevertContinuation(attempt, candidate, runBaselineArm)));
    }

    private void RunAttemptWithArtifactLease(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance)
    {
        using var artifactLease = StorageRetentionMaintenance.AcquireAttemptWriterLease(
            Path.GetDirectoryName(attempt.MetadataPath) ?? throw new InvalidOperationException(
                "acceptance attempt metadata path has no parent directory"));
        RunAttempt(attempt, candidate, policy, runAcceptance);
    }

    internal static ConductorAutonomyPolicy ResolveAttemptPolicy(ConductorParallelAcceptanceAttempt attempt)
    {
        if (!string.IsNullOrWhiteSpace(attempt.PolicyJson))
        {
            try
            {
                return ConductorAutonomyPolicy.ParseJson(attempt.PolicyJson, attempt.MetadataPath);
            }
            catch (FormatException)
            {
                // Preserve compatibility with old or damaged attempt metadata by using the prior name fallback.
            }
        }

        return ConductorAutonomyPolicy.All.FirstOrDefault(candidatePolicy =>
                string.Equals(candidatePolicy.Name, attempt.PolicyName, StringComparison.OrdinalIgnoreCase))
            ?? ConductorAutonomyPolicy.Default;
    }

    private void RunAttempt(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance)
    {
        DotnetBuildEnvironmentLease? stableSlotLease = null;
        ConductorParallelAcceptanceRunResult? run = null;
        (ConductorParallelAcceptanceAttemptOutcome Outcome, string Detail, bool Transient)? terminalWithoutResult = null;
        string? stderrDetail = null;
        string? preReviewManifestIdentity = null;
        AcceptanceSelectedExecutionRecord? gateSelection = null;
        var enteredSlotAcquisition = false;
        using var heartbeatTimer = new Timer(
            _ => WriteHeartbeat(attempt, "running"),
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        try
        {
            var executionDirectory = !string.IsNullOrWhiteSpace(attempt.ExecutionDirectory)
                ? attempt.ExecutionDirectory : _executionDirectory ?? _rootDirectory;
            using var toolResolution = string.Equals(attempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal)
                ? GateToolResolutionPreflight.BeginFocusedAttempt(_createGateToolEnvironmentForTests)
                : GateToolResolutionPreflight.EnterHermeticAttempt(
                    GoalWorktreeLayout.WorktreePath(executionDirectory, candidate.Goal.Id), _createGateToolEnvironmentForTests);
            WriteHeartbeat(attempt, "running");
            heartbeatTimer.Change(_heartbeatInterval, _heartbeatInterval);
            run = string.Equals(attempt.Kind, GateDispatchKind, StringComparison.Ordinal)
                ? _tryRunPreSlot?.Invoke(candidate, policy)
                : null;
            if (run is null)
            {
                enteredSlotAcquisition = true;
                run = RunWithAttemptTelemetryContext(
                    attempt,
                    candidate,
                    policy,
                    (executionCandidate, executionPolicy, lease, cancellationToken, options) =>
                    {
                        if (attempt.FindingRoundFingerprint == PreReviewEvidenceReceipts.FindingRoundFingerprint &&
                            executionCandidate.BranchHeadSha is { } candidateSha)
                            preReviewManifestIdentity = PreReviewEvidenceReceipts.ResolveCandidateIdentity(
                                _executionDirectory, executionCandidate.Goal.Id, candidateSha, _integrationBranch, ProjectHomeDirectory).ManifestIdentity;
                        return runAcceptance(executionCandidate, executionPolicy, lease, cancellationToken, options);
                    },
                    lease =>
                    {
                        stableSlotLease = lease;
                        var custody = new AcceptanceAttemptArtifactCustodyContext(
                            attempt.AttemptId, attempt.MetadataPath, Environment.ProcessId);
                        AcceptanceAttemptArtifactCustody.Write(
                            lease.Environment.ArtifactsPath,
                            custody.AttemptId,
                            custody.LivenessCheckHint,
                            custody.OwnerProcessId);
                        lease.ArtifactCustody = custody;
                    },
                    selection => gateSelection = selection);
            }
        }
        catch (OperationCanceledException ex)
        {
            terminalWithoutResult = (ConductorParallelAcceptanceAttemptOutcome.Cancelled, ex.Message, false);
        }
        catch (Exception ex) when (IsTransientAttemptIo(ex))
        {
            terminalWithoutResult = (ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts, ex.Message, true);
        }
        catch (Exception ex)
        {
            run = ConductorParallelAcceptanceRunResult.Fault(candidate, ex);
            stderrDetail = ex.ToString();
        }
        finally
        {
            try
            {
                if (attempt.Kind == GateDispatchKind && !enteredSlotAcquisition)
                    ReleaseUnusedGateTicket(candidate.Goal.Id);

                if (run is not null)
                {
                    CompleteWithRunResult(attempt, run, stderrDetail, preReviewManifestIdentity, gateSelection);
                }
                else if (terminalWithoutResult is { } terminal)
                {
                    CompleteWithoutResult(attempt, terminal.Outcome, terminal.Detail, terminal.Transient);
                }
            }
            finally
            {
                try
                {
                    if (stableSlotLease is not null)
                    {
                        AcceptanceAttemptArtifactCustody.Release(
                            stableSlotLease.Environment.ArtifactsPath,
                            attempt.AttemptId);
                        _cleanupObservedForTests?.Invoke(attempt, "artifact-custody-released");
                    }
                }
                finally
                {
                    if (stableSlotLease is not null)
                    {
                        stableSlotLease.Dispose();
                        _cleanupObservedForTests?.Invoke(attempt, "stable-slot-released");
                        EmitAttemptLeaseReceipt(
                            "release",
                            attempt,
                            candidate,
                            Environment.ProcessId,
                            PermitName(stableSlotLease.Environment));
                    }
                }
            }
        }
    }

    private void CompleteWithRunResult(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceRunResult run,
        string? stderrDetail,
        string? preReviewManifestIdentity,
        AcceptanceSelectedExecutionRecord? gateSelection)
    {
        try
        {
            var artifact = ToArtifact(run);
            var prefix = attempt.ResultPath[..^".result.json".Length];
            var outcome = OutcomeFor(run, attempt.Kind);
            var observation = new FocusedEvidenceAttemptTransitions.ResultObserved(
                outcome, AcceptanceRunDetail(run), run.FocusedEvidence?.OutcomeReason);
            var publication = attempt.GateProvenanceFor(outcome) is { } planned
                ? AcceptanceGateOutcomeLedger.PreparePublication(prefix, artifact, gateSelection, planned) : null;
            var claimedTerminal = false;
            if (TryPublishRunResult(attempt, artifact, observation))
            {
                var resultFingerprint = HashReplayResult(JsonSerializer.Serialize(artifact, JsonOptions));
                var originalFocusedReceipt = CaptureOriginalFocusedReceipt(attempt, run);
                _resultPublishedForTests?.Invoke(attempt);
                ConductorParallelAcceptanceAttempt? terminal = null;
                claimedTerminal = TryPersistTerminal(attempt, observation, (current, completed) =>
                    terminal = WithTerminalTransientFailure(current, completed with
                    {
                        BranchHeadSha = run.Candidate.BranchHeadSha,
                        MainHeadSha = run.Candidate.MainHeadSha,
                        TestResultPaths = ResultTestPaths(run),
                        ReplayResultFingerprint = resultFingerprint,
                        ReplayRejectedVerifierResultRecorded = current.ReplayRejectedPriorAttemptId is not null && run.Acceptance is not null,
                        EffectiveManifestIdentity = preReviewManifestIdentity ?? current.EffectiveManifestIdentity,
                        OriginalFocusedReceipt = originalFocusedReceipt
                    }, run));
                // A result observer can persist the same terminal classification before this process claims it.
                if (publication is not null &&
                    (terminal ?? TryReadAttemptFile(attempt.MetadataPath))?.RecordedGateProvenance(attempt.AttemptId) is { } recorded)
                    AcceptanceGateOutcomeLedger.Publish(publication, recorded);
            }
            else
            {
                TryAppendAttemptLog(attempt.StderrPath,
                    $"terminal outcome ignored because focused-evidence result publication was rejected{Environment.NewLine}");
            }

            WriteTerminalExitReceipt(
                attempt,
                claimedTerminal,
                outcome == ConductorParallelAcceptanceAttemptOutcome.Passed ? 0 : 1);
            if (!string.IsNullOrWhiteSpace(stderrDetail))
            {
                TryAppendAttemptLog(attempt.StderrPath, $"{stderrDetail}{Environment.NewLine}");
            }

            AppendAttemptLog(attempt.StdoutPath, $"{attempt.Kind} attempt {attempt.AttemptId} completed outcome={outcome}{Environment.NewLine}");
            WriteHeartbeat(attempt, "exiting");
        }
        catch (Exception ex) when (IsTransientAttemptIo(ex))
        {
            CompleteWithoutResult(
                attempt,
                ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts,
                ex.Message,
                transient: true);
        }
        catch (Exception ex)
        {
            CompleteWithoutResult(
                attempt,
                FaultOutcomeFor(attempt.Kind),
                ex.Message);
            TryAppendAttemptLog(attempt.StderrPath, $"{ex}{Environment.NewLine}");
        }
    }

    private bool TryPublishRunResult(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceRunArtifact artifact,
        FocusedEvidenceAttemptTransitions.ResultObserved observation)
    {
        if (attempt.Kind != PreReviewEvidenceDispatchKind)
        {
            WriteResult(attempt.ResultPath, artifact);
            return true;
        }

        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath);
            if (current is null || current.AttemptId != attempt.AttemptId ||
                FocusedEvidenceAttemptTransitions.Apply(
                    FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                    observation, _utcNow()).Result != FocusedEvidenceAttemptTransitions.Result.Applied)
                return false;

            WriteResult(attempt.ResultPath, artifact);
            return true;
        }
    }

    private DotnetBuildEnvironmentLease AcquireAttemptStableSlotLease(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate)
    {
        var focusedEvidence = string.Equals(attempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal);
        var purpose = focusedEvidence
            ? "pre-review-evidence"
            : "parallel-acceptance";
        var environment = DotnetBuildEnvironmentManager.CreateAttempt(
            candidate.Goal.Id,
            $"{purpose}-{attempt.AttemptId}",
            storageRoot: _buildStorageRoot) with
        {
            HolderLabel = $"{purpose}:goal-{candidate.Goal.Id.Value[..8]}:attempt-{attempt.AttemptId}",
            TreeReference = string.IsNullOrEmpty(candidate.BranchHeadSha) ? null : candidate.BranchHeadSha
        };
        var claimant = new BuildPermitClaimant(
            focusedEvidence ? FocusedEvidencePermitTicket.Key(candidate.Goal.Id) : GateBuildSlotWait.TicketKey(candidate.Goal.Id),
            focusedEvidence ? BuildPermitClaimantKind.FocusedEvidence : BuildPermitClaimantKind.Gate,
            Environment.ProcessId, OwnerBound: false);
        var acquisition = DotnetBuildEnvironmentManager.TryAcquireFirstAvailableBuildPermitOwned(
            environment,
            new AcceptanceAttemptArtifactCustodyContext(
                attempt.AttemptId,
                attempt.MetadataPath,
                Environment.ProcessId),
            _buildPermitBusyTimeout,
            onWait: () => EmitAttemptLeaseReceipt(
                "wait",
                attempt,
                candidate,
                holderPid: null,
                permitName: AllBuildPermitNames(),
                waitReason: AcceptanceBuildPermitWaitReason.AllPermitsBusy),
            timeProvider: _timeProvider,
            sleep: _buildPermitSleep,
            claimant: claimant, slotWait: BuildSlotWaitConductEvents.CreateObservation(_conductEventLogWriter, candidate.Goal.Id.Value,
                focusedEvidence ? BuildSlotRequesterKind.FocusedEvidence : BuildSlotRequesterKind.AcceptanceGate, claimant.Key));
        if (acquisition is DotnetBuildLeaseAcquisition.Acquired acquired)
        {
            var acquiredAt = _timeProvider.GetTimestamp();
            var permitName = PermitName(acquired.Lease.Environment);
            acquired.Lease.RegisterExecutionLockReleaseObserver(() =>
            {
                var heldMs = Math.Max(
                    0,
                    (long)_timeProvider.GetElapsedTime(acquiredAt, _timeProvider.GetTimestamp()).TotalMilliseconds);
                EmitAttemptPermitReleaseReceipt(
                    attempt,
                    Environment.ProcessId,
                    permitName,
                    heldMs);
            });
            EmitAttemptLeaseReceipt("acquire", attempt, candidate, Environment.ProcessId, permitName);
            EmitAttemptLeaseReceipt("handoff", attempt, candidate, Environment.ProcessId, permitName);
            return acquired.Lease;
        }

        if (acquisition is DotnetBuildLeaseAcquisition.SlotsBusy busy)
        {
            var busyPermits = busy.BusySlots.OrderBy(slot => slot.SlotIndex).ToArray();
            EmitAttemptLeaseReceipt(
                "yield",
                attempt,
                candidate,
                holderPid: null,
                permitName: busyPermits.Length == 0
                    ? AllBuildPermitNames()
                    : BuildPermitNames(busyPermits.Select(slot => slot.SlotIndex)),
                waitReason: AcceptanceBuildPermitWaitReason.AllPermitsBusy,
                holderPidField: BuildPermitHolderPids(busyPermits));
            throw new DotnetBuildSlotsBusyException(busy);
        }

        if (acquisition is DotnetBuildLeaseAcquisition.BuildLockBlocked blocked)
        {
            throw new BuildLockBlockedException(blocked.Attribution);
        }

        throw new InvalidOperationException("Unknown dotnet build lease acquisition result.");
    }

    private ConductorParallelAcceptanceRunResult RunWithAttemptTelemetryContext(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        ConductorParallelAcceptanceRunAcceptance runAcceptance,
        Action<DotnetBuildEnvironmentLease> leaseAcquired,
        Action<AcceptanceSelectedExecutionRecord?> captureGateSelection)
    {
        var prefix = Path.Combine(Path.GetDirectoryName(attempt.MetadataPath) ?? Environment.CurrentDirectory, attempt.AttemptId);
        DotnetBuildEnvironmentLease? stableSlotLease;
        try
        {
            stableSlotLease = _acquireStableSlotLease(attempt, candidate);
        }
        catch (Exception ex) when (
            attempt.StableSlotExhaustionPolicy == AcceptanceStableSlotExhaustionPolicy.DegradeToSerial &&
            ex is DotnetBuildSlotsBusyException or BuildLockBlockedException)
        {
            if (attempt.Kind == GateDispatchKind)
                ReleaseUnusedGateTicket(candidate.Goal.Id);

            EmitAttemptLeaseReceipt(
                "degrade",
                attempt,
                candidate,
                holderPid: null,
                permitName: AllBuildPermitNames(),
                waitReason: ex is DotnetBuildSlotsBusyException
                    ? AcceptanceBuildPermitWaitReason.AllPermitsBusy
                    : null);
            stableSlotLease = null;
        }
        if (stableSlotLease is not null)
        {
            leaseAcquired(stableSlotLease);
        }
        return runAcceptance(
            candidate,
            policy,
            stableSlotLease,
            CancellationToken.None,
            new AcceptanceRunExecutionOptions(
                RunId: attempt.AttemptId,
                ResultsPrefix: prefix,
                LivenessCheckHint: attempt.MetadataPath, AttemptMemberGoalIds: [candidate.Goal.Id],
                MemberTestRemovals: MemberDeclaredTestRemovals.FromMembers([(candidate.Goal.Id, candidate.Goal.Objective)]),
                PreReviewEvidenceReceipts: attempt.Kind == GateDispatchKind
                    ? SoloLandingGateExecutionOptions.SnapshotPreReviewEvidence(candidate.Goal) : null)
            {
                GateOutcomeSelectionSink = attempt.Kind == GateDispatchKind ? captureGateSelection : null,
                LaneWaitTimelineSink = (observations, timeline) => PersistLaneWaits(attempt, observations, timeline)
            });
    }

    internal void PersistLaneWaits(ConductorParallelAcceptanceAttempt attempt,
        IReadOnlyList<AcceptanceLaneWaitOccurrence> observations, AcceptanceFailureTimeline? timeline = null)
    {
        // Includes cancelled/faulted lanes without a result/TRX. Same metadata and write lock
        // as the existing lease receipts; this optional write cannot change a gate verdict.
        try
        {
            lock (MetadataWriteGate)
            {
                var current = TryReadAttemptFile(attempt.MetadataPath);
                if (current?.AttemptId == attempt.AttemptId)
                    WriteAttemptFile(current with { LaneWaits = observations, FailureTimeline = timeline });
            }
        }
        catch (Exception) { /* Advisory diagnostics. */ }
    }

    private void EmitAttemptLeaseReceipt(
        string action,
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        int? holderPid,
        string? permitName = null,
        AcceptanceBuildPermitWaitReason? waitReason = null,
        string? holderPidField = null)
    {
        var pid = holderPidField ??
            holderPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ??
            "unknown";
        var slot = permitName ?? $"acceptance-{candidate.SlotIndex}";
        var waitReasonField = waitReason is null ? string.Empty : $" waitReason={WaitReasonName(waitReason.Value)}";
        var line = $"ACCEPTANCE_LEASE_{action.ToUpperInvariant()} goal={attempt.GoalPrefix} attempt={attempt.AttemptId} permit={slot} holderPid={pid}{waitReasonField}";
        Console.WriteLine(line);
        PersistLeaseReceipt(attempt, line, waitReason);
    }

    private void EmitAttemptPermitReleaseReceipt(
        ConductorParallelAcceptanceAttempt attempt,
        int holderPid,
        string permitName,
        long heldMs)
    {
        var line =
            $"ACCEPTANCE_LEASE_PERMIT_RELEASE goal={attempt.GoalPrefix} attempt={attempt.AttemptId} " +
            $"permit={permitName} holderPid={holderPid.ToString(System.Globalization.CultureInfo.InvariantCulture)} " +
            $"releaseKind=execution-lock heldMs={heldMs.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        Console.WriteLine(line);
        PersistLeaseReceipt(attempt, line, waitReason: null);
    }

    private static string PermitName(DotnetBuildEnvironment environment) =>
        environment.BuildPermitIndex is { } permitIndex
            ? $"build-{permitIndex}"
            : Path.GetFileNameWithoutExtension(environment.ExecutionLockPath);

    private static string AllBuildPermitNames() =>
        BuildPermitNames(Enumerable.Range(0, DotnetBuildEnvironmentManager.BuildThrottleLimit));

    private static string BuildPermitNames(IEnumerable<int> permitIndexes) =>
        string.Join("|", permitIndexes.Select(index => $"build-{index}"));

    private static string BuildPermitHolderPids(IEnumerable<DotnetBuildStableSlotWait> busyPermits) =>
        string.Join(
            "|",
            busyPermits.Select(permit =>
                permit.OwnerProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"));

    private static string WaitReasonName(AcceptanceBuildPermitWaitReason waitReason) =>
        waitReason switch
        {
            AcceptanceBuildPermitWaitReason.AllPermitsBusy => "all-permits-busy",
            AcceptanceBuildPermitWaitReason.DesignatedPermitBusyWhileFree => "designated-permit-busy-while-free",
            _ => throw new ArgumentOutOfRangeException(nameof(waitReason), waitReason, "Unknown acceptance build permit wait reason.")
        };

    private void PersistLeaseReceipt(
        ConductorParallelAcceptanceAttempt attempt,
        string line,
        AcceptanceBuildPermitWaitReason? waitReason)
    {
        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath);
            if (current is null || !string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
            {
                return;
            }

            var receipts = (current.LeaseReceipts ?? []).ToList();
            if (receipts.Contains(line, StringComparer.Ordinal))
            {
                return;
            }

            receipts.Add(line);
            WriteAttemptFile(current with
            {
                LeaseReceipts = receipts,
                BuildPermitWaitReason = waitReason ?? current.BuildPermitWaitReason,
                LastHeartbeatAt = _utcNow()
            });
        }
    }

    private bool CompleteWithoutResult(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceAttemptOutcome outcome,
        string detail,
        bool transient = false)
    {
        var claimedTerminal = TryPersistTerminal(attempt, new(outcome, detail), (current, completed) => completed with
        {
            TransientFailureCount = transient
                ? CountConsecutiveTransientFailures(current) + 1
                : current.TransientFailureCount
        });
        WriteTerminalExitReceipt(attempt, claimedTerminal, claimedExitCode: 1);
        TryAppendAttemptLog(attempt.StderrPath, $"{outcome}: {detail}{Environment.NewLine}");
        WriteHeartbeat(attempt, "exiting");
        return claimedTerminal;
    }

    private void CompleteOwnedProcessFailure(
        ConductorParallelAcceptanceAttempt attempt,
        Exception exception)
    {
        var transient = IsTransientAttemptIo(exception);
        TryAppendAttemptLog(attempt.StderrPath, $"{exception}{Environment.NewLine}");
        var claimedTerminal = CompleteWithoutResult(
            attempt,
            exception is TimeoutException
                ? ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred
                : transient
                    ? ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts
                    : ConductorParallelAcceptanceAttemptOutcome.Failed,
            exception.Message,
            transient: transient);
        if (claimedTerminal && attempt.Kind == GateDispatchKind)
            ReleaseUnusedGateTicket(new GoalId(attempt.GoalId));
    }

    internal void CompleteOwnedProcessFailureForTests(
        ConductorParallelAcceptanceAttempt attempt,
        Exception exception) =>
        CompleteOwnedProcessFailure(attempt, exception);

    private ConductorParallelAcceptanceAttempt CompleteLaunchFailure(
        ConductorParallelAcceptanceAttempt attempt,
        Exception exception,
        string stderrDetail)
    {
        var transient = IsTransientAttemptIo(exception);
        var observation = new FocusedEvidenceAttemptTransitions.ResultObserved(
            ConductorParallelAcceptanceAttemptOutcome.LaunchFailed, exception.Message);
        var claimedTerminal = TryPersistTerminal(attempt, observation, (current, completed) => completed with
        {
            TransientFailureCount = transient
                ? CountConsecutiveTransientFailures(current) + 1
                : current.TransientFailureCount
        });
        if (claimedTerminal && attempt.Kind == GateDispatchKind)
            ReleaseUnusedGateTicket(new GoalId(attempt.GoalId));

        TryAppendAttemptLog(attempt.StderrPath, stderrDetail);
        WriteTerminalExitReceipt(attempt, claimedTerminal, claimedExitCode: 1);
        return TryReadAttemptFile(attempt.MetadataPath) ?? FocusedEvidenceAttemptTransitions.Apply(
            FocusedEvidenceAttemptTransitions.State.FromPersisted(attempt),
            observation, _utcNow()).State.Attempt!;
    }

    private void ReleaseUnusedGateTicket(GoalId goalId) =>
        GateBuildSlotWait.ReleaseUnusedTicket(
            _buildStorageRoot ?? DotnetBuildEnvironmentManager.CaptureStorageRoot(), _timeProvider, goalId);

    internal ConductorParallelAcceptanceAttempt CompleteLaunchFailureForTests(
        ConductorParallelAcceptanceAttempt attempt,
        Exception exception) =>
        CompleteLaunchFailure(attempt, exception, $"launch failed: {exception}{Environment.NewLine}");

    private ConductorParallelAcceptanceAttemptDecision? TryCompleteRunningAttempt(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate)
    {
        ConductorParallelAcceptanceAttemptDecision durablePassed;
        if (File.Exists(attempt.ResultPath))
        {
            try
            {
                var artifact = JsonSerializer.Deserialize<ConductorParallelAcceptanceRunArtifact>(
                    ReadAllTextSharedWithRetry(attempt.ResultPath),
                    JsonOptions);
                if (artifact is null)
                {
                    return MarkCorrupt(attempt, "result artifact was empty");
                }

                var run = FromArtifact(candidate, artifact);
                return PersistResultCandidate(attempt, run, verifierResultRecorded: run.Acceptance is not null, artifact);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                if (ex is IOException or UnauthorizedAccessException)
                {
                    if (TryBuildDurablePassedCompletion(attempt, candidate, out durablePassed))
                    {
                        return durablePassed;
                    }

                    return (_classifyHolder(attempt) != SpawnTrackedProcessStatus.DeadOrRecycled) ? null : MarkTransientArtifactReadFailure(attempt, ex.Message);
                }

                return MarkCorrupt(attempt, ex.Message);
            }
        }

        if (File.Exists(attempt.ExitCodePath))
        {
            var latest = TryReadAttemptFile(attempt.MetadataPath);
            if (latest is not null && TryBuildDurablePassedCompletion(latest, candidate, out durablePassed))
            {
                return durablePassed;
            }

            if (latest is not null && IsTerminalWithoutRunOutcome(latest.Outcome))
            {
                return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(latest);
            }

            return MarkCorrupt(attempt, "exit artifact exists without a result artifact");
        }

        if (_classifyHolder(attempt) == SpawnTrackedProcessStatus.DeadOrRecycled &&
            !IsCapacityReservingAttempt(attempt))
        {
            var latest = TryReadAttemptFile(attempt.MetadataPath);
            if (latest is not null && TryBuildDurablePassedCompletion(latest, candidate, out durablePassed))
            {
                return durablePassed;
            }

            if (latest is not null && IsTerminalWithoutRunOutcome(latest.Outcome))
            {
                return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(latest);
            }

            var effectiveAttempt = latest ?? attempt;
            if (!IsHeartbeatStale(effectiveAttempt))
            {
                return null;
            }

            return PersistObservedApparatusFailure(effectiveAttempt, ConductorParallelAcceptanceAttemptOutcome.ProcessDied,
                "owner process was not alive, heartbeat was stale, and no terminal result artifact existed", transient: true);
        }

        return null;
    }

    private bool MarkStale(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorEvidenceSupersessionCause supersessionCause,
        string detail = "candidate branch/main SHA moved before reconciliation")
    {
        lock (MetadataWriteGate)
        {
            return MarkStaleUnderLock(attempt, detail, supersessionCause);
        }
    }

    private bool MarkStaleUnderLock(
        ConductorParallelAcceptanceAttempt attempt,
        string detail,
        ConductorEvidenceSupersessionCause supersessionCause)
    {
        var current = TryReadAttemptFile(attempt.MetadataPath);
        if (current is null ||
            !string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal) ||
            IsReconciled(current))
        {
            return false;
        }

        var decision = FocusedEvidenceAttemptTransitions.Apply(
            FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
            new FocusedEvidenceAttemptTransitions.Invalidate(detail, supersessionCause), _utcNow());
        if (decision.Result != FocusedEvidenceAttemptTransitions.Result.Applied)
            return false;
        // A failed append must leave the terminal metadata eligible for a retry.
        if (current.RecordedGateProvenance(attempt.AttemptId) is not null)
            AcceptanceGateOutcomeLedger.Invalidate(current.ResultPath[..^".result.json".Length]);
        WriteAttemptFile(decision.State.Attempt!);
        return true;
    }

    private void CompleteSupersession(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceAttempt successor)
    {
        ConductorParallelAcceptanceAttempt superseded;
        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath) ?? attempt;
            var decision = FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                new FocusedEvidenceAttemptTransitions.Supersede(successor.AttemptId), _utcNow());
            if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Rejected)
                throw new InvalidOperationException($"Attempt '{current.AttemptId}' already has a different successor.");
            superseded = decision.State.Attempt!;
            if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Applied)
                WriteAttemptFile(superseded);
        }

        // The old terminal event must be durable before the successor start is visible.
        EmitEvidenceEnd(superseded);
    }

    private bool TryBuildDurablePassedCompletion(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        out ConductorParallelAcceptanceAttemptDecision decision)
    {
        decision = null!;
        var latest = (TryReadAttemptFile(attempt.MetadataPath) ?? attempt) with
        {
            MetadataPath = attempt.MetadataPath
        };
        if (latest.Outcome != ConductorParallelAcceptanceAttemptOutcome.Passed ||
            string.Equals(latest.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal))
        {
            return false;
        }

        var effectiveCandidate = ConductorParallelAcceptanceCandidate.Create(
            candidate.Goal,
            latest.SlotIndex,
            latest.ScopePaths ?? candidate.ScopePaths,
            latest.BranchHeadSha ?? candidate.BranchHeadSha,
            latest.MainHeadSha ?? candidate.MainHeadSha);
        var run = ConductorParallelAcceptanceRunResult.Accepted(
            effectiveCandidate,
            new AcceptanceVerificationSummary(
                true,
                [],
                BranchHeadSha: latest.BranchHeadSha,
                MainHeadSha: latest.MainHeadSha,
                TestResultPaths: latest.TestResultPaths));
        decision = PersistResultCandidate(latest, run, verifierResultRecorded: latest.ReplayRejectedVerifierResultRecorded);
        return true;
    }

    private ConductorParallelAcceptanceAttemptDecision PersistResultCandidate(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceRunResult run,
        bool verifierResultRecorded,
        ConductorParallelAcceptanceRunArtifact? artifact = null)
    {
        ConductorParallelAcceptanceAttempt updated;
        lock (MetadataWriteGate)
        {
            var current = (TryReadAttemptFile(attempt.MetadataPath) ?? attempt) with
            {
                MetadataPath = attempt.MetadataPath
            };
            if (!string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
            {
                return ConductorParallelAcceptanceAttemptDecision.Completed(current, run);
            }

            var completed = current;
            if (current.Kind == PreReviewEvidenceDispatchKind)
            {
                var decision = FocusedEvidenceAttemptTransitions.Apply(
                    FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                    new FocusedEvidenceAttemptTransitions.ResultObserved(
                        OutcomeFor(run, current.Kind), current.Detail ?? AcceptanceRunDetail(run),
                        run.FocusedEvidence?.OutcomeReason), _utcNow());
                if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Rejected)
                    return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
                if (decision.Result == FocusedEvidenceAttemptTransitions.Result.Replay)
                    return EnsureRepeatRunMeasurement(ConductorParallelAcceptanceAttemptDecision.Completed(current, run));
                completed = decision.State.Attempt!;
                if (completed.Outcome == ConductorParallelAcceptanceAttemptOutcome.Failed && artifact is not null)
                {
                    completed = completed with
                    {
                        ReplayResultFingerprint = HashReplayResult(JsonSerializer.Serialize(artifact, JsonOptions)),
                        OriginalFocusedReceipt = CaptureOriginalFocusedReceipt(current, run)
                    };
                }
            }
            else
            {
                completed = current with
                {
                    Outcome = current.Outcome == ConductorParallelAcceptanceAttemptOutcome.Running
                        ? OutcomeFor(run, current.Kind) : current.Outcome,
                    CompletedAt = current.CompletedAt ?? _utcNow(),
                    LastHeartbeatAt = _utcNow(),
                    Detail = current.Detail ?? AcceptanceRunDetail(run)
                };
            }
            updated = WithTerminalTransientFailure(current, completed with
            {
                BranchHeadSha = run.Candidate.BranchHeadSha,
                MainHeadSha = run.Candidate.MainHeadSha,
                TestResultPaths = ResultTestPaths(run) ?? current.TestResultPaths,
                ReplayRejectedVerifierResultRecorded = current.ReplayRejectedVerifierResultRecorded ||
                    (current.ReplayRejectedPriorAttemptId is not null && verifierResultRecorded)
            }, run);
            WriteAttemptFile(updated);
        }

        return EnsureRepeatRunMeasurement(ConductorParallelAcceptanceAttemptDecision.Completed(updated, run));
    }

    private ConductorParallelAcceptanceAttemptDecision EnsureRepeatRunMeasurement(
        ConductorParallelAcceptanceAttemptDecision decision)
    {
        var attempt = decision.Attempt;
        if (decision.RepeatRunMeasurement is not null)
            return decision;

        if (!attempt.ReplayRejectedVerifierResultRecorded &&
            attempt.ReplayRejectedPriorAttemptId is not null &&
            attempt.SupersedingMainHeadSha is not null)
        {
            // The stopped holder may have published its result before it wrote terminal metadata.
            attempt = RecoverSupersededVerifierResult(attempt);
        }

        if (!attempt.ReplayRejectedVerifierResultRecorded)
            return decision;

        var measurement = GateReceiptRepeatRunMeasurement.FromCompletedAttempt(attempt);
        // Leave the result unreconciled if the required append needs to be retried.
        if (_conductEventLogWriter?.AppendRequired(GateReceiptRepeatRunMeasurement.EventKind,
                attempt.GoalId, measurement.EventDetail(), attempt.CompletedAt, measurement.EventId) == false)
            return ConductorParallelAcceptanceAttemptDecision.Running(attempt);

        return decision with { Attempt = attempt, RepeatRunMeasurement = measurement };
    }

    private ConductorParallelAcceptanceAttempt RecoverSupersededVerifierResult(
        ConductorParallelAcceptanceAttempt attempt)
    {
        ConductorParallelAcceptanceRunArtifact? artifact;
        try
        {
            artifact = JsonSerializer.Deserialize<ConductorParallelAcceptanceRunArtifact>(
                ReadAllTextSharedWithRetry(attempt.ResultPath), JsonOptions);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return attempt;
        }
        catch (JsonException ex)
        {
            TryAppendAttemptLog(attempt.StderrPath, $"Could not recover superseded verifier result: {ex.Message}{Environment.NewLine}");
            return attempt;
        }

        if (artifact is not { Kind: "accepted", Acceptance: not null })
            return attempt;

        lock (MetadataWriteGate)
        {
            var current = ReadCanonicalAttempt(attempt.MetadataPath, attempt.GoalId);
            if (current.AttemptId != attempt.AttemptId)
                throw new InvalidDataException("Superseded acceptance attempt changed before verifier result recovery.");
            if (current.ReplayRejectedVerifierResultRecorded)
                return current;

            var updated = current with { ReplayRejectedVerifierResultRecorded = true };
            WriteAttemptFile(updated);
            return updated;
        }
    }

    private const string ProcessHandleFaultKind = "process-handle-fault";
    private const string ProcessHandleRetryDetailPrefix = ProcessHandleFaultKind + " (re-gate): ";
    private const string ProcessHandleExhaustedDetailPrefix = ProcessHandleFaultKind + " (retry cap reached): ";

    private ConductorParallelAcceptanceAttempt WithTerminalTransientFailure(
        ConductorParallelAcceptanceAttempt current,
        ConductorParallelAcceptanceAttempt terminal,
        ConductorParallelAcceptanceRunResult run)
    {
        if (current.TransientFailureCount > 0)
        {
            return terminal;
        }

        if (terminal.Outcome == ConductorParallelAcceptanceAttemptOutcome.Failed &&
            run.Acceptance is null && ProcessHandleFaultFor(run.Exception) is { } fault)
        {
            var prior = CountConsecutiveTransientFailures(current);
            var canRegate = prior < ConductorBatchLoop.ParallelAcceptanceTransientFailureCap;
            return terminal with
            {
                // Keep the pre-charge decision available when a result is replayed.
                Detail = (canRegate ? ProcessHandleRetryDetailPrefix : ProcessHandleExhaustedDetailPrefix) + fault.Message,
                TransientFailureCount = canRegate ? prior + 1 : prior
            };
        }

        return IsBoundedTransientFailure(terminal.Outcome, terminal.Detail)
            ? terminal with { TransientFailureCount = CountConsecutiveTransientFailures(current) + 1 }
            : terminal;
    }

    internal static bool CanRegateProcessHandleFault(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.TransientFailureCount < ConductorBatchLoop.ParallelAcceptanceTransientFailureCap ||
        attempt.TransientFailureCount == ConductorBatchLoop.ParallelAcceptanceTransientFailureCap &&
            attempt.Detail?.StartsWith(ProcessHandleRetryDetailPrefix, StringComparison.Ordinal) == true;

    private ConductorParallelAcceptanceAttemptDecision MarkCorrupt(
        ConductorParallelAcceptanceAttempt attempt,
        string detail) =>
        PersistObservedApparatusFailure(attempt, ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts, detail, transient: false);

    private ConductorParallelAcceptanceAttemptDecision MarkTransientArtifactReadFailure(
        ConductorParallelAcceptanceAttempt attempt,
        string detail) =>
        PersistObservedApparatusFailure(attempt, ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts, detail, transient: true);

    private ConductorParallelAcceptanceAttemptDecision PersistObservedApparatusFailure(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceAttemptOutcome outcome,
        string detail,
        bool transient)
    {
        ConductorParallelAcceptanceAttempt terminal;
        lock (MetadataWriteGate)
        {
            var current = (TryReadAttemptFile(attempt.MetadataPath) ?? attempt) with { MetadataPath = attempt.MetadataPath };
            if (current.AttemptId != attempt.AttemptId)
                return ConductorParallelAcceptanceAttemptDecision.Running(current);
            if (outcome == ConductorParallelAcceptanceAttemptOutcome.ProcessDied && HasPublishedFocusedEvidence(current))
                return ConductorParallelAcceptanceAttemptDecision.Running(current);
            var decision = FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                new FocusedEvidenceAttemptTransitions.ApparatusFailed(outcome, detail), _utcNow());
            if (decision.Result != FocusedEvidenceAttemptTransitions.Result.Applied)
                return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(current);
            terminal = decision.State.Attempt!;
            if (transient)
                terminal = terminal with { TransientFailureCount = CountConsecutiveTransientFailures(current) + 1 };
            WriteAttemptFile(terminal);
            if (outcome == ConductorParallelAcceptanceAttemptOutcome.ProcessDied)
                AppendTerminalAttemptEvent(terminal);
        }
        EmitEvidenceEnd(terminal);
        return ConductorParallelAcceptanceAttemptDecision.TerminalWithoutRun(terminal);
    }

    private ConductorParallelAcceptanceAttempt CreateAttempt(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorAutonomyPolicy policy,
        string dispatchKind,
        string? focusedEvidenceRequest,
        ConductorFocusedEvidenceRequestContext? requestContext,
        AcceptanceStableSlotExhaustionPolicy stableSlotExhaustionPolicy,
        PreReviewEvidenceRelaunchProvenance? relaunchProvenance = null)
    {
        var startedAt = _utcNow();
        var rawId = $"{candidate.GoalPrefix}-{candidate.SlotIndex}-{startedAt:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        var id = rawId[..Math.Min(64, rawId.Length)];
        var directory = Path.Combine(_rootDirectory, candidate.Goal.Id.Value);
        Directory.CreateDirectory(directory);
        var ordinal = AllocateOrdinal(directory);
        var prefix = Path.Combine(directory, id);
        var focusedMembers = focusedEvidenceRequest?
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var focusedBatchId = requestContext?.BatchId ?? (focusedMembers is { Length: > 0 }
            ? "evidence-batch-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{candidate.Goal.Id.Value}:{candidate.BranchHeadSha}:{focusedEvidenceRequest}")))
                .ToLowerInvariant()[..16]
            : null);
        return new ConductorParallelAcceptanceAttempt(
            id,
            candidate.Goal.Id.Value,
            candidate.GoalPrefix,
            candidate.SlotIndex,
            candidate.BranchHeadSha,
            candidate.MainHeadSha,
            startedAt,
            startedAt,
            Environment.ProcessId,
            ConductorParallelAcceptanceAttemptOutcome.Running,
            prefix + ".out.log",
            prefix + ".err.log",
            prefix + ".exit.txt",
            prefix + ".heartbeat.json",
            prefix + ".result.json",
            prefix + ".attempt.json",
            _executionDirectory,
            policy.Name,
            candidate.ScopePaths,
            Kind: dispatchKind,
            FocusedEvidenceRequest: focusedEvidenceRequest,
            Ordinal: ordinal,
            MonotonicStartedTimestamp: _timeProvider.GetTimestamp(),
            MonotonicTimestampFrequency: _timeProvider.TimestampFrequency,
            ConductEventLogPath: _conductEventLogWriter?.CurrentPath,
            FocusedEvidenceBatchId: focusedBatchId,
            FocusedEvidenceRunsBaselineArm: requestContext?.RunBaselineArm ?? false,
            FocusedEvidenceNegativeControl: requestContext?.NegativeControl,
            FocusedEvidenceRevertPaths: requestContext?.RevertPaths,
            FocusedEvidenceMutation: requestContext?.Mutation,
            FocusedEvidenceRepository: requestContext?.RepositoryTarget?.Key,
            CandidateEvidenceBeforeBaseline: requestContext?.CandidateEvidenceBeforeBaseline,
            FocusedEvidenceMemberRequests: focusedMembers,
            FocusedEvidenceRequestDisposition: requestContext?.RequestDispositions
                .Select(disposition => disposition.Disposition)
                .FirstOrDefault(disposition => disposition.StartsWith("executed-", StringComparison.Ordinal)),
            FindingRoundFingerprint: requestContext?.FindingRoundFingerprint,
            FocusedEvidenceReceiptId: requestContext?.ReceiptId,
            FocusedEvidenceRequestDispositions: requestContext?.RequestDispositions,
            PolicyJson: policy.ToJson(),
            StableSlotExhaustionPolicy: stableSlotExhaustionPolicy,
            ExecutionProtocol: _runInline ? "in-process" : "out-of-process",
            ConductorGenerationId: _conductorGenerationId)
        {
            BriefVersion = candidate.Goal.AuthoritativeBrief.Version,
            RelaunchProvenance = relaunchProvenance,
            IntegrationBranch = _integrationBranch,
            StateDirectory = _stateDirectory,
            ProjectName = _projectName,
            DeveloperRoundLink = dispatchKind == GateDispatchKind ? AcceptanceDeveloperRoundLink.Capture(candidate) : null,
            ReplayContextFingerprint = BuildReplayContextFingerprint(candidate.Goal),
            EffectiveManifestIdentity = dispatchKind == GateDispatchKind && _executionDirectory is not null
                ? AcceptanceAttemptManifestIdentity.Capture(
                    candidate, id, _executionDirectory, ProjectHomeDirectory) : null,
            FocusedExecutionBasisIdentity = requestContext?.ExecutionBasisIdentity,
            VerifierAssemblyIdentity = _verifierAssembliesForTests is { } assemblies
                ? AcceptanceVerifierAssemblyIdentity.Capture(assemblies.App, assemblies.Infrastructure)
                : AcceptanceVerifierAssemblyIdentity.CaptureExecuting(),
            CandidateIdentity = AcceptanceAttemptCandidateIdentity.Capture(
                candidate, _executionDirectory, focusedMembers, requestContext?.ProjectResolutionSettings, _candidateIdentityGitForTests),
            HolderContractVersion = _usesDurableHolderLease ? 1 : 0,
            HolderCandidateKey = _usesDurableHolderLease ? candidate.CandidateKey : null
        };
    }

    private static int AllocateOrdinal(string directory)
    {
        var sequencePath = Path.Combine(directory, "attempt-sequence.txt");
        lock (MetadataWriteGate)
        {
            var current = 0;
            if (File.Exists(sequencePath))
            {
                _ = int.TryParse(File.ReadAllText(sequencePath), NumberStyles.None, CultureInfo.InvariantCulture, out current);
            }
            else
            {
                current = Directory.EnumerateFiles(directory, "*.attempt.json").Count();
            }

            var next = checked(current + 1);
            File.WriteAllText(sequencePath, next.ToString(CultureInfo.InvariantCulture));
            return next;
        }
    }

    internal ConductorParallelAcceptanceAttempt? TryReadLatest(string goalId) =>
        TryReadLatest(goalId, kind: null);

    internal ConductorParallelAcceptanceAttempt? TryReadLatest(string goalId, string? kind) =>
        ReadLatest(_rootDirectory, goalId, _utcNow, kind);

    internal static bool HasUnreconciledTerminalArtifact(ConductorParallelAcceptanceAttempt attempt) =>
        !IsReconciled(attempt) &&
        (File.Exists(attempt.ResultPath) || File.Exists(attempt.MetadataPath + AttemptRecordGroup.SettlementSuffix));

    internal static ConductorParallelAcceptanceAttempt? ReadLatest(
        string rootDirectory, string goalId, Func<DateTimeOffset> utcNow, string? kind = null)
    {
        var directory = Path.Combine(rootDirectory, goalId);
        if (!Directory.Exists(directory))
        {
            return null;
        }

        ConductorParallelAcceptanceAttempt? latest = null;
        ConductorParallelAcceptanceAttempt? latestUnreconciled = null;
        foreach (var path in Directory.EnumerateFiles(directory, "*.attempt.json"))
        {
            ConductorParallelAcceptanceAttempt? attempt;
            try
            {
                attempt = JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(
                    ReadAllTextSharedWithRetry(path),
                    JsonOptions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return new ConductorParallelAcceptanceAttempt(
                    Path.GetFileNameWithoutExtension(path),
                    goalId,
                    goalId[..Math.Min(8, goalId.Length)],
                    0,
                    null,
                    null,
                    utcNow(),
                    utcNow(),
                    0,
                    ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts,
                    path + ".out.log",
                    path + ".err.log",
                    path + ".exit.txt",
                    path + ".heartbeat.json",
                    path + ".result.json",
                    path,
                    CompletedAt: utcNow(),
                    Detail: ex.Message);
            }

            if (attempt is null || (kind is not null && !string.Equals(attempt.Kind, kind, StringComparison.Ordinal)))
            {
                continue;
            }

            // The directory enumeration is the registration authority. Metadata may be stale,
            // corrupt, or attacker-controlled; never let its serialized path redirect later writes.
            attempt = attempt with { MetadataPath = Path.GetFullPath(path) };

            latest = latest is null || attempt.StartedAt > latest.StartedAt ? attempt : latest;
            if (!IsReconciled(attempt) &&
                (latestUnreconciled is null || attempt.StartedAt > latestUnreconciled.StartedAt))
            {
                latestUnreconciled = attempt;
            }
        }

        return latestUnreconciled ?? latest;
    }

    private ConductorParallelAcceptanceAttempt ReadCanonicalAttempt(string path, string expectedGoalId)
    {
        var canonicalPath = Path.GetFullPath(path);
        var expectedDirectory = Path.GetFullPath(Path.Combine(_rootDirectory, expectedGoalId));
        if (!string.Equals(Path.GetDirectoryName(canonicalPath), expectedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Acceptance attempt metadata path '{canonicalPath}' is outside canonical goal directory '{expectedDirectory}'.");
        }

        var attempt = TryReadAttemptFile(canonicalPath) ??
            throw new InvalidDataException($"Acceptance attempt metadata '{canonicalPath}' is unreadable.");
        var expectedFileName = $"{attempt.AttemptId}.attempt.json";
        if (!string.Equals(Path.GetFileName(canonicalPath), expectedFileName, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Acceptance attempt metadata path '{canonicalPath}' is not canonical for attempt '{attempt.AttemptId}'.");
        }

        if (!string.Equals(attempt.GoalId, expectedGoalId, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Acceptance attempt '{attempt.AttemptId}' belongs to goal '{attempt.GoalId}', not canonical directory goal '{expectedGoalId}'.");
        }

        return attempt with { MetadataPath = canonicalPath };
    }

    private void Persist(ConductorParallelAcceptanceAttempt attempt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(attempt.MetadataPath) ?? _rootDirectory);
        ConductorParallelAcceptanceAttempt persisted;
        lock (MetadataWriteGate)
        {
            persisted = attempt with { LastHeartbeatAt = _utcNow() };
            WriteAttemptFile(persisted);
        }

        EmitEvidenceEnd(persisted);
    }

    private bool TryPersistTerminal(
        ConductorParallelAcceptanceAttempt attempt,
        FocusedEvidenceAttemptTransitions.ResultObserved observation,
        Func<ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceAttempt, ConductorParallelAcceptanceAttempt> enrich)
    {
        ConductorParallelAcceptanceAttempt terminal;
        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath);
            if (current is null ||
                !string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal) ||
                current.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                TryAppendAttemptLog(attempt.StderrPath, $"terminal outcome ignored because durable attempt is no longer running{Environment.NewLine}");
                return false;
            }

            var decision = FocusedEvidenceAttemptTransitions.Apply(
                FocusedEvidenceAttemptTransitions.State.FromPersisted(current),
                observation, _utcNow());
            if (decision.Result != FocusedEvidenceAttemptTransitions.Result.Applied)
                return false;
            terminal = enrich(current, decision.State.Attempt!);
            WriteAttemptFile(terminal);
        }

        EmitEvidenceEnd(terminal);
        return true;
    }

    private void EmitEvidenceStart(ConductorParallelAcceptanceAttempt attempt)
    {
        if (_conductEventLogWriter is null ||
            !string.Equals(attempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal))
        {
            return;
        }

        _conductEventLogWriter.AppendRequired(new ConductEvidenceLifecycleEvent(
            attempt.StartedAt,
            "EVIDENCE_START",
            attempt.GoalId,
            attempt.GoalId,
            attempt.AttemptId,
            attempt.Ordinal,
            $"evidence:{attempt.AttemptId}:start",
            CandidateSha: attempt.BranchHeadSha,
            Policy: attempt.PolicyName,
            BatchId: attempt.FocusedEvidenceBatchId,
            MemberRequests: attempt.FocusedEvidenceMemberRequests,
            RequestDisposition: attempt.FocusedEvidenceRequestDisposition,
            FindingRoundFingerprint: attempt.FindingRoundFingerprint,
            ReceiptId: attempt.FocusedEvidenceReceiptId,
            RequestDispositions: attempt.FocusedEvidenceRequestDispositions));
    }

    private void EmitEvidenceEnd(ConductorParallelAcceptanceAttempt attempt)
    {
        if (_conductEventLogWriter is null ||
            !string.Equals(attempt.Kind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal) ||
            attempt.Outcome is ConductorParallelAcceptanceAttemptOutcome.Running or ConductorParallelAcceptanceAttemptOutcome.Reconciled ||
            attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.StaleCandidate &&
            string.IsNullOrWhiteSpace(attempt.SupersededBy))
        {
            return;
        }

        var outcome = EvidenceOutcomeFor(attempt);
        _conductEventLogWriter.AppendRequired(new ConductEvidenceLifecycleEvent(
            attempt.CompletedAt ?? _utcNow(),
            "EVIDENCE_END",
            attempt.GoalId,
            attempt.GoalId,
            attempt.AttemptId,
            attempt.Ordinal,
            $"evidence:{attempt.AttemptId}:end",
            DurationSeconds(attempt),
            EvidenceToken(outcome),
            ExecutedTestCount(attempt.TestResultPaths),
            attempt.SupersededBy,
            attempt.SupersessionCause is { } cause ? EvidenceToken(cause) : null,
            attempt.Detail,
            CandidateSha: attempt.BranchHeadSha,
            Policy: attempt.PolicyName,
            BatchId: attempt.FocusedEvidenceBatchId,
            MemberRequests: attempt.FocusedEvidenceMemberRequests,
            RequestDisposition: attempt.FocusedEvidenceRequestDisposition,
            FindingRoundFingerprint: attempt.FindingRoundFingerprint,
            ReceiptId: attempt.FocusedEvidenceReceiptId,
            RequestDispositions: attempt.FocusedEvidenceRequestDispositions));
    }

    private object DurationSeconds(ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.MonotonicStartedTimestamp is not { } started ||
            attempt.MonotonicTimestampFrequency != _timeProvider.TimestampFrequency)
        {
            return "unknown";
        }

        try
        {
            var elapsed = _timeProvider.GetElapsedTime(started, _timeProvider.GetTimestamp());
            return elapsed < TimeSpan.Zero
                ? "unknown"
                : Math.Round(elapsed.TotalSeconds, 3, MidpointRounding.AwayFromZero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "unknown";
        }
    }

    private static object ExecutedTestCount(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return "unknown";
        }

        long total = 0;
        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(path))
                {
                    return "unknown";
                }

                var counters = XDocument.Load(path)
                    .Descendants()
                    .FirstOrDefault(element => element.Name.LocalName == "Counters");
                if (counters is null ||
                    !long.TryParse(counters.Attribute("passed")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var passed) ||
                    !long.TryParse(counters.Attribute("failed")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var failed))
                {
                    return "unknown";
                }

                total = checked(total + passed + failed);
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or OverflowException)
        {
            return "unknown";
        }
    }

    private static ConductorEvidenceAttemptOutcome EvidenceOutcomeFor(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.Outcome switch
        {
            ConductorParallelAcceptanceAttemptOutcome.Passed => ConductorEvidenceAttemptOutcome.Passed,
            ConductorParallelAcceptanceAttemptOutcome.Failed => ConductorEvidenceAttemptOutcome.Failed,
            ConductorParallelAcceptanceAttemptOutcome.StaleCandidate when !string.IsNullOrWhiteSpace(attempt.SupersededBy) =>
                ConductorEvidenceAttemptOutcome.Superseded,
            ConductorParallelAcceptanceAttemptOutcome.Faulted => ConductorEvidenceAttemptOutcome.Faulted,
            ConductorParallelAcceptanceAttemptOutcome.Cancelled => ConductorEvidenceAttemptOutcome.Cancelled,
            ConductorParallelAcceptanceAttemptOutcome.LaunchFailed => ConductorEvidenceAttemptOutcome.LaunchFailed,
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot => ConductorEvidenceAttemptOutcome.BlockedBuildSlot,
            ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock => ConductorEvidenceAttemptOutcome.BlockedBuildLock,
            ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred => ConductorEvidenceAttemptOutcome.InfrastructureDeferred,
            ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable => ConductorEvidenceAttemptOutcome.StructuralCoveragePermitUnavailable,
            ConductorParallelAcceptanceAttemptOutcome.GateEngineFault => ConductorEvidenceAttemptOutcome.GateEngineFault,
            ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts => ConductorEvidenceAttemptOutcome.CorruptArtifacts,
            ConductorParallelAcceptanceAttemptOutcome.ProcessDied => ConductorEvidenceAttemptOutcome.Unknown,
            _ => ConductorEvidenceAttemptOutcome.Unknown
        };

    private static string EvidenceToken<T>(T value) where T : struct, Enum =>
        string.Concat(value.ToString().Select((character, index) =>
            char.IsUpper(character) && index > 0 ? $"_{char.ToLowerInvariant(character)}" : char.ToLowerInvariant(character).ToString()));

    private ConductorParallelAcceptanceAttempt TryPersistOwnerProcess(
        ConductorParallelAcceptanceAttempt attempt,
        int ownerProcessId,
        SpawnProcessIdentity? launchIdentity = null,
        bool captureIdentity = true)
    {
        // The launcher supplies identity from its retained Process; the child captures itself.
        // Never manufacture the launch identity by looking up a PID after the holder has exited.
        var identity = launchIdentity ?? (captureIdentity ? AcceptanceHolderIdentity.Capture(ownerProcessId) : null);
        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath);
            if (current is null ||
                !string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal))
            {
                var missing = attempt with
                {
                    OwnerProcessId = ownerProcessId,
                    OwnerProcessStartedAt = identity?.StartedAt,
                    OwnerExecutablePath = identity?.ImagePath,
                    LastHeartbeatAt = _utcNow()
                };
                WriteAttemptFile(missing);
                return missing;
            }

            if (current.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                return current;
            }

            if (current.OwnerProcessStartedAt is { } recordedStart &&
                (current.OwnerProcessId != ownerProcessId ||
                 identity is not null && !ProcessImageResolution.SameProcess(
                     new SpawnProcessIdentity(current.OwnerProcessId, recordedStart, current.OwnerExecutablePath ?? string.Empty),
                     identity)))
                throw new InvalidOperationException("Acceptance holder identity changed while claiming the attempt.");

            var updated = current with
            {
                OwnerProcessId = ownerProcessId,
                OwnerProcessStartedAt = identity?.StartedAt ?? current.OwnerProcessStartedAt,
                OwnerExecutablePath = identity is null ? current.OwnerExecutablePath :
                    ProcessImageResolution.PreferResolved(current.OwnerExecutablePath, identity.ImagePath),
                LastHeartbeatAt = _utcNow()
            };
            WriteAttemptFile(updated);
            return updated;
        }
    }

    private static ProcessOwnerKind AttributionOwner(string kind) =>
        kind == PreReviewEvidenceDispatchKind ? ProcessOwnerKind.Evidence : ProcessOwnerKind.Gate;

    /// <summary>
    /// Adopts an orphan gate attempt left running by another conductor generation, returning the adopted
    /// attempt, or null when the attempt is not an orphan of a dead generation. Adoption refreshes the
    /// heartbeat every tick so the attempt does not read stale to any other observer, and records the
    /// adopting generation at most once, best-effort, for the reason given below.
    /// </summary>
    private ConductorParallelAcceptanceAttempt? TryAdoptOrphanAttempt(ConductorParallelAcceptanceAttempt attempt)
    {
        if (attempt.HolderContractVersion == 1)
        {
            var binding = AcceptanceHolderBinding.For(attempt);
            if (AcceptanceHolderLease.IsMissing(binding)) return null;

            try
            {
                if (attempt.OwnerProcessStartedAt is { } started && attempt.OwnerExecutablePath is { } image)
                    HolderLease.ValidateRecordedHolder(binding, new(attempt.OwnerProcessId, started, image));
                if (!HolderLease.Adopt(binding, _generationIdentity, AttributionOwner(attempt.Kind))) return null;
            }
            catch (Exception ex) when (IsMissingHolderRead(ex, binding))
            {
                return null;
            }
            catch (Exception ex) when (AcceptanceHolderLeaseFault.From(ex, binding) is { } fault)
            {
                RecordHolderHold(attempt, fault);
                return null;
            }
            // The independently locked lease is durable even while the child owns result custody.
            WriteHeartbeat(attempt, "adopted");
            return attempt;
        }
        if (!ConductorOrphanGateAttemptAdoption.ShouldAdopt(
                attempt,
                _conductorGenerationId,
                _isProcessAlive,
                File.Exists,
                _classifyHolder))
        {
            return null;
        }

        var adopted = ConductorOrphanGateAttemptAdoption.NeedsAdoptionRecord(attempt, _conductorGenerationId)
            ? TryPersistAdoption(attempt) ?? attempt
            : attempt;
        WriteHeartbeat(adopted, "adopted");
        return adopted;
    }

    /// <summary>
    /// Records the adopting generation on the attempt, or returns null when the writer lease is held.
    ///
    /// The running gate child holds that lease for its whole run, and the in-process metadata gate cannot
    /// order a write against another process. The adoption record is evidence, not the fence — the fence
    /// is the decision above, which does not depend on it — so a busy lease skips the record and retries
    /// on a later tick rather than racing the child's terminal write and clobbering a published verdict.
    /// </summary>
    private ConductorParallelAcceptanceAttempt? TryPersistAdoption(ConductorParallelAcceptanceAttempt attempt)
    {
        var goalDirectory = Path.GetDirectoryName(attempt.MetadataPath);
        if (string.IsNullOrWhiteSpace(goalDirectory))
        {
            return null;
        }

        using var artifactLease = _tryAcquireAttemptWriterLease(goalDirectory, TimeSpan.Zero);
        if (artifactLease is null)
        {
            return null;
        }

        lock (MetadataWriteGate)
        {
            var current = TryReadAttemptFile(attempt.MetadataPath);
            if (current is null ||
                !string.Equals(current.AttemptId, attempt.AttemptId, StringComparison.Ordinal) ||
                current.Outcome != ConductorParallelAcceptanceAttemptOutcome.Running)
            {
                return null;
            }

            var updated = current with
            {
                AdoptedByGenerationId = _conductorGenerationId,
                LastHeartbeatAt = _utcNow()
            };
            WriteAttemptFile(updated);
            return updated;
        }
    }

    private void WriteHeartbeat(ConductorParallelAcceptanceAttempt attempt, string state)
    {
        var now = _utcNow();
        var payload = new
        {
            kind = string.IsNullOrWhiteSpace(attempt.Kind) ? GateDispatchKind : attempt.Kind,
            pid = Environment.ProcessId,
            childPid = attempt.OwnerProcessId > 0 ? attempt.OwnerProcessId : (int?)null,
            ownedPids = attempt.OwnerProcessId > 0 ? new[] { attempt.OwnerProcessId } : Array.Empty<int>(),
            startedAt = attempt.StartedAt.ToString("O"),
            lastObservedAt = now.ToString("O"),
            lastProgressAt = now.ToString("O"),
            state,
            stdoutBytes = FileLength(attempt.StdoutPath),
            stderrBytes = FileLength(attempt.StderrPath),
            ownedCpuMs = 0L,
            exitFileExists = File.Exists(attempt.ExitCodePath)
        };

        try
        {
            var tmp = TemporarySiblingPath(attempt.HeartbeatPath);
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOptions));
            File.Move(tmp, attempt.HeartbeatPath, overwrite: true);
            _heartbeatWritten?.Invoke(attempt, state);
        }
        catch
        {
            // Heartbeat is evidence, not the gate result.
        }
    }

    private ConductorParallelAcceptanceOwnedProcessLaunchResult LaunchExternalOwnedProcess(
        ConductorParallelAcceptanceOwnedProcessLaunch launch)
    {
        HandleListLaunchedProcess process;
        try
        {
            var startInfo = BuildOwnedProcessStartInfo(launch.Attempt, buildStorageRoot: launch.BuildStorageRoot);
            process = HandleListProcessLauncher.StartSuppressed(startInfo)
                ?? throw new InvalidOperationException("failed to start acceptance attempt process");
        }
        catch
        {
            if (launch.Attempt.HolderContractVersion == 1)
                HolderLease.CancelUnstartedLaunch(AcceptanceHolderBinding.For(launch.Attempt), _generationIdentity);
            throw;
        }
        var processId = process.Id;
        using var identityProcess = process.AttachProcess();
        var identity = SpawnProcessIdentityReader.ReadForRegistration(identityProcess).Identity;
        try { DetachOwnedProcessStreams(process, launch.Attempt); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Startup pipe failure is not a failed OS launch. Preserve the durable holder claim.
        }
        return new ConductorParallelAcceptanceOwnedProcessLaunchResult(processId, identity?.StartedAt, identity?.ImagePath);
    }

    internal static ProcessStartInfo BuildOwnedProcessStartInfo(
        ConductorParallelAcceptanceAttempt attempt,
        DotnetBuildStorageRoot? buildStorageRoot,
        string? executable = null,
        IReadOnlyList<string>? commandLineArgs = null)
    {
        if (string.IsNullOrWhiteSpace(attempt.ExecutionDirectory))
        {
            throw new InvalidOperationException("acceptance attempt execution directory was not recorded");
        }

        executable ??= Environment.ProcessPath ?? "dotnet";
        commandLineArgs ??= Environment.GetCommandLineArgs();
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = attempt.ExecutionDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            commandLineArgs.Count > 0)
        {
            startInfo.ArgumentList.Add(commandLineArgs[0]);
        }

        startInfo.ArgumentList.Add(OwnedProcessSubcommandName);
        startInfo.ArgumentList.Add(attempt.MetadataPath);
        // The owned lane process takes the stable-slot lease and produces the landing verdict itself. Scrubbing
        // only its test grandchildren is too late for lease-cleanup hatches and acceptance-scope overrides.
        GoalAcceptanceVerifier.ConfigureHermeticVerificationEnvironment(
            startInfo.Environment,
            attempt.ExecutionDirectory);
        CrosswalkExecutableComposition.PropagateDataRoot(startInfo.Environment);
        var attemptPolicy = ResolveAttemptPolicy(attempt);
        BuildGcEnvironment.Apply(startInfo.Environment, BuildGcEnvironment.For(attemptPolicy));
        AcceptanceHalfHostLaneEnvironment.Apply(startInfo.Environment, attemptPolicy);
        if (buildStorageRoot is { } storageRoot)
        {
            // This attempt selects the namespace; the child and its build descendants
            // need the same value after ambient verification overrides are scrubbed.
            startInfo.Environment[DotnetBuildEnvironmentManager.IsolatedRootOverrideVariable] = storageRoot.RootPath;
        }
        return startInfo;
    }

    private static void DetachOwnedProcessStreams(HandleListLaunchedProcess process, ConductorParallelAcceptanceAttempt attempt)
    {
        var processId = process.Id;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                TryAppend(attempt.StdoutPath, e.Data + Environment.NewLine);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                TryAppend(attempt.StderrPath, e.Data + Environment.NewLine);
            }
        };
        process.Exited += (_, _) =>
        {
            if (OwnedProcessDrains.TryRemove(processId, out var completed))
            {
                completed.Dispose();
            }
        };
        process.EnableRaisingEvents = true;
        OwnedProcessDrains[processId] = process;

        try { process.StandardInput.Close(); } catch { }
        try { process.BeginOutputReadLine(); } catch { }
        try { process.BeginErrorReadLine(); } catch { }
        try
        {
            if (process.HasExited && OwnedProcessDrains.TryRemove(processId, out var completed))
            {
                completed.Dispose();
            }
        }
        catch
        {
        }
    }

    private static IReadOnlyDictionary<string, TextWriter> RedirectConsole(ConductorParallelAcceptanceAttempt attempt)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(attempt.StdoutPath) ?? ".");
        var stdout = new StreamWriter(new FileStream(attempt.StdoutPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var stderr = new StreamWriter(new FileStream(attempt.StderrPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        Console.SetOut(stdout);
        Console.SetError(stderr);
        return new Dictionary<string, TextWriter>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.GetFullPath(attempt.StdoutPath)] = Console.Out,
            [Path.GetFullPath(attempt.StderrPath)] = Console.Error
        };
    }

    private static ConductorParallelAcceptanceRunArtifact ToArtifact(ConductorParallelAcceptanceRunResult run)
    {
        if (run.Exception is { } exception && run.Acceptance is not { Passed: false })
        {
            var registrationMessage = WorkerRegistrationFaultMessage(exception);
            var artifact = AcceptanceAttemptResultRecord.ForFault(exception,
                registrationMessage ?? exception.Message,
                run.Candidate.BranchHeadSha, run.Candidate.MainHeadSha);
            if (artifact.FaultKind != "exception")
            {
                return artifact;
            }

            var processHandleFault = run.Acceptance is null ? ProcessHandleFaultFor(exception) : null;
            var diagnosticFault = processHandleFault ?? exception;
            return artifact with
            {
                FaultKind = processHandleFault is null ? artifact.FaultKind : ProcessHandleFaultKind,
                FaultMessage = processHandleFault?.Message ?? artifact.FaultMessage,
                FaultType = diagnosticFault.GetType().FullName,
                FaultStack = diagnosticFault.StackTrace
            };
        }

        if (run.EarlyResult is { Outcome: var outcome })
        {
            return outcome switch
            {
                ConductorAdvanceOutcome.Held held => EarlyArtifact("early-held", held.State, held.Reason, run),
                ConductorAdvanceOutcome.Escalated escalated => EarlyArtifact("early-escalated", escalated.State, escalated.Reason, run),
                ConductorAdvanceOutcome.Done done => EarlyArtifact("early-done", done.State, run.EarlyOutcome?.Detail, run),
                ConductorAdvanceOutcome.Executed executed => EarlyArtifact("early-executed", executed.FromState, executed.Description, run),
                _ => new("fault", "exception", "unknown early acceptance result", null, null, null, run.Candidate.BranchHeadSha, run.Candidate.MainHeadSha, null, null)
            };
        }

        if (run.FocusedEvidence is not null)
        {
            return new ConductorParallelAcceptanceRunArtifact(
                "focused-evidence",
                null,
                null,
                null,
                null,
                null,
                run.Candidate.BranchHeadSha,
                run.Candidate.MainHeadSha,
                null,
                null,
                FocusedEvidence: run.FocusedEvidence);
        }

        return new ConductorParallelAcceptanceRunArtifact(
            "accepted",
            null,
            null,
            null,
            null,
            run.Acceptance,
            run.Candidate.BranchHeadSha,
            run.Candidate.MainHeadSha,
            null,
            null);
    }

    private static ConductorParallelAcceptanceRunArtifact EarlyArtifact(
        string kind,
        GoalLifecycleState state,
        string? message,
        ConductorParallelAcceptanceRunResult run) =>
        new(
            kind,
            null,
            null,
            state.ToString(),
            message,
            null,
            run.Candidate.BranchHeadSha,
            run.Candidate.MainHeadSha,
            run.EarlyOutcome?.Kind,
            run.EarlyOutcome?.Detail);

    private static ConductorParallelAcceptanceRunResult FromArtifact(
        ConductorParallelAcceptanceCandidate candidate,
        ConductorParallelAcceptanceRunArtifact artifact)
    {
        var effectiveCandidate = ConductorParallelAcceptanceCandidate.Create(
            candidate.Goal,
            candidate.SlotIndex,
            candidate.ScopePaths,
            artifact.BranchHeadSha ?? candidate.BranchHeadSha,
            artifact.MainHeadSha ?? candidate.MainHeadSha);

        return artifact.Kind switch
        {
            "accepted" when artifact.Acceptance is not null =>
                ConductorParallelAcceptanceRunResult.Accepted(effectiveCandidate, artifact.Acceptance),
            "focused-evidence" when artifact.FocusedEvidence is not null =>
                ConductorParallelAcceptanceRunResult.Focused(effectiveCandidate, artifact.FocusedEvidence),
            "early-held" => ConductorParallelAcceptanceRunResult.Early(
                effectiveCandidate,
                new ConductorAdvanceResult(
                    effectiveCandidate.Goal.Id.Value,
                    effectiveCandidate.GoalPrefix,
                    string.Empty,
                    new ConductorAdvanceOutcome.Held(ParseState(artifact.State), artifact.Message ?? "held")),
                RehydrateEarlyOutcome(artifact)),
            "early-escalated" => ConductorParallelAcceptanceRunResult.Early(
                effectiveCandidate,
                new ConductorAdvanceResult(
                    effectiveCandidate.Goal.Id.Value,
                    effectiveCandidate.GoalPrefix,
                    string.Empty,
                    new ConductorAdvanceOutcome.Escalated(ParseState(artifact.State), artifact.Message ?? "escalated")),
                RehydrateEarlyOutcome(artifact)),
            "early-done" => ConductorParallelAcceptanceRunResult.Early(
                effectiveCandidate,
                new ConductorAdvanceResult(
                    effectiveCandidate.Goal.Id.Value,
                    effectiveCandidate.GoalPrefix,
                    string.Empty,
                    new ConductorAdvanceOutcome.Done(ParseState(artifact.State))),
                RehydrateEarlyOutcome(artifact)),
            "early-executed" => ConductorParallelAcceptanceRunResult.Early(
                effectiveCandidate,
                new ConductorAdvanceResult(
                    effectiveCandidate.Goal.Id.Value,
                    effectiveCandidate.GoalPrefix,
                    string.Empty,
                    new ConductorAdvanceOutcome.Executed(ParseState(artifact.State), artifact.Message ?? "executed")),
                RehydrateEarlyOutcome(artifact)),
            "fault" => ConductorParallelAcceptanceRunResult.Fault(effectiveCandidate, RehydrateFault(artifact)),
            _ => throw new InvalidOperationException("unrecognized acceptance attempt result artifact")
        };
    }

    private static ConductorParallelAcceptanceEarlyOutcome? RehydrateEarlyOutcome(
        ConductorParallelAcceptanceRunArtifact artifact) =>
        string.IsNullOrWhiteSpace(artifact.EarlyOutcomeKind)
            ? null
            : new ConductorParallelAcceptanceEarlyOutcome(
                artifact.EarlyOutcomeKind,
                ParseState(artifact.State),
                artifact.EarlyOutcomeDetail ?? artifact.Message ?? artifact.EarlyOutcomeKind);

    private static Exception RehydrateFault(ConductorParallelAcceptanceRunArtifact artifact) =>
        artifact.FaultKind switch
        {
            "identity-stale" => new AcceptanceExecutionIdentityChangedException(
                artifact.FaultMessage ?? "acceptance identity changed", isChangedIdentity: true),
            "blocked-build-slot" => new DotnetBuildSlotsBusyException(
                new DotnetBuildLeaseAcquisition.SlotsBusy("background-acceptance", [])),
            "blocked-build-lock" => new BuildLockBlockedException(
                new BuildLockAttribution("unknown", [], "background-acceptance", "acceptance", "background-acceptance")),
            "structural-coverage-permit-unavailable" when
                artifact.InfrastructureReasonCode == "structural-coverage-permit-unavailable" =>
                new AcceptanceInfrastructureDeferredException(
                    artifact.InfrastructureReasonCode,
                    artifact.InfrastructureExitCode,
                    artifact.InfrastructureOutputTail ?? artifact.FaultMessage,
                    artifact.InfrastructureBuildLockAttribution),
            "structural-coverage-permit-unavailable" =>
                throw new InvalidDataException("Structural coverage permit fault has inconsistent reason code."),
            "infrastructure-deferred" => new AcceptanceInfrastructureDeferredException(
                artifact.InfrastructureReasonCode ?? "background-acceptance-infrastructure-unavailable",
                artifact.InfrastructureExitCode,
                artifact.InfrastructureOutputTail ?? artifact.FaultMessage,
                artifact.InfrastructureBuildLockAttribution),
            "gate-engine-fault" => AcceptanceGateEngineException.Rehydrate(
                artifact.FaultMessage,
                artifact.FaultType,
                artifact.FaultStack,
                artifact.GatePhase,
                artifact.GateTarget),
            "cancelled" => new OperationCanceledException(artifact.FaultMessage),
            _ => new RecordedAcceptanceFault(
                artifact.FaultMessage ?? "background acceptance failed",
                artifact.FaultType,
                artifact.FaultStack,
                artifact.FaultKind == ProcessHandleFaultKind)
        };

    private static GoalLifecycleState ParseState(string? value) =>
        Enum.TryParse<GoalLifecycleState>(value, out var state) ? state : GoalLifecycleState.Verified;

    private static ConductorParallelAcceptanceAttemptOutcome OutcomeFor(
        ConductorParallelAcceptanceRunResult run,
        string dispatchKind)
    {
        if (run.Acceptance is { Passed: false })
        {
            return ConductorParallelAcceptanceAttemptOutcome.Failed;
        }

        if (run.Exception is DotnetBuildSlotsBusyException)
        {
            return ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot;
        }

        if (run.Exception is BuildLockBlockedException)
        {
            return ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock;
        }

        if (run.Exception is AcceptanceInfrastructureDeferredException
            { ReasonCode: "structural-coverage-permit-unavailable" })
        {
            return ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable;
        }

        if (run.Exception is AcceptanceInfrastructureDeferredException)
        {
            return ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred;
        }

        if (run.Exception is AcceptanceGateEngineException)
        {
            return ConductorParallelAcceptanceAttemptOutcome.GateEngineFault;
        }

        if (run.Exception is OperationCanceledException)
        {
            return ConductorParallelAcceptanceAttemptOutcome.Cancelled;
        }

        if (run.Exception is not null)
        {
            return FaultOutcomeFor(dispatchKind);
        }

        if (run.EarlyResult is not null)
        {
            return run.EarlyResult.WasEscalated
                ? ConductorParallelAcceptanceAttemptOutcome.Failed
                : ConductorParallelAcceptanceAttemptOutcome.Passed;
        }

        if (run.FocusedEvidence is not null)
        {
            return run.FocusedEvidence.Passed
                ? ConductorParallelAcceptanceAttemptOutcome.Passed
                : ConductorParallelAcceptanceAttemptOutcome.Failed;
        }

        return run.Acceptance?.Passed == true
            ? ConductorParallelAcceptanceAttemptOutcome.Passed
            : ConductorParallelAcceptanceAttemptOutcome.Failed;
    }

    private static ConductorParallelAcceptanceAttemptOutcome FaultOutcomeFor(string dispatchKind) =>
        string.Equals(dispatchKind, PreReviewEvidenceDispatchKind, StringComparison.Ordinal)
            ? ConductorParallelAcceptanceAttemptOutcome.Faulted
            : ConductorParallelAcceptanceAttemptOutcome.Failed;

    private static bool IsTerminalWithoutRunOutcome(ConductorParallelAcceptanceAttemptOutcome outcome) =>
        outcome is ConductorParallelAcceptanceAttemptOutcome.StaleCandidate
            or ConductorParallelAcceptanceAttemptOutcome.ProcessDied
            or ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts
            or ConductorParallelAcceptanceAttemptOutcome.Cancelled
            or ConductorParallelAcceptanceAttemptOutcome.BlockedBuildSlot
            or ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock
            or ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred
            or ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable
            or ConductorParallelAcceptanceAttemptOutcome.LaunchFailed;

    private static bool IsReconciled(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.ReconciledAt.HasValue ||
        attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Reconciled;

    private static string AcceptanceRunDetail(ConductorParallelAcceptanceRunResult run)
    {
        if (run.Exception is not null && run.Acceptance is not { Passed: false })
        {
            return WorkerRegistrationFaultMessage(run.Exception) ?? run.Exception.Message;
        }

        if (run.EarlyResult is not null)
        {
            return run.EarlyOutcome?.Detail ?? run.EarlyResult.Outcome.ToString() ?? "early result";
        }

        if (run.FocusedEvidence is not null)
        {
            return run.FocusedEvidence.Summary;
        }

        return run.Acceptance?.Passed == true ? "acceptance passed" : "acceptance failed";
    }

    private static IReadOnlyList<string>? ResultTestPaths(ConductorParallelAcceptanceRunResult run) =>
        run.Acceptance?.TestResultPaths ?? run.FocusedEvidence?.Checks
            .SelectMany(check => check.TestResultPaths ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static void WriteResult(string path, ConductorParallelAcceptanceRunArtifact artifact) =>
        AcceptanceAttemptResultRecord.Write(path, artifact);

    private static string TemporarySiblingPath(string path) =>
        $"{path}.{Guid.NewGuid():N}.tmp";

    internal ConductorParallelAcceptanceAttempt CreateAttemptForTests(
        ConductorParallelAcceptanceCandidate candidate, string? focusedEvidenceRequest = null)
    {
        var attempt = CreateAttempt(
            candidate,
            ConductorAutonomyPolicy.Permissive,
            focusedEvidenceRequest is null ? GateDispatchKind : PreReviewEvidenceDispatchKind,
            focusedEvidenceRequest,
            requestContext: null,
            AcceptanceStableSlotExhaustionPolicy.Fail);
        Persist(attempt);
        return attempt;
    }

    internal static ConductorParallelAcceptanceAttempt? TryReadAttemptFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var attempt = JsonSerializer.Deserialize<ConductorParallelAcceptanceAttempt>(
                ReadAllTextSharedWithRetry(path),
                JsonOptions);
            return attempt is null
                ? null
                : attempt with { MetadataPath = Path.GetFullPath(path) };
        }
        catch
        {
            return null;
        }
    }

    private void WriteAttemptFile(ConductorParallelAcceptanceAttempt attempt)
    {
        if (File.Exists(attempt.MetadataPath))
        {
            WriteAttemptMetadata(attempt);
            return;
        }

        _liveAttemptIndex.PublishBeforeFirstMetadata(new(attempt.GoalId, attempt.AttemptId), attempt.MetadataPath,
            () => WriteAttemptMetadata(attempt));
    }

    private static void WriteAttemptMetadata(ConductorParallelAcceptanceAttempt attempt)
    {
        var payload = JsonSerializer.Serialize(attempt, JsonOptions);
        for (var retry = 0; ; retry++)
        {
            var tmp = TemporarySiblingPath(attempt.MetadataPath);
            WriteAllTextDurable(tmp, payload);
            try
            {
                File.Move(tmp, attempt.MetadataPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && retry < 10)
            {
                try { File.Delete(tmp); } catch { }
                Thread.Sleep(TimeSpan.FromMilliseconds(25 * (retry + 1)));
            }
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        switch (ProcessLivenessProbe.Probe(processId))
        {
            case ProcessLiveness.Live:
                return true;
            case ProcessLiveness.Exited:
                return false;
            case ProcessLiveness.Unknown:
                Trace.TraceWarning($"{nameof(ConductorParallelAcceptanceAttemptCoordinator)}: liveness unknown for pid {processId}. Preserving the acceptance attempt.");
                return true;
            default:
                throw new InvalidOperationException("Unexpected process liveness result.");
        }
    }

    private static long FileLength(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return 0L;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length;
        }
        catch
        {
            return 0L;
        }
    }

    private static void TryWriteExit(string path, int exitCode)
    {
        try { File.WriteAllText(path, exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        catch { }
    }

    private static void WriteTerminalExitReceipt(
        ConductorParallelAcceptanceAttempt attempt,
        bool claimedTerminal,
        int claimedExitCode)
    {
        if (claimedTerminal)
        {
            TryWriteExit(attempt.ExitCodePath, claimedExitCode);
            return;
        }

        if (File.Exists(attempt.ExitCodePath))
        {
            return;
        }

        // Terminal metadata and the attempt exit receipt have different owners. Losing the metadata
        // claim preserves the parent's decision, but does not change this completion path's exit claim.
        TryWriteExit(attempt.ExitCodePath, claimedExitCode);
    }

    private void AppendAttemptLog(string path, string text)
    {
        if (_attemptLogWriters is not null &&
            _attemptLogWriters.TryGetValue(Path.GetFullPath(path), out var writer))
        {
            writer.Write(text);
            writer.Flush();
            return;
        }

        File.AppendAllText(path, text);
    }

    private void TryAppendAttemptLog(string path, string text)
    {
        try { AppendAttemptLog(path, text); }
        catch { }
    }

    private static void TryAppend(string path, string text)
    {
        try { File.AppendAllText(path, text); }
        catch { }
    }

    private int CountConsecutiveTransientFailures(ConductorParallelAcceptanceAttempt attempt)
        => TransientFailureCount(ReadNewestCandidateAttempt(
            Path.GetDirectoryName(attempt.MetadataPath), attempt.CandidateKey, attempt.AttemptId));

    internal int CountPendingTransientRetries(ConductorParallelAcceptanceCandidate candidate)
    {
        var latest = ReadNewestCandidateAttempt(
            Path.Combine(_rootDirectory, candidate.Goal.Id.Value), candidate.CandidateKey);
        return latest is not null && IsReconciled(latest) ? TransientFailureCount(latest) : 0;
    }

    internal bool TryReadWorkspaceProbeBackoff(
        ConductorParallelAcceptanceCandidate candidate, out DateTimeOffset notBefore)
    {
        notBefore = default;
        var latest = ReadNewestCandidateAttempt(
            Path.Combine(_rootDirectory, candidate.Goal.Id.Value), candidate.CandidateKey);
        if (latest is null || !IsReconciled(latest) ||
            latest.Outcome != ConductorParallelAcceptanceAttemptOutcome.Failed ||
            latest.TransientFailureCount is not (1 or 2) || latest.CompletedAt is not { } completedAt ||
            WorkspaceProbeFaultClassifier.Classify(latest.Detail) != WorkspaceProbeFaultKind.HostContentionTimeout)
            return false;

        notBefore = WorkspaceProbeFaultClassifier.NotBefore(completedAt, latest.TransientFailureCount);
        return _utcNow() < notBefore;
    }

    private static int TransientFailureCount(ConductorParallelAcceptanceAttempt? attempt) =>
        attempt is not null && IsTransientTerminalFailure(attempt)
            ? Math.Max(1, attempt.TransientFailureCount) : 0;

    private static ConductorParallelAcceptanceAttempt? ReadNewestCandidateAttempt(
        string? directory, string candidateKey, string? excludedAttemptId = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return null;
        }

        return Directory.EnumerateFiles(directory, "*.attempt.json")
            .Select(TryReadAttemptFile)
            .OfType<ConductorParallelAcceptanceAttempt>()
            .Where(candidate =>
                string.Equals(candidate.CandidateKey, candidateKey, StringComparison.Ordinal) &&
                !string.Equals(candidate.AttemptId, excludedAttemptId, StringComparison.Ordinal))
            .OrderByDescending(candidate => candidate.StartedAt)
            .FirstOrDefault();
    }

    internal static bool IsTransientTerminalFailure(ConductorParallelAcceptanceAttempt attempt) =>
        attempt.TransientFailureCount > 0 &&
        (attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.LaunchFailed ||
            attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.CorruptArtifacts ||
            attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.ProcessDied ||
            IsBoundedTransientFailure(attempt.Outcome, attempt.Detail) ||
            attempt.Outcome == ConductorParallelAcceptanceAttemptOutcome.Failed &&
                (attempt.Detail?.StartsWith(ProcessHandleRetryDetailPrefix, StringComparison.Ordinal) == true ||
                 attempt.Detail?.StartsWith(ProcessHandleExhaustedDetailPrefix, StringComparison.Ordinal) == true));

    private static Exception? ProcessHandleFaultFor(Exception? exception) =>
        exception is not AcceptanceExecutionIdentityChangedException { IsChangedIdentity: true } &&
        WorkerRegistrationFaultMessage(exception) is null &&
        WorkspaceProbeFaultClassifier.Classify(exception?.Message) != WorkspaceProbeFaultKind.HostContentionTimeout
            ? ProcessHandleFaultClassifier.FindFault(exception)
            : null;

    internal static bool IsBoundedInfrastructureOutcome(ConductorParallelAcceptanceAttemptOutcome outcome) =>
        outcome is ConductorParallelAcceptanceAttemptOutcome.BlockedBuildLock or
            ConductorParallelAcceptanceAttemptOutcome.InfrastructureDeferred or
            ConductorParallelAcceptanceAttemptOutcome.StructuralCoveragePermitUnavailable or
            ConductorParallelAcceptanceAttemptOutcome.GateEngineFault;

    internal static WorkerRegistrationFaultDisposition ClassifyWorkerRegistrationFault(Exception? exception)
    {
        var message = WorkerRegistrationFaultMessage(exception);
        return message is null
            ? WorkerRegistrationFaultDisposition.None
            : ClassifyWorkerRegistrationFault(message);
    }

    internal static string? WorkerRegistrationFaultMessage(Exception? exception)
    {
        const int MaxInnerExceptionDepth = 8;
        for (var depth = 0; exception is not null && depth < MaxInnerExceptionDepth; depth++, exception = exception.InnerException)
        {
            var disposition = ClassifyWorkerRegistrationFault(exception.Message);
            if (disposition != WorkerRegistrationFaultDisposition.None)
            {
                return exception.Message.Trim();
            }
        }

        return null;
    }

    internal static WorkerRegistrationFaultDisposition ClassifyWorkerRegistrationFault(string? message)
    {
        const string Prefix = "worker-process-registration-failed";
        var trimmed = message?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            !trimmed.StartsWith(Prefix, StringComparison.Ordinal) ||
            trimmed.Length <= Prefix.Length ||
            trimmed[Prefix.Length] is not (':' or ';'))
        {
            return WorkerRegistrationFaultDisposition.None;
        }

        var stage = trimmed[(Prefix.Length + 1)..]
            .Split(';', StringSplitOptions.TrimEntries)
            .FirstOrDefault(segment => segment.StartsWith("stage=", StringComparison.Ordinal));
        if (stage is null)
        {
            return WorkerRegistrationFaultDisposition.Terminal;
        }

        return stage["stage=".Length..].Trim() switch
        {
            "duplicate-or-recycled-pid" or
            "owned-process-group-attachment" or
            "victim-identity-read" or
            "owner-identity-read" or
            "job-publication" or
            "process-resume" or
            "durable-registry-write" => WorkerRegistrationFaultDisposition.BoundedRetry,
            "protected-process-boundary" => WorkerRegistrationFaultDisposition.Terminal,
            _ => WorkerRegistrationFaultDisposition.Terminal
        };
    }

    private static bool IsBoundedTransientFailure(
        ConductorParallelAcceptanceAttemptOutcome outcome,
        string? detail) =>
        IsBoundedInfrastructureOutcome(outcome) ||
        outcome == ConductorParallelAcceptanceAttemptOutcome.Failed &&
            (ClassifyWorkerRegistrationFault(detail) == WorkerRegistrationFaultDisposition.BoundedRetry ||
             WorkspaceProbeFaultClassifier.Classify(detail) == WorkspaceProbeFaultKind.HostContentionTimeout);

    private bool IsHeartbeatStale(ConductorParallelAcceptanceAttempt attempt)
    {
        var observedAt = ReadHeartbeatObservedAt(attempt.HeartbeatPath) ?? attempt.LastHeartbeatAt;
        return _utcNow() - observedAt >= _recentHeartbeatGrace;
    }

    internal static DateTimeOffset? ReadHeartbeatObservedAt(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(ReadAllTextSharedWithRetry(path));
            return document.RootElement.TryGetProperty("lastObservedAt", out var observedAt) &&
                observedAt.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(observedAt.GetString(), out var parsed)
                    ? parsed
                    : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteAllTextDurable(string path, string payload)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        using var writer = new StreamWriter(stream);
        writer.Write(payload);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    private static bool IsTransientAttemptIo(Exception ex) =>
        ex is not DotnetBuildSlotsBusyException and not BuildLockBlockedException &&
        (ex is IOException or UnauthorizedAccessException or TimeoutException ||
            ex.InnerException is not null && IsTransientAttemptIo(ex.InnerException));

    private static string ReadAllTextSharedWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (IOException ex) when (IsSharingViolation(ex) && attempt < 5)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(25 * (attempt + 1)));
            }
        }
    }

    private static bool IsSharingViolation(IOException ex)
    {
        var code = ex.HResult & 0xFFFF;
        return code is 32 or 33;
    }
}
