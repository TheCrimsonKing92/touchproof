using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.Core;

public sealed record AcceptedRetryFeedback(string Message, DateTimeOffset AcceptedAt,
    CriteriaCorrectionSource Source = CriteriaCorrectionSource.Operator, RetryCorrectionObligation? Obligation = null);

public enum RetryCause
{
    Unknown,
    NewSourceFinding,
    NewTestFinding,
    CriterionEvidenceOwnerMismatch,
    EnvironmentApparatusFailure,
    ContractClarification,
    MainDriftConflict,
    ProviderInterruption,
    UnchangedContextRepeat,
    ProviderBudgetRecovery
}

public enum PaidRouteClassification
{
    Unknown,
    NonPaid,
    Paid
}

public enum RetryAdmissionDecision
{
    Allowed,
    Prevented,
    ResumedReservation,
    RecoveryEvidence
}

public enum RetryAdmissionRoute
{
    SameRole,
    EvidenceLane,
    UpstreamImplementation,
    HumanClarification,
    AcceptanceRegate,
    EnvironmentalHold,
    ReservationLease
}

public sealed record RetryContextFingerprint(int SchemaVersion, string Value)
{
    public const int CurrentSchemaVersion = 1;
}

public sealed record RetryContextFingerprintInput(
    string GoalId,
    string TaskId,
    AgentRole Role,
    string? ProviderName,
    string? ModelName,
    PaidRouteClassification PaidRoute,
    string? ReviewedCandidateSha,
    string? EffectiveCriteriaHash,
    IReadOnlyList<string> OpenFindingIdentities,
    IReadOnlyList<string> EvidenceReceiptIdentities,
    IReadOnlyList<string> RetryFeedback,
    IReadOnlyList<string> AuthoritativeDecisions,
    string? BaseIdentity,
    string? MainIdentity);

public sealed record RetryAdmissionReceipt(
    string ReceiptId,
    RetryCause Cause,
    RetryContextFingerprint Fingerprint,
    RetryAdmissionDecision Decision,
    RetryAdmissionRoute Route,
    PaidRouteClassification PaidRoute,
    DateTimeOffset LinkedDispatchAt,
    DateTimeOffset RecordedAt,
    DateTimeOffset? PriorAttemptAt = null,
    DateTimeOffset? WorkerStartedAt = null,
    string? ReservationOwnerId = null,
    DateTimeOffset? ReservationLeaseExpiresAt = null,
    DateTimeOffset? WorkerStartClaimedAt = null,
    string? CandidateSha = null,
    IReadOnlyList<string>? StableFindingIds = null,
    IReadOnlyList<string>? EvidenceIdentities = null,
    string? RequiredTaskChangeId = null,
    bool EvidenceIdentitiesTruncated = false,
    DateTimeOffset? ReservationReleasedAt = null,
    FindingEvidenceReviewContinuation? FindingEvidenceReviewContinuation = null);

public sealed record RetryAdmissionResult(
    RetryAdmissionDecision Decision,
    RetryAdmissionReceipt Receipt)
{
    public bool AllowsProcessStart => Receipt.ReservationReleasedAt is null &&
        Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation;
}

public sealed record RetryAdmissionSnapshotResult(
    GoalSnapshot Snapshot,
    RetryAdmissionResult Admission,
    IReadOnlyList<HumanInputRequestSnapshot>? HumanInputRequests = null)
{
    public RetryAdmissionDecision Decision => Admission.Decision;
    public RetryAdmissionReceipt Receipt => Admission.Receipt;
}

public sealed record RetryAdmissionStartClaimResult(
    GoalSnapshot Snapshot,
    bool Claimed);

