using System.Collections.Immutable;
using System.Text.Json;

namespace Mcg.AgentOrchestrator.Core;

public enum SourceBacklogCoverage { Full, Slice }

public sealed record RefinementOwnershipDiagnostic(
    int CriterionVersion,
    int CriterionIndex,
    int PriorCriterionVersion,
    CriterionEvidenceOwner PriorOwner,
    string Message);

public sealed class Goal
{
    public const int OperatorAcceptanceRegateCap = 3;

    private readonly List<TaskSpec> _tasks;
    private ImmutableList<ProgressEvent> _timeline = [];
    private long? _tickRowVersion;
    private DeferredGoalTimeline? _deferredTimeline;
    private Lazy<(long Version, ImmutableList<ProgressEvent> Events)>? _storedTimeline;
    private readonly List<GoalBriefVersion> _briefVersions = [];
    private readonly List<RefinedSpecVersion> _refinedSpecVersions = [];
    private readonly List<EffectiveAcceptanceCriteriaCorrection> _effectiveAcceptanceCriteriaCorrections = [];
    private readonly List<RefinementOwnershipDiagnostic> _refinementOwnershipDiagnostics = [];
    private readonly List<CriterionEvidenceObligation> _criterionEvidenceObligations = [];
    private readonly List<GateTestObligation> _gateTestObligations = [];
    private readonly HashSet<GoalId> _dependsOn = [];

    public Goal(GoalId id, string objective, IReadOnlyList<TaskSpec> tasks)
        : this(id, objective, tasks, isMetadataOnly: false, DateTimeOffset.MinValue, sliceBatchParentId: null)
    {
    }

    internal Goal(
        GoalId id,
        string objective,
        IReadOnlyList<TaskSpec> tasks,
        DateTimeOffset createdAt,
        GoalId? sliceBatchParentId = null)
        : this(id, objective, tasks, isMetadataOnly: false, createdAt, sliceBatchParentId)
    {
    }

    private Goal(
        GoalId id,
        string objective,
        IReadOnlyList<TaskSpec> tasks,
        bool isMetadataOnly,
        DateTimeOffset createdAt,
        GoalId? sliceBatchParentId)
    {
        Id = id;
        SliceBatchParentId = sliceBatchParentId;
        var initialBrief = RequireText(objective, nameof(objective));
        _briefVersions.Add(new GoalBriefVersion(1, initialBrief, createdAt));
        if (!isMetadataOnly && tasks.Count == 0)
        {
            throw new ArgumentException("A goal must have at least one task.", nameof(tasks));
        }

        _tasks = tasks.Count == 0
            ? []
            : [.. tasks];
        IsMetadataOnly = isMetadataOnly;
    }

    public GoalId Id { get; }

    public GoalId? SliceBatchParentId { get; }

    public string Objective => AuthoritativeBrief.Text;

    public GoalBriefVersion AuthoritativeBrief =>
        _briefVersions.Single(version => version.IsAuthoritative);

    public IReadOnlyList<GoalBriefVersion> BriefVersions => _briefVersions;

    public GoalStatus Status { get; private set; } = GoalStatus.Draft;

    public GoalExplicitDisposition? ExplicitDisposition { get; private set; }
    public GoalStatus? ParkedLifecycleStatus { get; private set; }
    public bool IsExplicitlyParked => ExplicitDisposition?.Action == GoalExplicitDispositionAction.Park &&
        LifecycleStatus is not (GoalStatus.Cancelled or GoalStatus.Superseded);
    public GoalStatus LifecycleStatus => ParkedLifecycleStatus ?? Status;
    public GoalPriority Priority { get; private set; } = GoalPriority.Normal;

    public GoalIsolation Isolation { get; internal set; }

    internal void SetIsolation(GoalIsolation isolation)
    {
        if (!Enum.IsDefined(isolation)) throw new ArgumentOutOfRangeException(nameof(isolation));
        Isolation = isolation;
    }

    private GoalPrioritySchedulingSnapshot? _priorityScheduling;
    public GoalPrioritySchedulingSnapshot? PriorityScheduling
    {
        get => _priorityScheduling;
        internal set => _priorityScheduling = value is null ||
            (GoalPriorities.ParseOrDefault(value.EffectiveLevel) == Priority &&
             value.PendingSeedGoalIds is not { Count: > 0 } && value.GateOvertakes == 0 && value.DispatchOvertakes == 0)
                ? null : value;
    }
    internal bool PrioritySchedulingPendingPersistence { get; set; }

    internal void SetPriority(GoalPriority priority)
    {
        _ = GoalPriorities.Format(priority);
        Priority = priority;
    }

    public RefinedSpec? RefinedSpec => AuthoritativeRefinedSpecVersion?.Spec;

    public RefinedSpecVersion? AuthoritativeRefinedSpecVersion =>
        _refinedSpecVersions.LastOrDefault(version => version.IsAuthoritative);

    public IReadOnlyList<RefinedSpecVersion> RefinedSpecVersions => _refinedSpecVersions;

    private AcceptanceFailureSummary? _retainedAcceptanceFailure;
    private bool _acceptanceFailureDeferredForRetry;

    public AcceptanceFailureSummary? LatestAcceptanceFailure =>
        _acceptanceFailureDeferredForRetry ? null : _retainedAcceptanceFailure;

    public AcceptanceFailureSummary? RetainedAcceptanceFailure => _retainedAcceptanceFailure;
    public bool AcceptanceFailureDeferredForRetry => _acceptanceFailureDeferredForRetry;

    public int AutomaticAcceptanceRetryCount { get; private set; }

    public int OperatorAcceptanceRegateCount { get; private set; }

    public int ConsecutiveAcceptanceIdentityStaleCount { get; private set; }

    public string? LastAcceptanceIdentityStaleAttemptId { get; private set; }

    public int ClarificationRoundCount { get; private set; }

    public string? SourceBacklogItemId { get; private set; }

    public SourceBacklogCoverage? SourceBacklogCoverage { get; private set; }

    public IReadOnlyList<TaskSpec> Tasks => _tasks;

    public IReadOnlyList<ProgressEvent> Timeline
    {
        get
        {
            var appended = Volatile.Read(ref _timeline);
            if (_storedTimeline is null) return appended;
            var (version, events) = _storedTimeline.Value;
            if (version == _tickRowVersion || appended.Count == 0) return events.AddRange(appended);

            // An independent write may have saved a staged event since this goal was reloaded.
            var storedKeys = events.Select(TimelineEventKey).ToHashSet(StringComparer.Ordinal);
            return events.AddRange(appended.Where(evt => !storedKeys.Contains(TimelineEventKey(evt))));
        }
    }

    private static string TimelineEventKey(ProgressEvent evt) => JsonSerializer.Serialize(SnapshotProgressEvent(evt));

    internal int TimelineCount => (_deferredTimeline?.Count ?? 0) + Volatile.Read(ref _timeline).Count;

    public ProgressEvent? LatestTaskRetryAfterAcceptanceFailure(TaskId taskId)
    {
        if (RetainedAcceptanceFailure is not { } failure)
        {
            return null;
        }

        return Timeline
            .Where(evt =>
                evt.TaskId == taskId &&
                evt.Kind == ProgressKind.TaskRetried &&
                evt.OccurredAt >= failure.OccurredAt)
            .OrderByDescending(evt => evt.OccurredAt)
            .FirstOrDefault();
    }

    public IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> EffectiveAcceptanceCriteriaCorrections => _effectiveAcceptanceCriteriaCorrections;

    public IReadOnlyList<RefinementOwnershipDiagnostic> RefinementOwnershipDiagnostics => _refinementOwnershipDiagnostics;

    // The invariant is a goal-level outstanding proof obligation, not a task
    // result. Only refinement or an attributed operator action may set Owner.
    public IReadOnlyList<CriterionEvidenceObligation> CriterionEvidenceObligations =>
        _criterionEvidenceObligations.Select(item => CriterionObligationRetirementRule.Annotate(item, _criterionEvidenceObligations)).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> OutstandingCriterionEvidenceObligations =>
        _criterionEvidenceObligations.Where(obligation =>
            obligation.State is not (CriterionEvidenceState.Satisfied or CriterionEvidenceState.Repaired or CriterionEvidenceState.Superseded) &&
            IsCurrentCriterionEvidenceObligation(obligation)).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> GetOutstandingCriterionEvidenceObligations(string? candidateSha) =>
        _criterionEvidenceObligations.Where(obligation =>
            obligation.State is not (CriterionEvidenceState.Repaired or CriterionEvidenceState.Superseded) &&
            IsCurrentCriterionEvidenceObligation(obligation) && !obligation.HasSatisfiedEvidenceFor(candidateSha)).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> LandingPrerequisiteObligations =>
        OutstandingCriterionEvidenceObligations.Where(item => item.IsLandingPrerequisite).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> GetLandingPrerequisiteObligations(string? candidateSha) =>
        GetOutstandingCriterionEvidenceObligations(candidateSha).Where(item => item.IsLandingPrerequisite).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> OutstandingPostLandingDuties =>
        _criterionEvidenceObligations.Where(item => item.IsOutstandingPostLandingDuty).ToArray();

    public IReadOnlyList<CriterionEvidenceObligation> UnpublishedPostLandingDuties =>
        OutstandingPostLandingDuties.Where(item => item.Publication is null &&
            !string.IsNullOrWhiteSpace(item.ExpectedCandidateSha) && IsCurrentCriterionEvidenceObligation(item)).ToArray();

    private bool IsCurrentCriterionEvidenceObligation(CriterionEvidenceObligation obligation) =>
        !_effectiveAcceptanceCriteriaCorrections.Any(correction =>
            correction.IsWaiver && string.Equals(
                correction.SupersededCriterion.Trim(), obligation.Criterion.Trim(), StringComparison.OrdinalIgnoreCase)) &&
        (obligation.Owner == CriterionEvidenceOwner.Unknown
            ? CriterionObligationRetirementRule.FindSupersedingObligation(obligation, _criterionEvidenceObligations) is null &&
              (!obligation.Provenance.Contains("unresolved during refinement v", StringComparison.Ordinal) ||
              !_criterionEvidenceObligations.Any(item =>
                  item.CriterionIndex == obligation.CriterionIndex &&
                  item.CriterionVersion > obligation.CriterionVersion &&
                  item.Provenance.StartsWith(
                      $"ownership carried from criterion-v{obligation.CriterionVersion}-{obligation.CriterionIndex} ",
                      StringComparison.Ordinal)))
            : !_refinedSpecVersions.Any(version =>
                version.Version == obligation.CriterionVersion && version.IsSuperseded));

    public IReadOnlyCollection<GoalId> DependsOn => _dependsOn;

    public bool IsMetadataOnly { get; }

    public bool IsTerminal => IsTerminalMetadataStatus(Status);

    public string? MetadataResultCommit { get; private set; }

    public GoalHoldState? CurrentHold { get; private set; }
    public GoalDeliveredForReview? DeliveredForReview { get; private set; }
    public GoalRepositoryDeclaration? Repositories { get; private set; }

    internal void DeclareRepositories(GoalRepositoryDeclaration declaration)
    {
        if (Repositories is not null || _tasks.Any(task => task.LastDispatch is not null))
            throw new InvalidOperationException("Repositories can only be declared once before dispatch.");
        Repositories = declaration;
    }

    internal void RecordDeliveredForReview(GoalDeliveredForReview delivery, Action<ProgressEvent> observe)
    {
        if (Status != GoalStatus.Verified)
            throw new InvalidOperationException("Only a verified goal can be delivered for review.");
        var reason = DeliveredForReviewHold.Text(delivery);
        var progress = new ProgressEvent(Id, null, ProgressKind.GoalPolicyDecision, reason, delivery.DeliveredAt);
        observe(progress);
        Append(progress);
        DeliveredForReview = delivery;
        CurrentHold = new GoalHoldState(GoalHoldState.BuildIdentity("Verified", reason), "Verified", reason, delivery.DeliveredAt);
    }

    public GoalLandingBlocker? LandingBlocker { get; private set; }