public static class RetryAdmissionSnapshotReservation
{
    public static RetryAdmissionSnapshotResult Apply(
        GoalSnapshot snapshot,
        TaskId taskId,
        RetryContextFingerprint fingerprint,
        PaidRouteClassification paidRoute,
        RetryCause cause,
        TaskDispatchRecord preparedDispatch,
        DateTimeOffset recordedAt,
        string reservationOwnerId,
        DateTimeOffset reservationLeaseExpiresAt,
        bool reservationRecoveryConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var goal = Goal.FromSnapshot(snapshot);
        var task = goal.FindTask(taskId);
        if (preparedDispatch.FindingEvidenceReviewContinuation is { } continuation)
        {
            var prior = task.VerificationHistory.LastOrDefault();
            if (cause != RetryCause.NewTestFinding || task.RequiredRole != AgentRole.Reviewer || prior is null ||
                !continuation.AppliesTo(goal, task, prior, preparedDispatch.CandidateIdentity ?? continuation.CandidateIdentity))
                throw new InvalidOperationException("Prepared evidence continuation lost its held review decision.");
            task.RecordFindingEvidenceReviewContinuation(continuation);
        }
        var result = RetryAdmissionPolicy.Evaluate(
            task,
            fingerprint,
            paidRoute,
            cause,
            preparedDispatch.DispatchedAt,
            recordedAt,
            RetryContextFingerprintFactory.GetOpenBlockingFindings(goal),
            reservationOwnerId,
            reservationLeaseExpiresAt,
            reservationRecoveryConfirmed,
            preparedDispatch.FindingEvidenceReviewContinuation);
        result = RetryAdmissionReceiptContext.Enrich(goal, task, preparedDispatch, result);
        if (result.AllowsProcessStart)
        {
            if (result.Decision == RetryAdmissionDecision.ResumedReservation &&
                PreparedRetryReservation.FindBlockingOwner(task) is { } owner &&
                owner.LinkedDispatchAt != preparedDispatch.DispatchedAt &&
                owner.LinkedDispatchAt == result.Receipt.PriorAttemptAt &&
                PreparedRetryReservation.IsExpiredUnstarted(task, owner, recordedAt))
                task.ReleaseUnstartedRetryAdmission(owner.LinkedDispatchAt, recordedAt);
            task.BindPreparedDispatch(preparedDispatch);
        }
        task.RecordRetryAdmission(result.Receipt);
        if (!result.AllowsProcessStart)
            task.SetRetryAdmissionHold(result.Receipt.Route);
        return new RetryAdmissionSnapshotResult(goal.ToSnapshot(), result);
    }
}

/// <summary>
/// Adds the operator-facing identity needed to explain a repeat disposition.  This is kept at
/// the shared admission seam so the in-memory and SQLite reservation paths cannot diverge.
/// </summary>
public static class RetryAdmissionReceiptContext
{
    internal const int MaxEvidenceIdentities = 12;

    public static RetryAdmissionResult Enrich(
        Goal goal,
        TaskSpec heldTask,
        TaskDispatchRecord preparedDispatch,
        RetryAdmissionResult result)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(heldTask);
        ArgumentNullException.ThrowIfNull(preparedDispatch);
        ArgumentNullException.ThrowIfNull(result);

        var openFindings = RetryContextFingerprintFactory.GetOpenBlockingFindings(goal);
        var requiredTask = ResolveRequiredTaskChange(goal, heldTask, result.Receipt.Route);
        var candidateSha = preparedDispatch.ResultCommit ?? preparedDispatch.BaseCommit ??
            heldTask.LastDispatch?.ResultCommit ?? heldTask.LastDispatch?.BaseCommit ?? "unavailable";
        var evidenceIdentities = goal.Tasks
            .SelectMany(task => task.VerificationHistory)
            .SelectMany(verification => verification.FindingEvidenceReceipts ?? [])
            .Where(receipt => string.Equals(receipt.CandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase))
            .Select(receipt => receipt.ReceiptId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (preparedDispatch.FindingEvidenceReviewContinuation is { } continuation)
            return result with
            {
                Receipt = result.Receipt with
                {
                    CandidateSha = continuation.CandidateSha,
                    StableFindingIds = continuation.Selections.Select(selection => selection.FindingId).Distinct().Order(StringComparer.Ordinal).ToArray(),
                    EvidenceIdentities = continuation.Selections.Select(selection => selection.ReceiptId).Distinct().Order(StringComparer.Ordinal).ToArray(),
                    RequiredTaskChangeId = heldTask.Id.Value,
                    FindingEvidenceReviewContinuation = continuation,
                    EvidenceIdentitiesTruncated = false
                }
            };
        return result with
        {
            Receipt = result.Receipt with
            {
                CandidateSha = candidateSha,
                StableFindingIds = openFindings
                    .Select(finding => finding.StableId)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(id => id, StringComparer.Ordinal)
                    .ToArray(),
                EvidenceIdentities = evidenceIdentities.Take(MaxEvidenceIdentities).ToArray(),
                RequiredTaskChangeId = requiredTask.Id.Value,
                EvidenceIdentitiesTruncated = evidenceIdentities.Length > MaxEvidenceIdentities
            }
        };
    }

    private static TaskSpec ResolveRequiredTaskChange(
        Goal goal,
        TaskSpec heldTask,
        RetryAdmissionRoute route)
    {
        var targetRole = route switch
        {
            RetryAdmissionRoute.UpstreamImplementation => AgentRole.Developer,
            RetryAdmissionRoute.EvidenceLane => AgentRole.Tester,
            _ => heldTask.RequiredRole
        };
        return goal.Tasks
            .TakeWhile(task => task.Id != heldTask.Id)
            .LastOrDefault(task => task.RequiredRole == targetRole) ??
            goal.Tasks.LastOrDefault(task => task.RequiredRole == targetRole) ??
            heldTask;
    }
}

public static class RetryAdmissionSnapshotStartClaim
{
    public static RetryAdmissionStartClaimResult Apply(
        GoalSnapshot snapshot,
        TaskId taskId,
        DateTimeOffset linkedDispatchAt,
        string reservationOwnerId,
        DateTimeOffset workerStartedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var goal = Goal.FromSnapshot(snapshot);
        var claimed = goal.FindTask(taskId).TryClaimRetryAdmissionStart(
            linkedDispatchAt,
            reservationOwnerId,
            workerStartedAt);
        return new RetryAdmissionStartClaimResult(goal.ToSnapshot(), claimed);
    }
}

public static class RetryAdmissionSnapshotStartConfirmation
{
    public static RetryAdmissionStartClaimResult Apply(
        GoalSnapshot snapshot,
        TaskId taskId,
        DateTimeOffset linkedDispatchAt,
        string reservationOwnerId,
        DateTimeOffset workerStartedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var goal = Goal.FromSnapshot(snapshot);
        var confirmed = goal.FindTask(taskId).TryConfirmRetryAdmissionStart(
            linkedDispatchAt,
            reservationOwnerId,
            workerStartedAt);
        return new RetryAdmissionStartClaimResult(goal.ToSnapshot(), confirmed);
    }
}

public static class RetryContextFingerprintBuilder
{
    private const string Domain = "mcg-retry-context-fingerprint";