    public bool ObserveLandingBlocker(GoalLandingBlocker observed)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var prior = LandingBlocker;
        var sameIdentity = prior is not null
            && string.Equals(prior.Kind, observed.Kind, StringComparison.Ordinal)
            && string.Equals(prior.Identity, observed.Identity, StringComparison.Ordinal);
        var changed = !sameIdentity
            || !string.Equals(prior!.Detail, observed.Detail, StringComparison.Ordinal);
        LandingBlocker = sameIdentity ? observed with { Since = prior!.Since } : observed;
        return changed;
    }

    public bool ClearLandingBlocker()
    {
        if (LandingBlocker is null) return false;
        LandingBlocker = null;
        return true;
    }

    public DateTimeOffset? MetadataCreatedAt { get; private set; }

    public DateTimeOffset? MetadataTerminatedAt { get; private set; }

    internal static Goal CreateMetadataOnlyTerminal(TerminalGoalMetadata metadata)
    {
        if (!IsTerminalMetadataStatus(metadata.Status))
        {
            throw new ArgumentException($"Status '{metadata.Status}' is not terminal.", nameof(metadata));
        }

        var goal = new Goal(
            metadata.Id,
            BuildMetadataTitle(metadata.Title),
            [],
            isMetadataOnly: true,
            metadata.CreatedAt ?? DateTimeOffset.MinValue,
            sliceBatchParentId: null);
        goal.SetStatus(metadata.Status);
        goal.MetadataResultCommit = NormalizeSha(metadata.ResultCommit);
        goal.MetadataCreatedAt = metadata.CreatedAt;
        goal.MetadataTerminatedAt = metadata.TerminatedAt;
        return goal;
    }

    internal TerminalGoalMetadata ToTerminalGoalMetadata()
    {
        if (!IsTerminalMetadataStatus(Status))
        {
            throw new InvalidOperationException($"Goal '{Id.Value}' is not terminal and cannot be represented as terminal metadata.");
        }

        if (IsMetadataOnly)
        {
            return new TerminalGoalMetadata(
                Id,
                Status,
                BuildMetadataTitle(Objective),
                MetadataResultCommit,
                MetadataCreatedAt,
                MetadataTerminatedAt);
        }

        var latestResultCommit = Tasks
            .Select(task => task.LastDispatch?.ResultCommit)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .LastOrDefault();
        var orderedTimeline = Timeline.OrderBy(evt => evt.OccurredAt).ToArray();
        return new TerminalGoalMetadata(
            Id,
            Status,
            BuildMetadataTitle(Objective),
            latestResultCommit,
            orderedTimeline.FirstOrDefault()?.OccurredAt,
            orderedTimeline.LastOrDefault()?.OccurredAt);
    }

    internal GoalStatusChange SetStatus(GoalStatus status)
    {
        var from = Status;
        if (IsTerminalMetadataStatus(status))
        {
            LandingBlocker = null;
            if (CurrentHold?.State == GoalHoldState.StrandedVerifyingRepeated) ClearHold();
        }
        if (IsExplicitlyParked)
        {
            // Ordinary progress cannot release an explicit operator disposition. Retain the
            // outcome so unpark can expose completion, failure or a staged retry faithfully.
            // A later explicit stop ends the hold and must remain publicly terminal.
            if (status != GoalStatus.Parked) ParkedLifecycleStatus = status;
            if (status is not (GoalStatus.Cancelled or GoalStatus.Superseded))
            {
                Status = GoalStatus.Parked;
                return new(Id, from, Status);
            }
        }
        else if (ExplicitDisposition?.Action == GoalExplicitDispositionAction.Park &&
            LifecycleStatus is GoalStatus.Cancelled or GoalStatus.Superseded)
            status = LifecycleStatus;
        if (!IsTerminal && IsTerminalMetadataStatus(status))
            GoalEffectivePriorityIndex.RecordSeeds(this, [], terminal: true);
        Status = status;
        return new(Id, from, Status);
    }

    internal GoalStatusChange ApplyExplicitDisposition(GoalExplicitDispositionAction action)
    {
        var from = Status;
        // Reissuing an explicit park on a legacy hold records authority from this action
        // onward. Its ordinary lifecycle is recomputed on release, as for legacy unpark.
        var lifecycle = LifecycleStatus == GoalStatus.Parked ? GoalStatus.Active : LifecycleStatus;
        ExplicitDisposition = new GoalExplicitDisposition(
            checked((ExplicitDisposition?.Revision ?? 0) + 1), action);
        if (action == GoalExplicitDispositionAction.Park)
        {
            ParkedLifecycleStatus = lifecycle;
            Status = GoalStatus.Parked;
            if (CurrentHold?.State == GoalHoldState.StrandedVerifyingRepeated) ClearHold();
        }
        else
        {
            ParkedLifecycleStatus = null;
            SetStatus(lifecycle == GoalStatus.Parked ? GoalStatus.Active : lifecycle);
        }
        return new(Id, from, Status);
    }

    internal void SetRefinedSpec(RefinedSpec spec, DateTimeOffset recordedAt, bool validate = true)
    {
        if (validate) ValidateCriterionLifecycleRefinement(spec);
        var current = AuthoritativeRefinedSpecVersion;
        if (current is null)
        {
            _refinedSpecVersions.Add(new RefinedSpecVersion(
                1,
                spec,
                recordedAt,
                AuthoritativeBrief.Version));
            EnsureCriterionEvidenceObligations(spec, criterionVersion: 1, recordedAt);
            return;
        }

        var currentIndex = _refinedSpecVersions.FindIndex(version => version.Version == current.Version);
        if (validate)
        {
            foreach (var criterion in spec.AcceptanceCriteria)
            {
                var index = _criterionEvidenceObligations.FindIndex(item => item.CriterionVersion == current.Version &&
                    item.Criterion == criterion);
                if (index < 0) continue;
                var declaration = spec.CriterionEvidenceDeclarations.SingleOrDefault(item => item.Criterion == criterion);
                var existing = _criterionEvidenceObligations[index];
                _criterionEvidenceObligations[index] = existing with
                {
                    Phase = declaration?.Phase ?? CriterionEvidencePhase.PreLanding, ObservationScope = declaration?.ObservationScope
                };
            }
        }
        _refinedSpecVersions[currentIndex] = current with { Spec = spec };
        EnsureCriterionEvidenceObligations(spec, current.Version, recordedAt);
    }

    public IReadOnlyList<GateTestObligation> GateTestObligations => _gateTestObligations.AsReadOnly();

    internal void RecordGateTestObligation(GateTestObligation obligation)
    {
        var index = _gateTestObligations.FindIndex(existing => existing.HasSameIdentity(obligation));
        if (index < 0) _gateTestObligations.Add(obligation);
        else if (obligation.PlannerIdentity is not null)
        {
            if (!obligation.PlannerEvidence!.SemanticallyEquals(_gateTestObligations[index].PlannerEvidence))
                throw new InvalidOperationException("Conflicting stored Planner evidence payload.");
        }
        else _gateTestObligations[index] = obligation;
    }

    internal void RestoreGateTestObligations(IReadOnlyList<GateTestObligation>? obligations)
    {
        _gateTestObligations.Clear();
        foreach (var obligation in obligations ?? [])
        {
            // Legacy restore kept the first matching fingerprint. Typed records additionally
            // validate their immutable payload, without crossing the typed/untyped boundary.
            if (obligation.PlannerIdentity is null && _gateTestObligations.Any(existing =>
                    existing.PlannerIdentity is null && existing.HasSameIdentity(obligation))) continue;
            RecordGateTestObligation(obligation with { Selectors = obligation.Selectors?.ToArray() ?? [] });
        }
    }

    internal void RestoreCriterionEvidenceObligations(IReadOnlyList<CriterionEvidenceObligation>? obligations)
    {
        _criterionEvidenceObligations.Clear();
        foreach (var obligation in obligations ?? [])
        {
            if (!IsValidCriterionEvidenceObligation(obligation) ||
                _criterionEvidenceObligations.Any(existing => string.Equals(existing.Id, obligation.Id, StringComparison.Ordinal)))
            {
                _criterionEvidenceObligations.Add(CreateMalformedCriterionEvidenceObligation(obligation));
                continue;
            }

            _criterionEvidenceObligations.Add(obligation);
        }

        // Persisted receipts supplement the spec's obligations; a missing row
        // cannot remove a proof requirement during restore.
        foreach (var version in _refinedSpecVersions)
        {
            EnsureCriterionEvidenceObligations(version.Spec, version.Version, version.RecordedAt);
        }

        ValidateRepairedCriterionEvidenceObligationTargets();
    }

    internal (PlannerOperatorEvidenceProblem Problem, string Detail)? DescribeOperatorEvidenceOwnershipProblem(int criterionIndex)
    {
        var version = AuthoritativeRefinedSpecVersion!;
        var matches = _criterionEvidenceObligations.Where(item =>
            item.CriterionVersion == version.Version && item.CriterionIndex == criterionIndex &&
            item.State != CriterionEvidenceState.Repaired).ToArray();
        if (matches.Length == 0)
            return (PlannerOperatorEvidenceProblem.MissingOwnership,
                $"Missing authoritative Operator declaration for {CriterionEvidenceObligation.DescribeCriterion(version.Version, criterionIndex)}.");
        var declarations = string.Join(", ", matches.Select(item =>
            $"{item.Id} owner={item.Owner} state={item.State} scope='{item.RequiredScope}' phase={item.Phase} provenance='{item.Provenance}'"));
        if (matches.Length != 1 || matches[0].Owner != CriterionEvidenceOwner.Operator ||
            !IsValidCriterionEvidenceObligation(matches[0]) || !HasCurrentPlannerExecutionAuthority(matches[0]))
            return (PlannerOperatorEvidenceProblem.ConflictingOwnership,
                $"Expected one valid current Operator obligation; found: {declarations}.");
        // Explicit operator mappings are an existing authorized ownership repair.
        // Otherwise retain unresolved disagreement in the refined declarations.
        if (matches[0].Provenance.StartsWith("operator mapping by ", StringComparison.Ordinal)) return null;
        var criterion = version.Spec.AcceptanceCriteria[criterionIndex].Trim();
        var marker = AcceptanceCriterionOwnershipMarker.Classify(criterion);
        var operatorDeclarations = version.Spec.OperatorOwnedAcceptanceCriteria.Count(item => item.Trim() == criterion);
        var acceptanceDeclarations = version.Spec.AcceptanceGateOwnedAcceptanceCriteria.Count(item => item.Trim() == criterion);
        if (operatorDeclarations > 1 || acceptanceDeclarations > 0 ||
            marker.ConflictingDeclaredOwner is not null)
            return (PlannerOperatorEvidenceProblem.ConflictingOwnership,
                $"{declarations}; OperatorOwnedAcceptanceCriteria entries={operatorDeclarations}; " +
                $"AcceptanceGateOwnedAcceptanceCriteria entries={acceptanceDeclarations}; " +
                $"conflicting explicit owner marker='{marker.ConflictingDeclaredOwner}'.");
        return null;
    }

    private bool IsValidCriterionEvidenceObligation(CriterionEvidenceObligation? obligation)
    {
        if (obligation is null) return false;
        // A repaired malformed claim deliberately retains its original, possibly
        // non-criterion-shaped identity as an audited history record.  Its
        // replacement is the only live evidence obligation.
        if (obligation.Owner == CriterionEvidenceOwner.Unknown &&
            obligation.State == CriterionEvidenceState.Repaired)
        {
            return !string.IsNullOrWhiteSpace(obligation.Id) &&
                !string.IsNullOrWhiteSpace(obligation.RequiredScope) &&
                !string.IsNullOrWhiteSpace(obligation.Provenance) &&
                obligation.CandidateSha is null && obligation.ReceiptId is null && obligation.Detail is null &&
                !string.IsNullOrWhiteSpace(obligation.ReplacementObligationId) &&
                obligation.ReplacementOwner is CriterionEvidenceOwner.Acceptance or CriterionEvidenceOwner.Operator &&
                !string.Equals(obligation.Id, obligation.ReplacementObligationId, StringComparison.Ordinal);
        }
        var version = _refinedSpecVersions.SingleOrDefault(item => item.Version == obligation.CriterionVersion);
        var declarations = version?.Spec.CriterionEvidenceDeclarations.Where(item => item.Criterion == obligation.Criterion).ToArray() ?? [];
        var declaration = declarations.FirstOrDefault();
        return version is not null && declarations.Length <= 1 &&
            (declaration is null || CriterionEvidenceLifecycle.IsValidDeclaration(version.Spec, declaration)) &&
            (CriterionEvidenceRephase.IsRecordedRephase(obligation, declaration) ||
             ((obligation.Phase != CriterionEvidencePhase.PostLanding || declaration is { Atomic: true }) &&
              obligation.Phase == (declaration?.Phase ?? CriterionEvidencePhase.PreLanding) &&
              obligation.ObservationScope == declaration?.ObservationScope)) &&
            (obligation.Publication is null || (obligation.Publication.GoalId == Id.Value &&
             version.RecordedAt <= obligation.Publication.PromotedAt &&
             string.Equals(obligation.ExpectedCandidateSha, obligation.Publication.CandidateRevision, StringComparison.OrdinalIgnoreCase))) &&
            obligation.CriterionIndex >= 0 &&
            obligation.CriterionIndex < version.Spec.AcceptanceCriteria.Count &&
            obligation.Id == CriterionEvidenceObligation.BuildId(obligation.CriterionVersion, obligation.CriterionIndex) &&
            string.Equals(obligation.Criterion, version.Spec.AcceptanceCriteria[obligation.CriterionIndex].Trim(), StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(obligation.RequiredScope) &&
            !string.IsNullOrWhiteSpace(obligation.Provenance) && obligation.HasValidEvidenceState;
    }

    private CriterionEvidenceObligation CreateMalformedCriterionEvidenceObligation(CriterionEvidenceObligation? malformed)
    {
        // Retain the claimed identity for diagnosis even when it cannot be
        // resolved. Unknown/Pending prevents treating the claim as authority.
        var criterionVersion = malformed?.CriterionVersion ?? 0;
        var criterionIndex = malformed?.CriterionIndex ?? -1;
        var version = _refinedSpecVersions.SingleOrDefault(item => item.Version == criterionVersion);
        var canRecoverIdentity = version is not null &&
            criterionIndex >= 0 && criterionIndex < version.Spec.AcceptanceCriteria.Count;
        var id = canRecoverIdentity
            ? CriterionEvidenceObligation.BuildId(criterionVersion, criterionIndex)
            : $"malformed-persisted-{_criterionEvidenceObligations.Count}";
        while (_criterionEvidenceObligations.Any(existing => string.Equals(existing.Id, id, StringComparison.Ordinal)))
        {
            id = $"{id}-duplicate";
        }

        return new CriterionEvidenceObligation(
            id,
            criterionIndex,
            criterionVersion,
            canRecoverIdentity
                ? version!.Spec.AcceptanceCriteria[criterionIndex]
                : "Malformed persisted criterion evidence obligation",
            CriterionEvidenceOwner.Unknown,
            CriterionEvidenceState.Pending,
            "ownership mapping required",
            "malformed persisted obligation; operator mapping or explicit audited correction required",
            malformed?.RecordedAt ?? DateTimeOffset.UnixEpoch);
    }

    private void ValidateRepairedCriterionEvidenceObligationTargets()
    {
        for (var index = 0; index < _criterionEvidenceObligations.Count; index++)
        {
            var repaired = _criterionEvidenceObligations[index];
            if (repaired.State != CriterionEvidenceState.Repaired)
                continue;

            var target = _criterionEvidenceObligations.SingleOrDefault(item =>
                string.Equals(item.Id, repaired.ReplacementObligationId, StringComparison.Ordinal));
            if (target is not null && target.Owner == repaired.ReplacementOwner &&
                target.State != CriterionEvidenceState.Repaired && IsValidCriterionEvidenceObligation(target))
                continue;

            _criterionEvidenceObligations[index] = repaired with
            {
                Owner = CriterionEvidenceOwner.Unknown,
                State = CriterionEvidenceState.Pending,
                RequiredScope = "ownership mapping required",
                Provenance = $"{repaired.Provenance}; repair target '{repaired.ReplacementObligationId ?? "missing"}' is absent or incompatible; explicit operator remapping required",
                CandidateSha = null,
                ReceiptId = null,
                Detail = null,
                ExpectedCandidateSha = null,
                ReplacementObligationId = null,
                ReplacementOwner = null
            };
        }
    }

    internal string? PlanPlannerAcceptanceOwnership(
        IReadOnlyList<PlannerCriterionEvidenceSource> sources, DateTimeOffset recordedAt,
        out IReadOnlyList<CriterionEvidenceObligation> changes)
    {
        changes = [];
        if (sources.Count == 0) return null;
        if (AuthoritativeRefinedSpecVersion is not { } version) return "Planner ownership requires current refined criteria.";
        var planned = new Dictionary<string, CriterionEvidenceObligation>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var identity = source.Identity;
            var index = identity.CriterionIndex - 1;
            if (identity.GoalId != Id.Value || identity.BriefVersion != AuthoritativeBrief.Version ||
                !_tasks.Any(task => task.Id.Value == identity.RequestingTaskId && task.RequiredRole == AgentRole.Planner) ||
                index < 0 || index >= version.Spec.AcceptanceCriteria.Count ||
                identity.CriterionIndex != source.Directive.CriterionIndex || identity.EvidenceKey != source.Directive.EvidenceKey)
                return "Planner ownership has invalid goal, task, brief or criterion provenance.";
            var id = CriterionEvidenceObligation.BuildId(version.Version, index);
            var matches = _criterionEvidenceObligations.Where(item => item.CriterionVersion == version.Version &&
                item.CriterionIndex == index).ToArray();
            if (matches.Length > 1 || matches.Any(item => item.Owner != CriterionEvidenceOwner.Acceptance ||
                    item.Phase != CriterionEvidencePhase.PreLanding ||
                    item.RequiredScope != CriterionEvidenceScopes.FullAcceptanceGate || !IsValidCriterionEvidenceObligation(item)))
                return $"Planner ownership conflict: criterion {index + 1} (v{version.Version}); existing authority=" +
                    string.Join("; ", matches.Select(item => $"{item.Owner}/{item.Phase}/{item.RequiredScope}; {item.Provenance}")) +
                    $"; incoming acceptance-gate directive={identity.StableId} task={identity.RequestingTaskId} key={identity.EvidenceKey}. Plan correction or explicit operator resolution required.";
            var existing = planned.GetValueOrDefault(id) ?? matches.SingleOrDefault() ??
                new CriterionEvidenceObligation(id, index, version.Version, version.Spec.AcceptanceCriteria[index].Trim(),
                    CriterionEvidenceOwner.Acceptance, CriterionEvidenceState.Pending, CriterionEvidenceScopes.FullAcceptanceGate,
                    $"accepted Planner directive {identity.StableId}", recordedAt);
            var prior = (existing.PlannerSources ?? []).SingleOrDefault(item => item.Identity == identity);
            if (prior is not null)
            {
                if (!prior.Directive.SemanticallyEquals(source.Directive))
                    return $"Conflicting accepted Planner directive {identity.StableId}; plan correction required.";
                continue;
            }
            var establishesOwnership = matches.Length == 0 ||
                matches[0].PlannerSources?.Any(item => item.EstablishesOwnership) == true;
            planned[id] = existing with { PlannerSources = [.. existing.PlannerSources ?? [],
                source with { EstablishesOwnership = establishesOwnership }] };
        }
        changes = planned.Values.ToArray();
        return null;
    }

    internal void ApplyPlannerAcceptanceOwnership(IReadOnlyList<CriterionEvidenceObligation> changes)
    {
        foreach (var obligation in changes)
        {
            var index = _criterionEvidenceObligations.FindIndex(item => item.Id == obligation.Id);
            if (index < 0) _criterionEvidenceObligations.Add(obligation);
            else _criterionEvidenceObligations[index] = obligation;
        }
    }

    internal bool HasCurrentPlannerExecutionAuthority(CriterionEvidenceObligation obligation) =>
        obligation.PlannerSources is not { } sources || !sources.Any(item => item.EstablishesOwnership) ||
        sources.Any(item => item.EstablishesOwnership && item.Identity.GoalId == Id.Value &&
            item.Identity.BriefVersion == AuthoritativeBrief.Version &&
            item.Identity.CriterionIndex == obligation.CriterionNumber &&
            item.Directive.CriterionIndex == item.Identity.CriterionIndex &&
            item.Directive.EvidenceKey == item.Identity.EvidenceKey &&
            item.Directive.Availability == "post-implementation" && GateTestObligation.IsAcceptanceGateOwner(item.Directive.Owner) &&
            _tasks.Any(task => task.Id.Value == item.Identity.RequestingTaskId &&
                PlannerEvidenceCompletion.TryGetCurrentAcceptedBatch(this, task, out var batch, out _, out _) &&
                batch is { IsMalformed: false } && batch.Directives.Any(directive =>
                    item.Directive.SemanticallyEquals(directive.PlannerEvidence))));

    internal CriterionEvidenceObligation MapCriterionEvidenceOwner(
        int criterionIndex,
        int criterionVersion,
        CriterionEvidenceOwner owner,
        string actor,
        DateTimeOffset recordedAt,
        string? requiredScope = null,
        string? findingStableId = null,
        string? expectedCandidateSha = null)
    {
        if (owner is not (CriterionEvidenceOwner.Acceptance or CriterionEvidenceOwner.Operator))
            throw new ArgumentOutOfRangeException(nameof(owner), "Only Acceptance or Operator may be assigned by an operator mapping.");
        if (string.IsNullOrWhiteSpace(expectedCandidateSha))
            throw new ArgumentException("An operator mapping must bind the obligation to the current candidate SHA.", nameof(expectedCandidateSha));

        var specVersion = _refinedSpecVersions.SingleOrDefault(version => version.Version == criterionVersion)
            ?? throw new InvalidOperationException($"Criterion version {criterionVersion} is not present on goal '{Id.Value}'.");
        if (specVersion.IsSuperseded)
            throw new InvalidOperationException($"Criterion version {criterionVersion} is superseded and cannot receive a new ownership mapping.");
        if (criterionIndex < 0 || criterionIndex >= specVersion.Spec.AcceptanceCriteria.Count)
            throw new ArgumentOutOfRangeException(nameof(criterionIndex), $"Criterion {criterionIndex + 1} is not present in version {criterionVersion}, which has {specVersion.Spec.AcceptanceCriteria.Count} criteria numbered 1 to {specVersion.Spec.AcceptanceCriteria.Count}.");

        var id = CriterionEvidenceObligation.BuildId(criterionVersion, criterionIndex);
        var existingIndex = _criterionEvidenceObligations.FindIndex(item => item.Id == id);
        if (existingIndex >= 0 && _criterionEvidenceObligations[existingIndex].Phase == CriterionEvidencePhase.PostLanding)
            throw new InvalidOperationException("Post-landing authority can only be declared through validated refinement and cannot be rebound by ownership mapping.");
        var normalizedScope = RequireText(
            requiredScope ?? (owner == CriterionEvidenceOwner.Acceptance
                ? CriterionEvidenceScopes.FullAcceptanceGate
                : "operator observation"),
            nameof(requiredScope));
        if (owner == CriterionEvidenceOwner.Acceptance &&
            !string.Equals(normalizedScope, CriterionEvidenceScopes.FullAcceptanceGate, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Acceptance-owned evidence must require '{CriterionEvidenceScopes.FullAcceptanceGate}', the only scope the deterministic acceptance executor can prove.",
                nameof(requiredScope));
        }

        var mapped = new CriterionEvidenceObligation(
            id,
            criterionIndex,
            criterionVersion,
            RequireText(specVersion.Spec.AcceptanceCriteria[criterionIndex], nameof(criterionIndex)),
            owner,
            existingIndex >= 0 ? _criterionEvidenceObligations[existingIndex].State : CriterionEvidenceState.Pending,
            normalizedScope,
            $"operator mapping by {NormalizeSingleLine(actor, nameof(actor))}",
            recordedAt,
            FindingStableId: string.IsNullOrWhiteSpace(findingStableId)
                ? null
                : NormalizeSingleLine(findingStableId, nameof(findingStableId)),
            CandidateSha: existingIndex >= 0 ? _criterionEvidenceObligations[existingIndex].CandidateSha : null,
            ReceiptId: existingIndex >= 0 ? _criterionEvidenceObligations[existingIndex].ReceiptId : null,
            Detail: existingIndex >= 0 ? _criterionEvidenceObligations[existingIndex].Detail : null,
            ExpectedCandidateSha: NormalizeSha(expectedCandidateSha));
        if (existingIndex < 0)
        {
            _criterionEvidenceObligations.Add(mapped);
            return mapped;
        }

        var existing = _criterionEvidenceObligations[existingIndex];
        if (existing.Owner == owner &&
            string.Equals(existing.RequiredScope, mapped.RequiredScope, StringComparison.Ordinal) &&
            string.Equals(existing.ExpectedCandidateSha, mapped.ExpectedCandidateSha, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(existing.FindingStableId, mapped.FindingStableId, StringComparison.Ordinal))
        {
            if (existing.PlannerSources?.Any(source => source.EstablishesOwnership) != true &&
                !WorkerCandidateOperatorEvidenceBinding.CanFollowWorkerCandidate(existing))
                return existing;
            // A matching explicit mapping establishes independent authority. Keep
            // Planner provenance as history and preserve every evidence receipt.
            mapped = existing with
            {
                Provenance = mapped.Provenance,
                RecordedAt = mapped.RecordedAt,
                PlannerSources = existing.PlannerSources?.Select(source => source with { EstablishesOwnership = false }).ToArray()
            };
            _criterionEvidenceObligations[existingIndex] = mapped;
            return mapped;
        }

        if (existing.State == CriterionEvidenceState.Satisfied &&
            string.Equals(existing.CandidateSha, mapped.ExpectedCandidateSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Criterion obligation '{id}' is already satisfied for this candidate and cannot be re-owned.");

        mapped = mapped with
        {
            State = CriterionEvidenceState.Pending,
            CandidateSha = null,
            ReceiptId = null,
            Detail = null,
            PriorReceipts = existing.ArchiveCurrentReceipt()
        };
        _criterionEvidenceObligations[existingIndex] = mapped;
        return mapped;
    }

    internal CriterionEvidenceObligation RecordCriterionEvidence(
        string obligationId,
        CriterionEvidenceOwner owner,
        string candidateSha,
        string receiptId,
        string scope,
        bool passed,
        string detail,
        DateTimeOffset recordedAt,
        CriterionPostLandingObservation? observation = null,
        string? actor = null,
        OperatorActorKind? observationActorKind = null)
    {
        var index = _criterionEvidenceObligations.FindIndex(item => item.Id == obligationId);
        if (index < 0)
            throw new KeyNotFoundException($"Criterion evidence obligation '{obligationId}' was not found.");

        var existing = _criterionEvidenceObligations[index];
        if (existing.State == CriterionEvidenceState.Superseded)
            throw new InvalidOperationException($"Criterion evidence obligation '{obligationId}' is Superseded and cannot record evidence.");
        if (existing.Phase == CriterionEvidencePhase.PostLanding &&
            (existing.Publication is not { } publication || publication.GoalId != Id.Value ||
             !string.Equals(publication.CandidateRevision, candidateSha, StringComparison.OrdinalIgnoreCase) ||
             observation is null || string.IsNullOrWhiteSpace(actor) ||
             observationActorKind is not (null or OperatorActorKind.Human or OperatorActorKind.Agent) ||
             !CriterionEvidenceLifecycle.MatchesObservation(existing, observation, recordedAt)))
            throw new InvalidOperationException("Post-landing evidence requires attributed activation and a subsequent matching observation of the original landed artifact.");
        if (existing.Phase != CriterionEvidencePhase.PostLanding &&
            (observation is not null || actor is not null || observationActorKind is not null))
            throw new InvalidOperationException("Observation metadata cannot change an obligation's phase.");
        var replacesStaleOperatorEvidence = passed && owner == CriterionEvidenceOwner.Operator &&
            existing.Owner == CriterionEvidenceOwner.Operator && existing.Phase == CriterionEvidencePhase.PreLanding &&
            existing.State == CriterionEvidenceState.Satisfied &&
            !string.Equals(existing.CandidateSha, candidateSha?.Trim(), StringComparison.OrdinalIgnoreCase);
        // A worker binding makes the request visible early. An explicit mapping fixes the receipt's candidate.
        var followsWorkerCandidate = !string.IsNullOrWhiteSpace(existing.ExpectedCandidateSha) &&
            WorkerCandidateOperatorEvidenceBinding.CanFollowWorkerCandidate(existing);
        if (owner is not (CriterionEvidenceOwner.Acceptance or CriterionEvidenceOwner.Operator) ||
            existing.Owner != owner ||
            (existing.Owner == CriterionEvidenceOwner.Acceptance && string.IsNullOrWhiteSpace(existing.ExpectedCandidateSha)) ||
            (!replacesStaleOperatorEvidence && !followsWorkerCandidate && !string.IsNullOrWhiteSpace(existing.ExpectedCandidateSha) &&
             !string.Equals(existing.ExpectedCandidateSha, candidateSha, StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(existing.RequiredScope, RequireText(scope, nameof(scope)), StringComparison.Ordinal))
            throw new InvalidOperationException($"Evidence receipt is incompatible with obligation '{obligationId}'.");

        candidateSha = RequireText(candidateSha, nameof(candidateSha));
        receiptId = RequireText(receiptId, nameof(receiptId));
        detail = RequireText(detail, nameof(detail));
        var incoming = new CriterionEvidenceReceipt(owner, candidateSha, receiptId, scope.Trim(), passed,
            detail, existing.Provenance, recordedAt, observation, actor, observationActorKind);
        if (existing.FindReceipt(receiptId) is { } recorded)
        {
            if (recorded.HasSamePayload(incoming)) return existing;
            throw new InvalidOperationException($"Receipt '{receiptId}' already identifies different evidence for obligation '{obligationId}'.");
        }
        if (existing.State == CriterionEvidenceState.Satisfied && !replacesStaleOperatorEvidence)
        {
            throw new InvalidOperationException($"Criterion obligation '{obligationId}' is already satisfied by an incompatible receipt.");
        }

        var updated = existing with
        {
            State = passed ? CriterionEvidenceState.Satisfied : CriterionEvidenceState.Failed,
            ExpectedCandidateSha = replacesStaleOperatorEvidence || followsWorkerCandidate ? candidateSha : existing.ExpectedCandidateSha,
            CandidateSha = candidateSha,
            ReceiptId = receiptId,
            Detail = detail,
            RecordedAt = recordedAt,
            Observation = observation,
            ObservationActor = actor,
            ObservationActorKind = observationActorKind,
            PriorReceipts = existing.ArchiveCurrentReceipt()
        };
        _criterionEvidenceObligations[index] = updated;
        return updated;
    }

    internal bool BindOperatorEvidenceToWorkerCandidate(string candidateSha, DateTimeOffset recordedAt)
    {
        var changed = false;
        for (var index = 0; index < _criterionEvidenceObligations.Count; index++)
        {
            var obligation = _criterionEvidenceObligations[index];
            if (!IsCurrentCriterionEvidenceObligation(obligation)) continue;

            var bound = WorkerCandidateOperatorEvidenceBinding.Apply(obligation, candidateSha, recordedAt);
            if (ReferenceEquals(bound, obligation)) continue;

            _criterionEvidenceObligations[index] = bound;
            changed = true;
        }
        return changed;
    }

    internal CriterionEvidenceObligation? BindDeferredCriterionObligation(
        int criterionIndex,
        int criterionVersion,
        string? candidateSha,
        DateTimeOffset recordedAt)
    {
        var normalizedCandidate = NormalizeSha(candidateSha);
        if (normalizedCandidate is null)
            return null;

        var id = CriterionEvidenceObligation.BuildId(criterionVersion, criterionIndex);
        var index = _criterionEvidenceObligations.FindIndex(item => item.Id == id);
        if (index < 0)
            return null;

        var obligation = _criterionEvidenceObligations[index];
        if (obligation.Publication is not null && obligation.IsValidatedPostLanding) return obligation;
        // The binding follows the commit a Reviewer reviewed; evidence moves only through the equivalence check.
        var bound = ReviewedCandidateEvidenceBinding.Apply(obligation, normalizedCandidate, recordedAt);
        _criterionEvidenceObligations[index] = bound;
        return bound;
    }

    internal CriterionEvidenceObligation RephaseCriterionEvidenceObligation(
        string obligationId, CriterionObservationScope? scope, string actor, string reason, DateTimeOffset recordedAt)
    {
        var index = _criterionEvidenceObligations.FindIndex(item => item.Id == obligationId);
        if (index < 0)
            throw new KeyNotFoundException($"Criterion evidence obligation '{obligationId}' was not found.");

        var result = CriterionEvidenceRephase.Apply(_criterionEvidenceObligations[index], scope, actor, reason, recordedAt);
        _criterionEvidenceObligations[index] = result;
        return result;
    }

    internal CriterionEvidenceObligation SupersedeCriterionEvidenceObligation(
        string obligationId, string actor, string reason, DateTimeOffset recordedAt, GoalLifecycleState? lifecycleState)
    {
        var index = _criterionEvidenceObligations.FindIndex(item => item.Id == obligationId);
        if (index < 0)
            throw new KeyNotFoundException($"Criterion evidence obligation '{obligationId}' was not found.");

        var result = CriterionEvidenceSupersession.Apply(Status, lifecycleState, _criterionEvidenceObligations[index], actor, reason, recordedAt);
        _criterionEvidenceObligations[index] = result;
        return result;
    }

    internal CriterionEvidenceObligation RepairMalformedCriterionEvidenceObligation(
        string malformedObligationId,
        int criterionIndex,
        int criterionVersion,
        CriterionEvidenceOwner owner,
        string actor,
        string reason,
        DateTimeOffset recordedAt,
        string? requiredScope = null,
        string? findingStableId = null,
        string? expectedCandidateSha = null)
    {
        var sourceIndex = _criterionEvidenceObligations.FindIndex(item => item.Id == malformedObligationId);
        if (sourceIndex < 0)
            throw new KeyNotFoundException($"Malformed criterion evidence obligation '{malformedObligationId}' was not found.");

        var source = _criterionEvidenceObligations[sourceIndex];
        if (source.Owner != CriterionEvidenceOwner.Unknown || source.State != CriterionEvidenceState.Pending)
            throw new InvalidOperationException($"Criterion evidence obligation '{malformedObligationId}' is not an unresolved malformed claim.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A malformed obligation repair reason is required.", nameof(reason));

        var replacement = MapCriterionEvidenceOwner(
            criterionIndex, criterionVersion, owner, actor, recordedAt, requiredScope, findingStableId, expectedCandidateSha);
        var repairProvenance = $"repaired by {NormalizeSingleLine(actor, nameof(actor))} at {recordedAt:u}; reason={NormalizeSingleLine(reason, nameof(reason))}";
        if (string.Equals(source.Id, replacement.Id, StringComparison.Ordinal))
        {
            var replacementIndex = _criterionEvidenceObligations.FindIndex(item => item.Id == replacement.Id);
            var storedReplacement = replacement with { Provenance = $"{replacement.Provenance}; {repairProvenance}" };
            _criterionEvidenceObligations[replacementIndex] = storedReplacement;
            return storedReplacement;
        }

        _criterionEvidenceObligations[sourceIndex] = source with
        {
            State = CriterionEvidenceState.Repaired,
            Provenance = $"{source.Provenance}; {repairProvenance}",
            Detail = null,
            ReplacementObligationId = replacement.Id,
            ReplacementOwner = replacement.Owner
        };
        return replacement;
    }

    internal CriterionEvidenceObligation BindPostLandingDutyToPublication(
        string obligationId, GoalPromotionFact publication, string actor, string reason, DateTimeOffset recordedAt)
    {
        var index = _criterionEvidenceObligations.FindIndex(item => item.Id == obligationId);
        if (index < 0)
            throw new KeyNotFoundException($"Criterion evidence obligation '{obligationId}' was not found.");

        var duty = _criterionEvidenceObligations[index];
        var version = _refinedSpecVersions.SingleOrDefault(item => item.Version == duty.CriterionVersion);
        ValidatePublicationBinding(Status, Id.Value, duty, publication, version?.RecordedAt);

        var normalizedActor = NormalizeSingleLine(actor, nameof(actor));
        var normalizedReason = NormalizeSingleLine(reason, nameof(reason));
        var bound = duty with
        {
            Publication = publication,
            ExpectedCandidateSha = publication.CandidateRevision,
            Provenance = $"{duty.Provenance}; publication bound to landing by {normalizedActor} at {recordedAt:u}; reason={normalizedReason}"
        };
        if (!bound.HasValidEvidenceState)
            throw new InvalidOperationException($"Criterion evidence obligation '{obligationId}' has an invalid evidence state.");

        _criterionEvidenceObligations[index] = bound;
        return bound;
    }

    internal static void ValidatePublicationBinding(
        GoalStatus status, string goalId, CriterionEvidenceObligation duty, GoalPromotionFact publication,
        DateTimeOffset? criterionVersionRecordedAt)
    {
        ArgumentNullException.ThrowIfNull(publication);
        if (status != GoalStatus.Completed)
            throw new InvalidOperationException("Binding a post-landing duty requires a Completed goal.");
        if (publication.GoalId != goalId)
            throw new InvalidOperationException("Publication belongs to another goal.");
        if (!duty.IsValidatedPostLanding)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' is not a validated post-landing duty.");
        if (duty.State == CriterionEvidenceState.Superseded)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' is Superseded.");
        if (duty.ReceiptId is not null)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' already has a receipt.");
        if (duty.PriorReceipts is { Count: > 0 })
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' has prior receipts.");
        if (duty.Publication is not null)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' is already published.");
        if (duty.State != CriterionEvidenceState.Pending)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' must be Pending.");
        if (criterionVersionRecordedAt is null || criterionVersionRecordedAt > publication.PromotedAt)
            throw new InvalidOperationException($"Criterion evidence obligation '{duty.Id}' requires a criterion version recorded by the publication time.");
    }

    internal void BindPostLandingPublication(GoalPromotionFact publication)
    {
        if (publication.GoalId != Id.Value) throw new InvalidOperationException("Publication belongs to another goal.");
        var eligible = _criterionEvidenceObligations.Where(item => item.IsValidatedPostLanding && item.State != CriterionEvidenceState.Superseded &&
            item.Publication is null && IsCurrentCriterionEvidenceObligation(item) &&
            _refinedSpecVersions.Any(version => version.Version == item.CriterionVersion &&
                version.RecordedAt <= publication.PromotedAt)).ToArray();
        foreach (var duty in eligible)
        {
            if (duty.ExpectedCandidateSha is not null &&
                !string.Equals(duty.ExpectedCandidateSha, publication.CandidateRevision, StringComparison.OrdinalIgnoreCase))
            {
                var declaration = _refinedSpecVersions.Single(version => version.Version == duty.CriterionVersion)
                    .Spec.CriterionEvidenceDeclarations.FirstOrDefault(item => item.Criterion == duty.Criterion);
                // Keep the pin at rephase and rebind at landing: the publication belongs to this goal,
                // and a duty with no receipts has no evidence attached to the earlier artifact.
                if (duty.State != CriterionEvidenceState.Pending || duty.ReceiptId is not null ||
                    duty.PriorReceipts is { Count: > 0 } || !CriterionEvidenceRephase.IsRecordedRephase(duty, declaration))
                    continue;
            }
            var index = _criterionEvidenceObligations.FindIndex(item => item.Id == duty.Id);
            _criterionEvidenceObligations[index] = duty with
            {
                ExpectedCandidateSha = publication.CandidateRevision, Publication = publication
            };
        }
    }

    private void ValidateCriterionLifecycleRefinement(RefinedSpec spec)
    {
        CriterionEvidenceLifecycle.Validate(spec);
        foreach (var existing in _criterionEvidenceObligations)
        {
            if (!spec.AcceptanceCriteria.Contains(existing.Criterion, StringComparer.Ordinal)) continue;
            var declaration = spec.CriterionEvidenceDeclarations.SingleOrDefault(item => item.Criterion == existing.Criterion);
            if ((existing.ReceiptId is not null || existing.PriorReceipts is { Count: > 0 } || existing.Publication is not null) &&
                (existing.Phase != (declaration?.Phase ?? CriterionEvidencePhase.PreLanding) ||
                 existing.ObservationScope != declaration?.ObservationScope))
                throw new InvalidOperationException("An evidenced or published obligation's phase and observation scope cannot change.");
        }
    }

    private void EnsureCriterionEvidenceObligations(RefinedSpec spec, int criterionVersion, DateTimeOffset recordedAt)
    {
        for (var index = 0; index < spec.AcceptanceCriteria.Count; index++)
        {
            var id = CriterionEvidenceObligation.BuildId(criterionVersion, index);
            if (_criterionEvidenceObligations.Any(existing => existing.Id == id))
            {
                continue;
            }

            var criterion = RequireText(spec.AcceptanceCriteria[index], nameof(spec));
            var declarations = spec.CriterionEvidenceDeclarations.Where(item => item.Criterion == criterion).ToArray();
            if (declarations.Length > 0)
            {
                var declaration = declarations[0];
                var declaredOwner = spec.OperatorOwnedAcceptanceCriteria.Count(item => item == criterion) == 1 &&
                    !spec.AcceptanceGateOwnedAcceptanceCriteria.Contains(criterion)
                    ? CriterionEvidenceOwner.Operator : CriterionEvidenceOwner.Unknown;
                if (declarations.Length != 1 || !CriterionEvidenceLifecycle.IsValid(declaration.Phase, declaredOwner, declaration.ObservationScope) ||
                    declaration.Phase == CriterionEvidencePhase.PostLanding && !declaration.Atomic)
                {
                    var rule = declarations.Length != 1
                        ? CriterionEvidenceDeclarationRule.DeclarationCount
                        : declaration.Phase == CriterionEvidencePhase.PostLanding && declaredOwner != CriterionEvidenceOwner.Operator
                            ? CriterionEvidenceDeclarationRule.Owner
                            : CriterionEvidenceDeclarationRule.PhaseAndScope;
                    _criterionEvidenceObligations.Add(new(id, index, criterionVersion, criterion,
                        CriterionEvidenceOwner.Unknown, CriterionEvidenceState.Pending, "lifecycle declaration repair required",
                        CriterionEvidenceLifecycle.DescribeDeclarationFailure(criterion, rule), recordedAt));
                    continue;
                }
                if (declaration.Phase == CriterionEvidencePhase.PostLanding)
                {
                    _criterionEvidenceObligations.Add(new(id, index, criterionVersion, criterion,
                        CriterionEvidenceOwner.Operator, CriterionEvidenceState.Pending, "operator observation",
                        "authoritative refined spec; explicit post-landing declaration", recordedAt,
                        Phase: declaration.Phase, ObservationScope: declaration.ObservationScope));
                    continue;
                }
            }
            var operatorOwnershipEntries = spec.OperatorOwnedAcceptanceCriteria.Count(item =>
                string.Equals(item.Trim(), criterion, StringComparison.Ordinal));
            if (operatorOwnershipEntries > 0)
            {
                _criterionEvidenceObligations.Add(new CriterionEvidenceObligation(
                    id,
                    index,
                    criterionVersion,
                    criterion,
                    operatorOwnershipEntries == 1 ? CriterionEvidenceOwner.Operator : CriterionEvidenceOwner.Unknown,
                    CriterionEvidenceState.Pending,
                    operatorOwnershipEntries == 1 ? "operator observation" : "ownership mapping required",
                    operatorOwnershipEntries == 1 ? "authoritative refined spec" : "ambiguous authoritative refined spec ownership",
                    recordedAt));
                continue;
            }

            var acceptanceOwnershipEntries = spec.AcceptanceGateOwnedAcceptanceCriteria.Count(item =>
                string.Equals(item.Trim(), criterion, StringComparison.Ordinal));
            if (acceptanceOwnershipEntries > 0)
            {
                _criterionEvidenceObligations.Add(new CriterionEvidenceObligation(
                    id,
                    index,
                    criterionVersion,
                    criterion,
                    acceptanceOwnershipEntries == 1 ? CriterionEvidenceOwner.Acceptance : CriterionEvidenceOwner.Unknown,
                    CriterionEvidenceState.Pending,
                    acceptanceOwnershipEntries == 1 ? CriterionEvidenceScopes.FullAcceptanceGate : "ownership mapping required",
                    acceptanceOwnershipEntries == 1 ? "authoritative refined spec" : "ambiguous authoritative refined spec ownership",
                    recordedAt));
                continue;
            }

            // Legacy refined specs may declare ownership only in the criterion.
            // Never infer authority from worker prose or overwrite a persisted claim.
            var marker = AcceptanceCriterionOwnershipMarker.Classify(criterion);
            if (marker.Classification == AcceptanceCriterionOwnershipClassification.OperatorOwned &&
                marker.ConflictingDeclaredOwner is null &&
                !_criterionEvidenceObligations.Any(existing =>
                    existing.CriterionVersion == criterionVersion && existing.CriterionIndex == index))
            {
                _criterionEvidenceObligations.Add(new CriterionEvidenceObligation(
                    id,
                    index,
                    criterionVersion,
                    criterion,
                    CriterionEvidenceOwner.Operator,
                    CriterionEvidenceState.Pending,
                    "operator observation",
                    $"authoritative refined spec v{criterionVersion}; explicit operator ownership marker",
                    recordedAt));
            }
            // Worker verification stays on task verification records. This
            // collection represents only proof that survives worker scope.
        }
    }

    internal void EnsureFailedRefinementCanBeDiscarded()
    {
        var versions = _refinedSpecVersions.Select(version => version.Version).ToHashSet();
        if (_criterionEvidenceObligations.Any(item => versions.Contains(item.CriterionVersion) &&
            (item.ReceiptId is not null || item.PriorReceipts is { Count: > 0 } || item.Publication is not null)))
            throw new InvalidOperationException("An evidenced or published obligation cannot be discarded by a brief revision.");
    }

    internal void DiscardRefinedSpecForFailedRefinement()
    {
        EnsureFailedRefinementCanBeDiscarded();
        var versions = _refinedSpecVersions.Select(version => version.Version).ToHashSet();
        _criterionEvidenceObligations.RemoveAll(item => versions.Contains(item.CriterionVersion));
        _refinedSpecVersions.Clear();
    }

    internal RefinedSpecVersion RecordRefinedSpec(RefinedSpec spec, DateTimeOffset recordedAt)
    {
        ValidateCriterionLifecycleRefinement(spec);
        var current = AuthoritativeRefinedSpecVersion;
        if (current is null)
        {
            var initial = new RefinedSpecVersion(1, spec, recordedAt, AuthoritativeBrief.Version);
            _refinedSpecVersions.Add(initial);
            EnsureCriterionEvidenceObligations(spec, initial.Version, recordedAt);
            return initial;
        }

        var nextVersion = current.Version + 1;
        var currentIndex = _refinedSpecVersions.FindIndex(version => version.Version == current.Version);
        _refinedSpecVersions[currentIndex] = current with { SupersededByVersion = nextVersion };
        var replacement = new RefinedSpecVersion(
            nextVersion,
            spec,
            recordedAt,
            AuthoritativeBrief.Version);
        _refinedSpecVersions.Add(replacement);
        var priorNonWorkerObligations = _criterionEvidenceObligations
            .Where(item => item.Phase == CriterionEvidencePhase.PreLanding && item.CriterionVersion == current.Version &&
                           item.Owner is CriterionEvidenceOwner.Acceptance or CriterionEvidenceOwner.Operator &&
                           item.State != CriterionEvidenceState.Repaired)
            .ToArray();
        PreserveExplicitMappingsAcrossEquivalentRefinement(current, replacement, recordedAt);
        EnsureCriterionEvidenceObligations(spec, replacement.Version, recordedAt);
        CarryNonWorkerOwnershipAcrossRewrittenCriteria(current, replacement, priorNonWorkerObligations, recordedAt);
        return replacement;
    }

    private void CarryNonWorkerOwnershipAcrossRewrittenCriteria(
        RefinedSpecVersion superseded,
        RefinedSpecVersion replacement,
        IReadOnlyList<CriterionEvidenceObligation> priorNonWorkerObligations,
        DateTimeOffset recordedAt)
    {
        var priorOwnersByIndex = priorNonWorkerObligations.GroupBy(item => item.CriterionIndex);

        foreach (var priorOwners in priorOwnersByIndex)
        {
            if (priorOwners.Count() != 1 || priorOwners.Key >= replacement.Spec.AcceptanceCriteria.Count)
                continue;

            var index = priorOwners.Key;
            var id = CriterionEvidenceObligation.BuildId(replacement.Version, index);
            if (_criterionEvidenceObligations.Any(item => item.Id == id))
                continue;

            var priorOwner = priorOwners.Single();
            if (superseded.Spec.AcceptanceCriteria.Count != replacement.Spec.AcceptanceCriteria.Count)
            {
                _refinementOwnershipDiagnostics.Add(new RefinementOwnershipDiagnostic(
                    replacement.Version, index, superseded.Version, priorOwner.Owner,
                    $"Criterion {index} previously had owner {priorOwner.Owner}; index carry skipped because the criterion count changed from {superseded.Spec.AcceptanceCriteria.Count} to {replacement.Spec.AcceptanceCriteria.Count}."));
                continue;
            }

            var criterion = RequireText(replacement.Spec.AcceptanceCriteria[index], nameof(replacement));
            var declared = AcceptanceCriterionOwnershipMarker.ResolveDeclaredEvidenceOwner(criterion);
            if (declared.Kind == DeclaredEvidenceOwnerKind.Worker)
            {
                _refinementOwnershipDiagnostics.Add(new RefinementOwnershipDiagnostic(
                    replacement.Version, index, superseded.Version, priorOwner.Owner,
                    $"Criterion {index} previously had owner {priorOwner.Owner}; index carry skipped because the replacement criterion declares worker owner {declared.Role}."));
                continue;
            }

            _criterionEvidenceObligations.Add(new CriterionEvidenceObligation(
                id, index, replacement.Version, criterion, CriterionEvidenceOwner.Unknown,
                CriterionEvidenceState.Pending, "ownership mapping required",
                $"ownership carried from criterion-v{superseded.Version}-{index} (prior owner {priorOwner.Owner}); unresolved during refinement v{replacement.Version}; ownership mapping required",
                recordedAt));
            _refinementOwnershipDiagnostics.Add(new RefinementOwnershipDiagnostic(
                replacement.Version, index, superseded.Version, priorOwner.Owner,
                $"Criterion {index} previously had owner {priorOwner.Owner}; ownership mapping required."));
        }
    }

    private void PreserveExplicitMappingsAcrossEquivalentRefinement(
        RefinedSpecVersion superseded,
        RefinedSpecVersion replacement,
        DateTimeOffset recordedAt)
    {
        foreach (var existing in _criterionEvidenceObligations
                     .Where(item => item.Phase == CriterionEvidencePhase.PreLanding && item.CriterionVersion == superseded.Version &&
                                    item.Owner is CriterionEvidenceOwner.Acceptance or CriterionEvidenceOwner.Operator &&
                                    item.Provenance.StartsWith("operator mapping by ", StringComparison.Ordinal))
                     .ToArray())
        {
            var matches = replacement.Spec.AcceptanceCriteria
                .Select((criterion, index) => (criterion: criterion.Trim(), index))
                .Where(item => string.Equals(item.criterion, existing.Criterion, StringComparison.Ordinal))
                .ToArray();
            if (matches.Length != 1)
            {
                MarkExplicitMappingUnresolved(existing, replacement, recordedAt);
                continue;
            }

            var target = matches[0];
            var targetId = CriterionEvidenceObligation.BuildId(replacement.Version, target.index);
            if (_criterionEvidenceObligations.Any(item => item.Id == targetId))
            {
                MarkExplicitMappingUnresolved(existing, replacement, recordedAt);
                continue;
            }

            _criterionEvidenceObligations.Add(existing with
            {
                Id = targetId,
                CriterionIndex = target.index,
                CriterionVersion = replacement.Version,
                Criterion = target.criterion,
                State = CriterionEvidenceState.Pending,
                CandidateSha = null,
                ReceiptId = null,
                Detail = null,
                PriorReceipts = existing.ArchiveCurrentReceipt(),
                Provenance = $"{existing.Provenance}; carried forward from criterion-v{superseded.Version}-{existing.CriterionIndex}",
                RecordedAt = recordedAt
            });
        }
    }

    private void MarkExplicitMappingUnresolved(
        CriterionEvidenceObligation existing,
        RefinedSpecVersion replacement,
        DateTimeOffset recordedAt)
    {
        var existingIndex = _criterionEvidenceObligations.FindIndex(item => item.Id == existing.Id);
        _criterionEvidenceObligations[existingIndex] = existing with
        {
            Owner = CriterionEvidenceOwner.Unknown,
            State = CriterionEvidenceState.Pending,
            RequiredScope = "ownership mapping required",
            Provenance = $"{existing.Provenance}; unresolved during refinement v{replacement.Version}; explicit operator remapping required",
            CandidateSha = null,
            ReceiptId = null,
            Detail = null,
            ExpectedCandidateSha = null,
            PriorReceipts = existing.ArchiveCurrentReceipt()
        };
    }

    internal void RecordClarificationRound() => ClarificationRoundCount++;

    internal void RestoreClarificationRoundCount(int count) =>
        ClarificationRoundCount = Math.Max(0, count);

    internal void SetSourceBacklogItemId(string id)
    {
        SourceBacklogItemId = RequireText(id, nameof(id));
        SourceBacklogCoverage = null;
    }

    internal void SetSourceBacklogItemLink(string id, SourceBacklogCoverage coverage)
    {
        SourceBacklogItemId = RequireText(id, nameof(id));
        SourceBacklogCoverage = coverage;
    }

    internal void RecordAcceptanceFailure(
        IReadOnlyList<string> failedChecks,
        DateTimeOffset occurredAt,
        string? branchHeadSha = null,
        string? mainHeadSha = null,
        IReadOnlyList<AcceptanceCheckAttribution>? checkAttributions = null,
        string? baselineAttestation = null,
        string? attemptId = null,
        SoloAcceptanceFailureReceipt? soloFailureReceipt = null)
    {
        var checks = failedChecks
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _retainedAcceptanceFailure = checks.Length == 0
            ? null
            : new AcceptanceFailureSummary(
                occurredAt,
                checks,
                NormalizeSha(branchHeadSha),
                NormalizeSha(mainHeadSha),
                checkAttributions,
                string.IsNullOrWhiteSpace(baselineAttestation) ? null : baselineAttestation.Trim(),
                AttemptId: attemptId, SoloFailureReceipt: soloFailureReceipt);
        _acceptanceFailureDeferredForRetry = false;
    }

    internal void DeferAcceptanceFailureForRetry() =>
        _acceptanceFailureDeferredForRetry = _retainedAcceptanceFailure is not null;

    internal void RestoreAcceptanceFailureAfterRetryCancellation() =>
        _acceptanceFailureDeferredForRetry = false;

    internal void ClearAcceptanceFailure()
    {
        _retainedAcceptanceFailure = null;
        _acceptanceFailureDeferredForRetry = false;
    }

    public void RetainAcceptanceAttributionPending(AcceptanceAttributionPending pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (LifecycleStatus is not (GoalStatus.Verified or GoalStatus.AcceptanceFailed) ||
            LatestAcceptanceFailure is not { } failure || string.IsNullOrWhiteSpace(pending.CandidateSha) ||
            string.IsNullOrWhiteSpace(pending.MainSha) || pending.CandidateSha != failure.BranchHeadSha ||
            pending.MainSha != failure.MainHeadSha || string.IsNullOrWhiteSpace(pending.AttemptId) ||
            pending.Tests is not { Count: > 0 } || pending.Tests.Any(test =>
                !failure.FailedChecks.Contains(test.CheckName, StringComparer.Ordinal) ||
                string.IsNullOrWhiteSpace(test.TestIdentity) || string.IsNullOrWhiteSpace(test.BaselineEvidence) ||
                test.FirstReceipts is not { Count: > 0 } || test.RerunReceipts is not { Count: > 0 }))
            throw new InvalidOperationException("Pending attribution requires a bound retained acceptance failure and executed receipts.");
        _retainedAcceptanceFailure = failure with { AttributionPending = pending };
        SetStatus(GoalStatus.AcceptanceFailed);
    }

    internal void IncrementAutomaticAcceptanceRetryCount() => AutomaticAcceptanceRetryCount++;

    internal void ResetAutomaticAcceptanceRetryCount() => AutomaticAcceptanceRetryCount = 0;

    internal int IncrementOperatorAcceptanceRegateCount() => ++OperatorAcceptanceRegateCount;

    internal int RecordAcceptanceIdentityStale(string attemptId)
    {
        if (string.IsNullOrWhiteSpace(attemptId))
        {
            throw new ArgumentException("Acceptance attempt id is required.", nameof(attemptId));
        }

        if (LastAcceptanceIdentityStaleAttemptId == attemptId)
        {
            return ConsecutiveAcceptanceIdentityStaleCount;
        }

        LastAcceptanceIdentityStaleAttemptId = attemptId;
        return ++ConsecutiveAcceptanceIdentityStaleCount;
    }

    internal void ResetAcceptanceIdentityStale()
    {
        ConsecutiveAcceptanceIdentityStaleCount = 0;
        LastAcceptanceIdentityStaleAttemptId = null;
    }

    internal void RestoreAcceptanceIdentityStale(int count, string? attemptId)
    {
        ConsecutiveAcceptanceIdentityStaleCount = Math.Max(0, count);
        LastAcceptanceIdentityStaleAttemptId = attemptId;
    }

    internal void RestoreAcceptanceRetryCounts(int automaticRetryCount, int operatorRegateCount)
    {
        AutomaticAcceptanceRetryCount = Math.Max(0, automaticRetryCount);
        OperatorAcceptanceRegateCount = Math.Max(0, operatorRegateCount);
    }

    internal GoalHoldObservation ObserveHold(
        string state,
        string blocker,
        DateTimeOffset observedAt,
        TimeSpan stallThreshold,
        string? stableIdentity = null)
    {
        state = RequireText(state, nameof(state));
        blocker = RequireText(blocker, nameof(blocker));
        if (stallThreshold < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(stallThreshold));
        }

        var identity = GoalHoldState.BuildIdentity(state, blocker, stableIdentity);
        if (CurrentHold is null || !string.Equals(CurrentHold.Identity, identity, StringComparison.Ordinal))
        {
            CurrentHold = new GoalHoldState(identity, state, blocker, observedAt);
            return new GoalHoldObservation(CurrentHold, StateChanged: true, BecameStalled: false);
        }

        CurrentHold = CurrentHold with { Blocker = blocker };
        var repeatedFor = observedAt - CurrentHold.StartedAt;
        if (CurrentHold.StalledAt is null && repeatedFor >= stallThreshold && repeatedFor >= TimeSpan.Zero)
        {
            CurrentHold = CurrentHold with { StalledAt = observedAt };
            return new GoalHoldObservation(CurrentHold, StateChanged: true, BecameStalled: true);
        }

        return new GoalHoldObservation(CurrentHold, StateChanged: false, BecameStalled: false);
    }

    internal bool ClearHold()
    {
        if (CurrentHold is null)
        {
            return false;
        }

        CurrentHold = null;
        return true;
    }

    internal void RestoreHold(GoalHoldSnapshot? snapshot)
    {
        CurrentHold = snapshot is null
            ? null
            : new GoalHoldState(
                snapshot.Identity,
                snapshot.State,
                snapshot.Blocker,
                snapshot.StartedAt,
                snapshot.StalledAt);
    }

    private readonly object _timelineLock = new();
    private ImmutableList<ProgressEvent> _pendingTimeline = [];

    internal IReadOnlyList<ProgressEvent> PendingTimeline
    {
        get { lock (_timelineLock) return _pendingTimeline; }
    }

    internal void AcknowledgeTimeline(IReadOnlyList<ProgressEvent> pending)
    {
        lock (_timelineLock)
            _pendingTimeline = _pendingTimeline.RemoveRange(pending, ReferenceEqualityComparer.Instance);
    }

    internal void Append(ProgressEvent progressEvent)
    {
        lock (_timelineLock)
        {
            RestoreTimelineEntry(progressEvent);
            _pendingTimeline = _pendingTimeline.Add(progressEvent);
        }
    }

    internal void RestoreTimelineEntry(ProgressEvent progressEvent) =>
        ImmutableInterlocked.Update(ref _timeline, timeline => timeline.Add(progressEvent));

    internal void RemoveStagedProgress(ProgressEvent progressEvent)
    {
        lock (_timelineLock)
        {
            _pendingTimeline = _pendingTimeline.Remove(progressEvent, ReferenceEqualityComparer.Instance);
            ImmutableInterlocked.Update(ref _timeline, timeline =>
                timeline.Remove(progressEvent, ReferenceEqualityComparer.Instance));
        }
    }

    internal void CarryPendingFrom(Goal previous)
    {
        if (previous.PendingTimeline.Count == 0) return;
        var persisted = Timeline.GroupBy(TimelineEventKey).ToDictionary(group => group.Key, group => group.Count());
        foreach (var entry in previous.PendingTimeline)
        {
            var key = TimelineEventKey(entry);
            if (persisted.GetValueOrDefault(key) > 0)
                persisted[key]--;
            else
                Append(entry);
        }
    }

    internal GoalBriefVersion ReviseBrief(
        string newBrief, string? reason, DateTimeOffset recordedAt, bool allowUnchanged = false)
    {
        if (IsTerminal)
        {
            throw new GoalBriefRevisionNotAllowedException(
                $"Goal '{Id.Value}' is {Status} and terminal goals cannot be revised.");
        }

        if (string.IsNullOrWhiteSpace(newBrief))
        {
            throw new ArgumentException("Goal brief cannot be empty.", nameof(newBrief));
        }

        var normalizedBrief = newBrief.Trim();
        var current = AuthoritativeBrief;
        if (!allowUnchanged &&
            string.Equals(NormalizeLineEndings(current.Text), NormalizeLineEndings(normalizedBrief), StringComparison.Ordinal))
        {
            throw new GoalBriefRevisionNoChangeException(
                $"Submitted brief is identical to authoritative brief v{current.Version} after line-ending normalization.");
        }

        var nextVersionNumber = current.Version + 1;
        var currentIndex = _briefVersions.FindIndex(version => version.Version == current.Version);
        _briefVersions[currentIndex] = current with { SupersededByVersion = nextVersionNumber };
        var next = new GoalBriefVersion(
            nextVersionNumber,
            normalizedBrief,
            recordedAt,
            NormalizeOptionalText(reason));
        _briefVersions.Add(next);
        return next;
    }

    internal void AddTask(TaskSpec task) => _tasks.Add(task);

    internal void AddTaskBeforeRole(TaskSpec task, AgentRole beforeRole)
    {
        var index = _tasks.FindIndex(candidate => candidate.RequiredRole == beforeRole);
        if (index < 0)
        {
            throw new InvalidOperationException($"Cannot insert a task before missing role {beforeRole}.");
        }

        _tasks.Insert(index, task);
    }

    internal void AddDependency(GoalId dependencyId)
    {
        if (_dependsOn.Add(dependencyId)) GoalEffectivePriorityIndex.RecordSeeds(this, [dependencyId]);
    }

    internal bool RemoveDependency(GoalId dependencyId)
    {
        if (!_dependsOn.Remove(dependencyId)) return false;
        GoalEffectivePriorityIndex.RecordSeeds(this, [dependencyId]);
        return true;
    }

    internal int ClearDependencies()
    {
        var count = _dependsOn.Count;
        if (count > 0) GoalEffectivePriorityIndex.RecordSeeds(this, _dependsOn);
        _dependsOn.Clear();
        return count;
    }

    internal bool AddEffectiveAcceptanceCriteriaCorrection(EffectiveAcceptanceCriteriaCorrection correction)
    {
        var normalizedSuperseded = RequireText(correction.SupersededCriterion, nameof(correction.SupersededCriterion));
        var normalizedCorrection = RequireText(correction.Correction, nameof(correction.Correction));
        var normalizedActor = NormalizeSingleLine(correction.Actor, nameof(correction.Actor));
        var normalizedDispositions = correction.Dispositions?.Select(disposition => new CriterionDisposition(
            RequireText(disposition.Criterion, nameof(disposition.Criterion)),
            NormalizeSingleLine(disposition.Disposition, nameof(disposition.Disposition)))).ToArray();
        var normalized = correction with
        {
            SupersededCriterion = normalizedSuperseded,
            Correction = normalizedCorrection,
            Actor = normalizedActor,
            CapturedAcceptanceCriteriaHash = NormalizeOptionalText(correction.CapturedAcceptanceCriteriaHash),
            Dispositions = normalizedDispositions
        };

        var duplicate = normalized.IsWaiver
            ? _effectiveAcceptanceCriteriaCorrections.Any(existing =>
                existing.IsWaiver &&
                string.Equals(existing.SupersededCriterion, normalized.SupersededCriterion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.Actor, normalized.Actor, StringComparison.OrdinalIgnoreCase))
            : _effectiveAcceptanceCriteriaCorrections.Any(existing =>
                !existing.IsWaiver &&
                string.Equals(existing.SupersededCriterion, normalized.SupersededCriterion, StringComparison.Ordinal) &&
                string.Equals(existing.Correction, normalized.Correction, StringComparison.Ordinal) &&
                string.Equals(existing.Actor, normalized.Actor, StringComparison.Ordinal) &&
                existing.RecordedAt == normalized.RecordedAt &&
                existing.SourceTaskId == normalized.SourceTaskId &&
                existing.SourceKind == normalized.SourceKind);
        if (duplicate)
        {
            return false;
        }

        _effectiveAcceptanceCriteriaCorrections.Add(normalized);
        return true;
    }

    // A snapshot transferred to a new kernel can include history from before
    // lifecycle observation began. An ordinary save of this live goal still owns
    // its entire pending batch, even when a writer is attached late.
    private ProgressEvent? _lastUnobservedEntry;
    internal int ImportedTimelineCount { get; set; }

    internal void CaptureTimelineImportBoundary()
    {
        lock (_timelineLock)
        {
            if (_pendingTimeline.Count > 0 && _pendingTimeline.Count == TimelineCount)
                _lastUnobservedEntry ??= _pendingTimeline[^1];
        }
    }

    internal GoalSnapshot ToSnapshot(bool includeDeferredRows = true)
    {
        if (IsMetadataOnly)
        {
            return new GoalSnapshot(
                Id.Value,
                Objective,
                Status,
                [],
                [],
                IsMetadataOnly: true,
                ResultCommit: MetadataResultCommit,
                CreatedAt: MetadataCreatedAt,
                TerminatedAt: MetadataTerminatedAt);
        }

        ImmutableList<ProgressEvent> pending;
        ImmutableList<ProgressEvent> captured;
        lock (_timelineLock)
        {
            pending = _pendingTimeline;
            captured = _timeline;
        }
        var briefVersions = DispatchSnapshotShaping.BriefLookup(_briefVersions);
        return new GoalSnapshot(
            Id.Value,
            Objective,
            Status,
            _tasks.Select(task => task.ToSnapshot(briefVersions, includeDeferredRows)).ToList(),
            (includeDeferredRows && _storedTimeline is not null ? Timeline : captured).Select(SnapshotProgressEvent).ToList(),
            _dependsOn.Count > 0 ? _dependsOn.Select(id => id.Value).ToList() : null,
            SourceBacklogItemId,
            _refinedSpecVersions.Count == 0 && RefinedSpec is { } spec ? ToRefinedSpecSnapshot(spec) : null,
            RetainedAcceptanceFailure is null
                ? null
                : new AcceptanceFailureSnapshot(
                    RetainedAcceptanceFailure.OccurredAt,
                    RetainedAcceptanceFailure.FailedChecks.ToList(),
                    RetainedAcceptanceFailure.BranchHeadSha,
                    RetainedAcceptanceFailure.MainHeadSha,
                    RetainedAcceptanceFailure.CheckAttributions?.ToList(),
                    RetainedAcceptanceFailure.BaselineAttestation, RetainedAcceptanceFailure.AttributionPending,
                    RetainedAcceptanceFailure.AttemptId, RetainedAcceptanceFailure.SoloFailureReceipt),
            _effectiveAcceptanceCriteriaCorrections.Count == 0
                ? null
                : _effectiveAcceptanceCriteriaCorrections.Select(correction => new EffectiveAcceptanceCriteriaCorrectionSnapshot(
                    correction.SupersededCriterion,
                    correction.Correction,
                    correction.Actor,
                    correction.RecordedAt,
                    correction.SourceTaskId?.Value,
                    correction.SourceKind,
                    correction.IsWaiver,
                    correction.CapturedAcceptanceCriteriaHash,
                    correction.Dispositions)).ToList(),
            AutomaticAcceptanceRetryCount: AutomaticAcceptanceRetryCount,
            OperatorAcceptanceRegateCount: OperatorAcceptanceRegateCount,
            ConsecutiveAcceptanceIdentityStaleCount: ConsecutiveAcceptanceIdentityStaleCount,
            LastAcceptanceIdentityStaleAttemptId: LastAcceptanceIdentityStaleAttemptId,
            Priority: Priority == GoalPriority.Normal ? null : GoalPriorities.Format(Priority),
            CurrentHold: CurrentHold is null
                ? null
                : new GoalHoldSnapshot(
                    CurrentHold.Identity,
                    CurrentHold.State,
                    CurrentHold.Blocker,
                    CurrentHold.StartedAt,
                    CurrentHold.StalledAt),
            ClarificationRoundCount: ClarificationRoundCount,
            BriefVersions: _briefVersions.ToArray(),
            RefinedSpecVersions: _refinedSpecVersions
                .Select(version => new RefinedSpecVersionSnapshot(
                    version.Version,
                    ToRefinedSpecSnapshot(version.Spec),
                    version.RecordedAt,
                    version.BriefVersion,
                    version.SupersededByVersion))
                .ToArray(),
            SourceBacklogCoverage: SourceBacklogCoverage,
            SliceBatchParentId: SliceBatchParentId?.Value,
            AcceptanceFailureDeferredForRetry: _acceptanceFailureDeferredForRetry,
            CriterionEvidenceObligations: _criterionEvidenceObligations.Count == 0 ? null : _criterionEvidenceObligations.ToArray(),
            GateTestObligations: _gateTestObligations.Count == 0 ? null : _gateTestObligations.ToArray(),
            PriorityScheduling: PriorityScheduling,
            Isolation: Isolation == GoalIsolation.None ? null : GoalIsolations.Format(Isolation),
            ExplicitDisposition: ExplicitDisposition,
            ParkedLifecycleStatus: ParkedLifecycleStatus,
            LandingBlocker: LandingBlocker,
            DeliveredForReview: DeliveredForReview, Repositories: Repositories)
        {
            TickRowVersion = includeDeferredRows ? null : _tickRowVersion,
            ImportedTimelineCount = ImportedTimelineCount,
            TimelineImportBoundary = _lastUnobservedEntry is { } boundary && captured.Count == pending.Count
                ? pending.IndexOf(boundary, 0, pending.Count, ReferenceEqualityComparer.Instance) + 1
                : ImportedTimelineCount,
            CapturedPendingTimeline = pending,
            AcknowledgeTimeline = pending.Count == 0 ? null : () => AcknowledgeTimeline(pending),
            DeferredTimeline = includeDeferredRows ? null : _deferredTimeline
        };
    }

    internal static ProgressEventSnapshot SnapshotProgressEvent(ProgressEvent evt) => new(
        evt.GoalId.Value, evt.TaskId?.Value, evt.Kind, evt.Message, evt.OccurredAt, evt.RequeueSkipped,
        evt.OperatorGates, evt.OperatorIntentApplied, evt.HumanInputSuperseded, evt.TickOutcome, evt.Failure,
        evt.OperatorIntentCreatedAt, evt.PreTesterEvidence, evt.FindingEvidenceRequest,
        evt.PreReviewMappingSuppression, evt.TaskRetryCause, evt.ProviderUnavailableHold);

    internal static ProgressEvent RestoreProgressEvent(ProgressEventSnapshot evt) => new(
        new GoalId(evt.GoalId), evt.TaskId is null ? null : new TaskId(evt.TaskId),
        evt.Kind, evt.Message, evt.OccurredAt, evt.RequeueSkipped, evt.OperatorGates,
        evt.OperatorIntentApplied, evt.HumanInputSuperseded, evt.TickOutcome, evt.Failure,
        evt.OperatorIntentCreatedAt, evt.PreTesterEvidence, evt.FindingEvidenceRequest,
        evt.PreReviewMappingSuppression, evt.TaskRetryCause, evt.ProviderUnavailableHold);

    internal static Goal FromSnapshot(GoalSnapshot snapshot)
    {
        if (snapshot.IsMetadataOnly)
        {
            return CreateMetadataOnlyTerminal(new TerminalGoalMetadata(
                new GoalId(snapshot.Id),
                snapshot.Status,
                snapshot.Objective,
                snapshot.ResultCommit,
                snapshot.CreatedAt,
                snapshot.TerminatedAt));
        }

        var initialRecordedAt = snapshot.CreatedAt ?? snapshot.DeferredTimeline?.FirstOccurredAt ??
            snapshot.Timeline.MinBy(item => item.OccurredAt)?.OccurredAt ??
            DateTimeOffset.MinValue;
        var briefVersions = DispatchSnapshotShaping.BriefLookup(snapshot.BriefVersions);
        var goal = new Goal(
            new GoalId(snapshot.Id),
            snapshot.Objective,
            snapshot.Tasks.Select(task => TaskSpec.FromSnapshot(task, briefVersions)).ToList(),
            initialRecordedAt,
            snapshot.SliceBatchParentId is null ? null : new GoalId(snapshot.SliceBatchParentId));
        goal.RestoreBriefVersions(snapshot.BriefVersions);
        if (snapshot.ExplicitDisposition?.Action == GoalExplicitDispositionAction.Park &&
            snapshot.ParkedLifecycleStatus is null or GoalStatus.Parked ||
            snapshot.ExplicitDisposition?.Action != GoalExplicitDispositionAction.Park &&
            snapshot.ParkedLifecycleStatus is not null)
            throw new ArgumentException("Explicit park snapshot has inconsistent retained lifecycle state.", nameof(snapshot));
        goal.ExplicitDisposition = snapshot.ExplicitDisposition;
        goal.ParkedLifecycleStatus = snapshot.ParkedLifecycleStatus;
        goal.SetStatus(snapshot.Status);
        goal.RestoreClarificationRoundCount(snapshot.ClarificationRoundCount);

        goal._tickRowVersion = snapshot.TickRowVersion;
        if (snapshot.CapturedPendingTimeline is { } capturedPending)
            goal._pendingTimeline = capturedPending.ToImmutableList();
        goal._deferredTimeline = snapshot.DeferredTimeline;
        if (snapshot.DeferredTimeline is { } deferred)
        {
            goal._storedTimeline = new(() =>
            {
                var rows = deferred.Read();
                return (rows.Version, rows.Entries.OrderBy(item => item.OccurredAt)
                    .Select(RestoreProgressEvent).ToImmutableList());
            });
        }

        foreach (var evt in snapshot.DeferredTimeline is null
                     ? snapshot.Timeline.OrderBy(item => item.OccurredAt)
                     : snapshot.Timeline.AsEnumerable())
        {
            goal.RestoreTimelineEntry(RestoreProgressEvent(evt));
        }

        foreach (var depId in snapshot.DependsOn ?? [])
        {
            goal.AddDependency(new GoalId(depId));
        }

        if (snapshot.SourceBacklogItemId is not null)
        {
            if (snapshot.SourceBacklogCoverage is { } coverage)
                goal.SetSourceBacklogItemLink(snapshot.SourceBacklogItemId, coverage);
            else
                goal.SetSourceBacklogItemId(snapshot.SourceBacklogItemId);
        }
        else if (snapshot.SourceBacklogCoverage is not null)
        {
            throw new InvalidOperationException("A source backlog coverage declaration requires a source backlog item id.");
        }

        if (snapshot.RefinedSpecVersions is { Count: > 0 } refinedSpecVersions)
        {
            goal.RestoreRefinedSpecVersions(refinedSpecVersions);
        }
        else if (snapshot.RefinedSpec is { } legacyRefinedSpec)
        {
            goal.SetRefinedSpec(FromRefinedSpecSnapshot(legacyRefinedSpec), initialRecordedAt, validate: false);
        }

        goal.RestoreCriterionEvidenceObligations(snapshot.CriterionEvidenceObligations);
        goal.RestoreGateTestObligations(snapshot.GateTestObligations);

        if (snapshot.LatestAcceptanceFailure is { } failure)
        {
            goal.RecordAcceptanceFailure(
                failure.FailedChecks,
                failure.OccurredAt,
                failure.BranchHeadSha,
                failure.MainHeadSha,
                failure.CheckAttributions,
                failure.BaselineAttestation, failure.AttemptId, failure.SoloFailureReceipt);
            if (failure.AttributionPending is { } pending)
                goal._retainedAcceptanceFailure = goal._retainedAcceptanceFailure! with { AttributionPending = pending };
            var acceptanceFailureDeferredForRetry = snapshot.AcceptanceFailureDeferredForRetry ??
                (snapshot.Status == GoalStatus.Active &&
                 goal.Tasks.Any(task =>
                     task.LatestRetryAt is not null &&
                     task.Status is WorkTaskStatus.Pending or WorkTaskStatus.Assigned or WorkTaskStatus.Running));
            if (acceptanceFailureDeferredForRetry)
            {
                goal.DeferAcceptanceFailureForRetry();
            }
        }

        foreach (var correction in snapshot.EffectiveAcceptanceCriteriaCorrections ?? [])
        {
            goal.AddEffectiveAcceptanceCriteriaCorrection(new EffectiveAcceptanceCriteriaCorrection(
                correction.SupersededCriterion,
                correction.Correction,
                correction.Actor,
                correction.RecordedAt,
                correction.SourceTaskId is null ? null : new TaskId(correction.SourceTaskId),
                correction.SourceKind,
                correction.IsWaiver,
                correction.CapturedAcceptanceCriteriaHash,
                correction.Dispositions));
        }

        goal.RestoreAcceptanceRetryCounts(
            snapshot.AutomaticAcceptanceRetryCount,
            snapshot.OperatorAcceptanceRegateCount);
        goal.RestoreAcceptanceIdentityStale(
            snapshot.ConsecutiveAcceptanceIdentityStaleCount,
            snapshot.LastAcceptanceIdentityStaleAttemptId);
        goal.SetPriority(GoalPriorities.ParseOrDefault(snapshot.Priority));
        goal.PriorityScheduling = snapshot.PriorityScheduling;
        goal.SetIsolation(GoalIsolations.ParseOrDefault(snapshot.Isolation));
        goal.RestoreHold(snapshot.CurrentHold);
        goal.DeliveredForReview = snapshot.DeliveredForReview;
        goal.Repositories = snapshot.Repositories;
        goal.LandingBlocker = IsTerminalMetadataStatus(snapshot.Status) ? null : snapshot.LandingBlocker;

        return goal;
    }

    public TaskSpec FindTask(TaskId taskId)
    {
        return _tasks.FirstOrDefault(task => task.Id == taskId)
            ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");
    }

    private static string RequireText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be empty.", parameterName);
        }

        return value.Trim();
    }

    private void RestoreRefinedSpecVersions(IReadOnlyList<RefinedSpecVersionSnapshot> snapshots)
    {
        var versions = snapshots
            .OrderBy(snapshot => snapshot.Version)
            .Select(snapshot => new RefinedSpecVersion(
                snapshot.Version,
                FromRefinedSpecSnapshot(snapshot.Spec),
                snapshot.RecordedAt,
                snapshot.BriefVersion,
                snapshot.SupersededByVersion))
            .ToArray();
        if (versions.Select(version => version.Version).SequenceEqual(Enumerable.Range(1, versions.Length)) is false ||
            versions.Count(version => version.IsAuthoritative) != 1 ||
            versions[^1].IsAuthoritative is false ||
            versions.Take(versions.Length - 1).Any(version => version.SupersededByVersion != version.Version + 1))
        {
            throw new InvalidOperationException($"Goal '{Id.Value}' has an invalid refined-spec version chain.");
        }

        _refinedSpecVersions.Clear();
        _refinedSpecVersions.AddRange(versions);
    }

    private static RefinedSpecSnapshot ToRefinedSpecSnapshot(RefinedSpec spec) =>
        new(
            spec.BehavioralContract,
            spec.AcceptanceCriteria.ToList(),
            spec.VerificationClass.ToString(),
            spec.Decisions.Select(decision => new RefinedSpecDecisionSnapshot(
                decision.Question,
                decision.Choice,
                decision.Rationale)).ToList(),
            spec.OpenQuestions.Select(question => new RefinedSpecOpenQuestionSnapshot(
                question.Id,
                question.Question,
                question.ForkKind,
                question.Status,
                question.Answer,
                question.TopicKey,
                question.NormalizedQuestionKey,
                question.Criterion,
                question.BlastRadius)).ToList(),
            spec.OperatorOwnedAcceptanceCriteria.ToList(),
            spec.ClarificationAnswerHistory.ToList(),
            spec.AcceptanceGateOwnedAcceptanceCriteria.ToList(),
            spec.CriterionEvidenceDeclarations.ToList());

    private static RefinedSpec FromRefinedSpecSnapshot(RefinedSpecSnapshot snapshot) =>
        new(
            snapshot.BehavioralContract,
            snapshot.AcceptanceCriteria,
            Enum.TryParse<VerificationClass>(snapshot.VerificationClass, out var verificationClass)
                ? verificationClass
                : VerificationClass.TestVerifiable,
            snapshot.Decisions.Select(decision => new RefinedSpecDecision(
                decision.Question,
                decision.Choice,
                decision.Rationale)).ToList(),
            snapshot.OpenQuestions.Select(question => new RefinedSpecOpenQuestion(
                question.Id,
                question.Question,
                question.ForkKind,
                question.Status,
                question.Answer,
                question.TopicKey,
                question.NormalizedQuestionKey,
                question.Criterion,
                question.BlastRadius)).ToList())
        {
            OperatorOwnedAcceptanceCriteria = snapshot.OperatorOwnedAcceptanceCriteria ?? [],
            CriterionEvidenceDeclarations = snapshot.CriterionEvidenceDeclarations ?? [],
            AcceptanceGateOwnedAcceptanceCriteria = snapshot.AcceptanceGateOwnedAcceptanceCriteria ?? [],
            ClarificationAnswerHistory = snapshot.ClarificationAnswerHistory ?? []
        };

    private static string NormalizeSingleLine(string value, string parameterName) =>
        string.Join(' ', RequireText(value, parameterName)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void RestoreBriefVersions(IReadOnlyList<GoalBriefVersion>? versions)
    {
        if (versions is not { Count: > 0 })
        {
            return;
        }

        var ordered = versions.OrderBy(version => version.Version).ToArray();
        if (ordered.Length == 1 &&
            !string.Equals(ordered[0].Text, Objective, StringComparison.Ordinal))
        {
            // A single-version snapshot may have been written by a legacy scalar-only
            // mutation path. Preserve that update while keeping revised chains strict.
            ordered[0] = ordered[0] with { Text = Objective };
        }
        else if (ordered.Length > 1 &&
                 !string.Equals(ordered[^1].Text, Objective, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Goal '{Id.Value}' has divergent objective and brief-version state.");
        }

        if (ordered.Select(version => version.Version).Where((version, index) => version != index + 1).Any() ||
            ordered.Count(version => version.IsAuthoritative) != 1 ||
            !ordered[^1].IsAuthoritative)
        {
            throw new InvalidOperationException($"Goal '{Id.Value}' has an invalid brief-version chain.");
        }

        for (var index = 0; index < ordered.Length - 1; index++)
        {
            if (ordered[index].SupersededByVersion != ordered[index + 1].Version)
            {
                throw new InvalidOperationException($"Goal '{Id.Value}' has a broken brief-version successor link.");
            }
        }

        _briefVersions.Clear();
        _briefVersions.AddRange(ordered);
    }

    private static string NormalizeLineEndings(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string? NormalizeSha(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string BuildMetadataTitle(string value)
    {
        var title = value
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(title))
        {
            title = value.Trim();
        }

        return title.Length <= 240 ? title : title[..240];
    }

    private static bool IsTerminalMetadataStatus(GoalStatus status) =>
        status is GoalStatus.Completed or GoalStatus.Failed or GoalStatus.Cancelled or GoalStatus.Superseded;
}

public enum AcceptanceFailureOrigin
{
    Inherited,
    Introduced,
    Unattributed
}

public enum AcceptanceFailureCause
{
    NotClassified,
    EnvironmentalApparatus,
    FixturePublication
}

public sealed record AcceptanceCheckAttribution(
    string CheckName,
    AcceptanceFailureOrigin Origin,
    string Evidence,
    AcceptanceFailureCause Cause = AcceptanceFailureCause.NotClassified);

public sealed record AcceptanceFailureSummary(
    DateTimeOffset OccurredAt,
    IReadOnlyList<string> FailedChecks,
    string? BranchHeadSha = null,
    string? MainHeadSha = null,
    IReadOnlyList<AcceptanceCheckAttribution>? CheckAttributions = null,
    string? BaselineAttestation = null,
    AcceptanceAttributionPending? AttributionPending = null,
    string? AttemptId = null,
    SoloAcceptanceFailureReceipt? SoloFailureReceipt = null)
{
    public bool IsEnvironmentalApparatus =>
        FailedChecks.Count > 0 &&
        CheckAttributions is { Count: > 0 } attributions &&
        FailedChecks.All(check => attributions.Any(attribution =>
            attribution.CheckName.Equals(check, StringComparison.Ordinal) &&
            attribution.Cause == AcceptanceFailureCause.EnvironmentalApparatus));
}