    public static RetryContextFingerprint Build(RetryContextFingerprintInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var stream = new MemoryStream();
        Append(stream, Domain);
        Append(stream, RetryContextFingerprint.CurrentSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Append(stream, input.GoalId);
        Append(stream, input.TaskId);
        Append(stream, input.Role.ToString());
        Append(stream, input.ProviderName);
        Append(stream, input.ModelName);
        Append(stream, input.PaidRoute.ToString());
        Append(stream, input.ReviewedCandidateSha);
        Append(stream, input.EffectiveCriteriaHash);
        AppendCollection(stream, input.OpenFindingIdentities);
        AppendCollection(stream, input.EvidenceReceiptIdentities);
        AppendCollection(stream, input.RetryFeedback.Select(NormalizeLineEndings).ToArray());
        AppendCollection(stream, input.AuthoritativeDecisions);
        Append(stream, input.BaseIdentity);
        Append(stream, input.MainIdentity);
        return new RetryContextFingerprint(
            RetryContextFingerprint.CurrentSchemaVersion,
            Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant());
    }

    private static void AppendCollection(Stream stream, IReadOnlyList<string> values)
    {
        var canonical = values
            .Select(value => value ?? string.Empty)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        Append(stream, canonical.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var value in canonical)
            Append(stream, value);
    }

    private static void Append(Stream stream, string? value)
    {
        if (value is null)
        {
            stream.WriteByte(0);
            return;
        }

        stream.WriteByte(1);
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }

    internal static string NormalizeLineEndings(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
}

public static class RetryContextFingerprintFactory
{
    public static RetryContextFingerprint Build(
        Goal goal,
        TaskSpec task,
        string? providerName,
        string? modelName,
        PaidRouteClassification paidRoute,
        string? reviewedCandidateSha,
        string? baseIdentity,
        string? mainIdentity,
        IEnumerable<HumanInputRequest>? humanInputRequests = null)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(task);
        var latestFindingSet = goal.Tasks
            .SelectMany(candidate => candidate.VerificationHistory)
            .Where(verification => verification.MergedReviewFindings is { Count: > 0 })
            .OrderBy(verification => verification.CompletedAt)
            .Select(verification => verification.MergedReviewFindings!)
            .LastOrDefault() ?? [];
        var openFindings = ReviewFindings.GetEffectiveOpenFindings(
            latestFindingSet,
            goal.EffectiveAcceptanceCriteriaCorrections);
        var findingIdentities = openFindings.Select(finding => string.Join(
            "\u001f",
            finding.StableId,
            finding.Category,
            finding.Severity,
            finding.Location.File,
            finding.Location.Region,
            finding.Location.Hunk ?? "<null>")).ToArray();
        var evidenceIdentities = goal.Tasks
            .SelectMany(candidate => candidate.VerificationHistory)
            .SelectMany(verification => verification.FindingEvidenceReceipts ?? [])
            .Select(receipt => string.Join(
                "\u001f",
                receipt.ReceiptId,
                receipt.CandidateSha,
                receipt.Accepted,
                receipt.Passed,
                receipt.FindingRoundFingerprint ?? "<null>"))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var authoritativeDecisions = goal.RefinedSpec is null
            ? []
            : goal.RefinedSpec.Decisions
                .Select(decision => $"decision\u001f{decision.Question}\u001f{decision.Choice}\u001f{decision.Rationale}")
                .Concat(goal.RefinedSpec.AuthoritativeClarificationAnswerHistory.Select(answer =>
                    $"answer\u001f{answer.Id}\u001f{answer.Text}\u001f{answer.Origin}\u001f{answer.BriefVersion?.ToString() ?? "<null>"}"))
                .ToArray();
        var criteriaHash = goal.RefinedSpec is null
            ? null
            : EffectiveAcceptanceCriteriaVersion.ComputeHash(
                goal.RefinedSpec,
                goal.EffectiveAcceptanceCriteriaCorrections);
        var latestOperatorRetryFeedback = goal.Timeline
            .Where(item => item.TaskId == task.Id && item.Kind is ProgressKind.TaskRetried or ProgressKind.TaskRetryFeedbackUpdated)
            .OrderBy(item => item.OccurredAt)
            .LastOrDefault()?.Message;
        var retryFeedback = task.CriterionRetryFeedback
            .Select(NormalizeActionableRetryFeedback)
            .Concat(string.IsNullOrWhiteSpace(latestOperatorRetryFeedback)
                ? []
                : [NormalizeActionableRetryFeedback(latestOperatorRetryFeedback)])
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return RetryContextFingerprintBuilder.Build(new RetryContextFingerprintInput(
            goal.Id.Value,
            task.Id.Value,
            task.RequiredRole,
            providerName,
            modelName,
            paidRoute,
            reviewedCandidateSha,
            criteriaHash,
            findingIdentities,
            evidenceIdentities,
            retryFeedback,
            authoritativeDecisions.Concat(AnsweredHumanInputRetryContext.Select(goal, task, humanInputRequests ?? [])).ToArray(),
            baseIdentity,
            mainIdentity));
    }

    internal static string NormalizeActionableRetryFeedback(string feedback)
    {
        var normalized = RetryContextFingerprintBuilder.NormalizeLineEndings(feedback);
        var wrapperEnd = normalized.IndexOf(';');
        if (wrapperEnd >= 0 && normalized.StartsWith("Auto-", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[(wrapperEnd + 1)..].Trim();
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized,
            @"(?i)\b(attempt|cycle|round)\s+\d+(?:\s*/\s*\d+)?\b",
            "$1 <counter>");
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized,
            @"(?i)\btask\s+[0-9a-f]{8}\b",
            "task <id>");
        return normalized;
    }

    public static IReadOnlyList<ReviewFinding> GetOpenBlockingFindings(Goal goal)
    {
        ArgumentNullException.ThrowIfNull(goal);
        var latestFindingSet = goal.Tasks
            .SelectMany(task => task.VerificationHistory)
            .Where(verification => verification.MergedReviewFindings is { Count: > 0 })
            .OrderBy(verification => verification.CompletedAt)
            .Select(verification => verification.MergedReviewFindings!)
            .LastOrDefault() ?? [];
        return ReviewFindings.GetOpenBlockingFindings(
            latestFindingSet,
            goal.EffectiveAcceptanceCriteriaCorrections);
    }
}

public static class RetryAdmissionPolicy
{
    public static RetryAdmissionResult Evaluate(
        TaskSpec task,
        RetryContextFingerprint fingerprint,
        PaidRouteClassification paidRoute,
        RetryCause cause,
        DateTimeOffset linkedDispatchAt,
        DateTimeOffset recordedAt,
        IReadOnlyList<ReviewFinding>? openBlockingFindings = null,
        string? reservationOwnerId = null,
        DateTimeOffset? reservationLeaseExpiresAt = null,
        bool reservationRecoveryConfirmed = false,
        FindingEvidenceReviewContinuation? evidenceContinuation = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(fingerprint);
        var isPaidRetry = paidRoute == PaidRouteClassification.Paid && task.LatestRetryAt is not null;
        var sameAttempt = task.RetryAdmissionHistory.LastOrDefault(receipt =>
            receipt.LinkedDispatchAt == linkedDispatchAt &&
            receipt.Fingerprint == fingerprint &&
            receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation);
        if (sameAttempt?.ReservationReleasedAt is not null)
            return Create(task, fingerprint, paidRoute, cause, RetryAdmissionDecision.Prevented,
                RetryAdmissionRoute.ReservationLease, linkedDispatchAt, recordedAt, sameAttempt.LinkedDispatchAt,
                reservationOwnerId, reservationLeaseExpiresAt);
        if (sameAttempt is not null && sameAttempt.WorkerStartedAt is null)
        {
            if (!string.IsNullOrWhiteSpace(reservationOwnerId) &&
                string.Equals(sameAttempt.ReservationOwnerId, reservationOwnerId, StringComparison.Ordinal))
            {
                return new RetryAdmissionResult(sameAttempt.Decision, sameAttempt);
            }

            if (!string.IsNullOrWhiteSpace(reservationOwnerId) &&
                reservationRecoveryConfirmed &&
                (string.IsNullOrWhiteSpace(sameAttempt.ReservationOwnerId) ||
                 sameAttempt.ReservationLeaseExpiresAt is { } leaseExpiresAt && recordedAt >= leaseExpiresAt))
            {
                return Create(
                    task,
                    fingerprint,
                    paidRoute,
                    cause,
                    RetryAdmissionDecision.ResumedReservation,
                    sameAttempt.Route,
                    linkedDispatchAt,
                    recordedAt,
                    sameAttempt.PriorAttemptAt,
                    reservationOwnerId,
                    reservationLeaseExpiresAt);
            }

            if (sameAttempt.WorkerStartClaimedAt is not null)
            {
                return Create(
                    task,
                    fingerprint,
                    paidRoute,
                    RetryCause.EnvironmentApparatusFailure,
                    RetryAdmissionDecision.Prevented,
                    RetryAdmissionRoute.EnvironmentalHold,
                    linkedDispatchAt,
                    recordedAt,
                    sameAttempt.LinkedDispatchAt,
                    reservationOwnerId,
                    reservationLeaseExpiresAt);
            }

            return Create(
                task,
                fingerprint,
                paidRoute,
                cause,
                RetryAdmissionDecision.Prevented,
                RetryAdmissionRoute.ReservationLease,
                linkedDispatchAt,
                recordedAt,
                sameAttempt.LinkedDispatchAt,
                reservationOwnerId,
                reservationLeaseExpiresAt);
        }

        if (sameAttempt?.WorkerStartedAt is not null)
        {
            return Create(
                task,
                fingerprint,
                paidRoute,
                cause,
                RetryAdmissionDecision.Prevented,
                RetryAdmissionRoute.ReservationLease,
                linkedDispatchAt,
                recordedAt,
                sameAttempt.LinkedDispatchAt,
                reservationOwnerId,
                reservationLeaseExpiresAt);
        }

        // A continuation belongs to one held decision, even if a caller prepares a new
        // dispatch timestamp or fingerprint. Recover the existing reservation instead.
        if (evidenceContinuation is { } proposed && task.RetryAdmissionHistory.LastOrDefault(receipt =>
                receipt.FindingEvidenceReviewContinuation?.DecisionKey == proposed.DecisionKey &&
                (receipt.LinkedDispatchAt != linkedDispatchAt || receipt.Fingerprint != fingerprint) &&
                receipt.ReservationReleasedAt is null &&
                receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation) is { } reserved)
            return Create(task, fingerprint, paidRoute, cause, RetryAdmissionDecision.Prevented,
                RetryAdmissionRoute.ReservationLease, linkedDispatchAt, recordedAt, reserved.LinkedDispatchAt,
                reservationOwnerId, reservationLeaseExpiresAt);

        var activeSameContextReservation = isPaidRetry
            ? task.RetryAdmissionHistory.LastOrDefault(receipt =>
                receipt.PaidRoute == PaidRouteClassification.Paid &&
                receipt.LinkedDispatchAt != linkedDispatchAt &&
                receipt.Fingerprint == fingerprint &&
                receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation &&
                receipt.ReservationReleasedAt is null &&
                receipt.WorkerStartedAt is null)
            : null;
        if (activeSameContextReservation is not null)
        {
            if (!string.IsNullOrWhiteSpace(reservationOwnerId) && reservationRecoveryConfirmed &&
                task.LastDispatch?.DispatchedAt == linkedDispatchAt &&
                PreparedRetryReservation.FindBlockingOwner(task)?.ReceiptId == activeSameContextReservation.ReceiptId &&
                PreparedRetryReservation.IsExpiredUnstarted(task, activeSameContextReservation, recordedAt))
            {
                return Create(task, fingerprint, paidRoute, cause, RetryAdmissionDecision.ResumedReservation,
                    activeSameContextReservation.Route, linkedDispatchAt, recordedAt, activeSameContextReservation.LinkedDispatchAt,
                    reservationOwnerId, reservationLeaseExpiresAt);
            }

            var startWasClaimed = activeSameContextReservation.WorkerStartClaimedAt is not null;
            return Create(
                task,
                fingerprint,
                paidRoute,
                startWasClaimed ? RetryCause.EnvironmentApparatusFailure : RetryCause.UnchangedContextRepeat,
                RetryAdmissionDecision.Prevented,
                startWasClaimed ? RetryAdmissionRoute.EnvironmentalHold : RetryAdmissionRoute.ReservationLease,
                linkedDispatchAt,
                recordedAt,
                activeSameContextReservation.LinkedDispatchAt,
                reservationOwnerId,
                reservationLeaseExpiresAt);
        }

        // The same source/evidence context is unsafe to repeat regardless of whether the
        // launcher happens to charge for this attempt.  Paid retry accounting remains a
        // separate metric; it is not an admission authority.
        var priorSameContext = task.LatestRetryAt is not null
            ? task.RetryAdmissionHistory.LastOrDefault(receipt =>
                receipt.LinkedDispatchAt != linkedDispatchAt &&
                receipt.Fingerprint == fingerprint &&
                receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation &&
                receipt.ReservationReleasedAt is null &&
                HasKnownUnsuccessfulOutcome(task, receipt, cause))
            : null;
        var recoveryEvidence = task.RetryAdmissionHistory.LastOrDefault(receipt =>
            receipt.Fingerprint == fingerprint &&
            receipt.Decision == RetryAdmissionDecision.RecoveryEvidence &&
            receipt.LinkedDispatchAt < linkedDispatchAt);
        var recoveryCreditAvailable = recoveryEvidence is not null &&
            !task.RetryAdmissionHistory.Any(receipt =>
                receipt.Fingerprint == fingerprint &&
                receipt.LinkedDispatchAt > recoveryEvidence.LinkedDispatchAt &&
                receipt.ReservationReleasedAt is null &&
                receipt.Decision is RetryAdmissionDecision.Allowed or RetryAdmissionDecision.ResumedReservation);
        if (!recoveryCreditAvailable &&
            ((priorSameContext is not null && !PreparationTimeoutRetryAllowance.IsAvailable(task)) ||
             PreparationTimeoutRetryAllowance.IsExhausted(task)))
        {
            return Create(
                task,
                fingerprint,
                paidRoute,
                RetryCause.UnchangedContextRepeat,
                RetryAdmissionDecision.Prevented,
                ResolveRoute(cause, task.RequiredRole, openBlockingFindings ?? []),
                linkedDispatchAt,
                recordedAt,
                priorSameContext?.LinkedDispatchAt ?? task.DispatchHistory.LastOrDefault(
                    dispatch => dispatch.DispatchedAt < linkedDispatchAt)?.DispatchedAt,
                reservationOwnerId,
                reservationLeaseExpiresAt);
        }

        var priorAttemptAt = isPaidRetry
            ? task.LastDispatch?.DispatchedAt == linkedDispatchAt
                ? task.DispatchHistory.SkipLast(1).LastOrDefault()?.DispatchedAt
                : task.DispatchHistory.LastOrDefault()?.DispatchedAt
            : null;
        return Create(
            task,
            fingerprint,
            paidRoute,
            cause,
            RetryAdmissionDecision.Allowed,
            RetryAdmissionRoute.SameRole,
            linkedDispatchAt,
            recordedAt,
            priorAttemptAt,
            reservationOwnerId,
            reservationLeaseExpiresAt);
    }

    private static bool HasKnownUnsuccessfulOutcome(TaskSpec task, RetryAdmissionReceipt receipt, RetryCause cause)
    {
        var nextDispatchAt = task.DispatchHistory
            .Where(dispatch => dispatch.DispatchedAt > receipt.LinkedDispatchAt)
            .OrderBy(dispatch => dispatch.DispatchedAt)
            .Select(dispatch => (DateTimeOffset?)dispatch.DispatchedAt)
            .FirstOrDefault();
        var outcome = task.VerificationHistory
            .Where(verification =>
                verification.DispatchStartedAt is { } startedAt &&
                startedAt >= receipt.LinkedDispatchAt &&
                (nextDispatchAt is null || startedAt < nextDispatchAt))
            .OrderBy(verification => verification.CompletedAt)
            .LastOrDefault();
        if (outcome is null)
            return false;
        // Provider preflight owns the live hold gate. A refused invocation or reserved
        // hold check supplies no evidence that repeating the worker's inputs is unproductive.
        return !outcome.Succeeded &&
            (cause != RetryCause.ProviderInterruption || !ProviderHoldRetry.IsHoldInterruption(outcome));
    }

    private static RetryAdmissionResult Create(
        TaskSpec task,
        RetryContextFingerprint fingerprint,
        PaidRouteClassification paidRoute,
        RetryCause cause,
        RetryAdmissionDecision decision,
        RetryAdmissionRoute route,
        DateTimeOffset linkedDispatchAt,
        DateTimeOffset recordedAt,
        DateTimeOffset? priorAttemptAt,
        string? reservationOwnerId,
        DateTimeOffset? reservationLeaseExpiresAt)
    {
        var identity = string.Join(
            "\n",
            task.Id.Value,
            fingerprint.Value,
            linkedDispatchAt.ToUniversalTime().Ticks,
            decision,
            reservationOwnerId ?? string.Empty);
        var receipt = new RetryAdmissionReceipt(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(),
            cause,
            fingerprint,
            decision,
            route,
            paidRoute,
            linkedDispatchAt,
            recordedAt,
            priorAttemptAt,
            ReservationOwnerId: reservationOwnerId,
            ReservationLeaseExpiresAt: reservationLeaseExpiresAt);
        return new RetryAdmissionResult(decision, receipt);
    }

    private static RetryAdmissionRoute ResolveRoute(
        RetryCause cause,
        AgentRole heldRole,
        IReadOnlyList<ReviewFinding> openBlockingFindings)
    {
        if (cause is RetryCause.ProviderInterruption or RetryCause.EnvironmentApparatusFailure)
            return RetryAdmissionRoute.EnvironmentalHold;
        if (cause is RetryCause.ContractClarification or RetryCause.Unknown)
            return RetryAdmissionRoute.HumanClarification;
        if (cause == RetryCause.CriterionEvidenceOwnerMismatch)
            return heldRole == AgentRole.Planner
                ? RetryAdmissionRoute.HumanClarification
                : RetryAdmissionRoute.EvidenceLane;
        if (cause == RetryCause.NewTestFinding)
            return RetryAdmissionRoute.EvidenceLane;
        if (cause is RetryCause.NewSourceFinding or RetryCause.MainDriftConflict)
            return RetryAdmissionRoute.UpstreamImplementation;

        if (openBlockingFindings.Count == 0)
            return RetryAdmissionRoute.AcceptanceRegate;
        var route = ReviewFindingRouting.Resolve(openBlockingFindings, string.Empty);
        if (route.EscalateToOperator)
            return RetryAdmissionRoute.HumanClarification;
        return route.TargetRole == AgentRole.Tester
            ? RetryAdmissionRoute.EvidenceLane
            : RetryAdmissionRoute.UpstreamImplementation;
    }
}
