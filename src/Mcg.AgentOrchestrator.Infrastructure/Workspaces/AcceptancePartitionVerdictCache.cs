using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mcg.AgentOrchestrator.Core;
using AcceptanceManifestCheck = Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier.AcceptanceManifestCheck;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed record PartitionVerdictJournalSnapshot(
    IReadOnlyList<PartitionVerdictRecord> Records,
    IReadOnlyList<PartitionVerdictJournalSummary> Summaries,
    bool IsComplete = true);

internal sealed record PartitionVerdictJournalSummary(
    string PairKey,
    int ReuseAttemptCount,
    bool ForcedFullRerun,
    DateTimeOffset RecordedAt);

internal sealed record PartitionVerdictJournalEntry(
    string IdempotencyKey,
    GoalId GoalId,
    string Operation,
    string Status,
    DateTimeOffset At,
    string? Detail = null,
    string? BranchHeadSha = null,
    string? MainHeadSha = null,
    string? AcceptanceOutcome = null,
    string? PartitionVerdictCacheKey = null,
    string? PartitionPairKey = null,
    string? PartitionId = null,
    string? PartitionFilterHash = null,
    string? PartitionVerdict = null,
    string? PartitionAttemptId = null,
    IReadOnlyList<string>? PartitionTestResultPaths = null,
    int? PartitionReuseAttemptCount = null,
    bool? PartitionForcedFullRerun = null,
    PartitionWithinAttemptRetryReceipt? PartitionRetryReceipt = null,
    AcceptanceSharedApparatusInvalidation? SharedApparatusInvalidation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PartitionClosureHash = null);

internal sealed record PartitionWithinAttemptRetryReceipt(
    string PartitionId,
    string FailedPredicate,
    string OriginalInvocationId,
    string RetryInvocationId,
    int? ExitCode,
    int? DiscoveredTestCount,
    int? ExecutedTestCount,
    string TrxOutcome,
    string? PolicySignal,
    string DiagnosticPath,
    string DiagnosticSha256,
    int? NotExecutedTestCount = null,
    bool? FlakeConfirmed = null);

internal sealed record PartitionVerdictRecord(
    string GoalId,
    string AttemptId,
    string CandidateTreeSha,
    string MainSha,
    string PartitionFilterHash,
    string PartitionId,
    string CacheKey,
    bool Passed,
    string Verdict,
    IReadOnlyList<string> TestResultPaths,
    DateTimeOffset RecordedAt,
    string? ClosureHash = null,
    string? VerdictSource = null,
    bool ProbeRan = false,
    bool? ProbeConfirmedFlake = null,
    bool IdenticalTree = false);

internal sealed record PartitionVerdictReuseReceipt(
    string PartitionId,
    string SourceAttemptId,
    string CacheKey,
    string ReuseRule = "pair",
    string? ClosureHash = null,
    IReadOnlyList<string>? SourceEvidencePointers = null);

internal sealed record PartitionVerdictExecutionReceipt(
    string PartitionId,
    string Verdict);

internal sealed record AcceptancePartitionVerdictCacheOptions(
    GoalId? GoalId,
    string WorktreePath,
    IReadOnlyList<AcceptanceManifestCheck> EffectiveChecks,
    int FullRerunEveryN,
    bool WithinAttemptRerunEnabled,
    Func<string, string?> ResolveCandidateTreeSha,
    Func<string, string?> ResolveMainSha,
    Func<string, string?> ResolveVerifyingCommitSha,
    Func<string> ResolveAttemptId,
    Func<string> ResolveManifestIdentity,
    Func<bool> EnforceStructuralCoverage,
    Func<IReadOnlyList<TempRootApparatusLossReceiptV1>>? ResolveApparatusLossReceipts = null,
    Func<AcceptanceManifestCheck, string?>? ResolveClosureHash = null,
    Func<string, string, string, IReadOnlyList<string>>? ResolveChangedFiles = null,
    Func<string, string, string, IReadOnlyList<string>>? ResolveLaneCarryChangedFiles = null,
    IReadOnlyList<AcceptanceManifestCheck>? IdenticalTreeChecks = null,
    Func<DisjointLandingFactsRequest, DisjointLandingFacts?>? ResolveDisjointLandingFacts = null,
    IReadOnlyList<string>? MemberGoalIds = null,
    Action<string>? EmitDiagnostic = null,
    Func<IReadOnlyList<PreReviewEvidenceReceipt>?>? ResolvePreReviewEvidenceReceipts = null,
    bool ForceFullRerun = false);

internal sealed partial class AcceptancePartitionVerdictCache
{
    private const string PartitionVerdictJournalOperation = "acceptance:partition-verdict";
    private const string PartitionVerdictCacheJournalOperation = "acceptance:partition-verdict-cache";
    private const string SharedApparatusInvalidatedJournalOperation = "acceptance:shared-apparatus-invalidated";
    private static readonly JsonSerializerOptions PartitionVerdictJournalJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };
    private static readonly object PartitionVerdictJournalGate = new();

    private readonly object _gate = new();
    private readonly PartitionVerdictJournalSnapshot _journal;
    private readonly bool _withinAttemptRerunEnabled;
    private readonly Func<bool> _enforceStructuralCoverage;
    private readonly List<PartitionVerdictReuseReceipt> _reused = [];
    private readonly List<DisjointLandingDecision> _disjointLandingDecisions = [];
    private readonly List<PartitionVerdictExecutionReceipt> _executed = [];
    private readonly List<PartitionWithinAttemptRetryReceipt> _retries = [];
    private readonly List<PartitionVerdictRecord> _freshRecords = [];
    private readonly List<(string PartitionId, AcceptanceCheckResult Result)> _failedPartitions = [];
    private readonly Func<IReadOnlyList<TempRootApparatusLossReceiptV1>> _resolveApparatusLossReceipts;
    private readonly Func<AcceptanceManifestCheck, string?> _resolveClosureHash;
    private readonly AcceptanceClosureVerdictIndex _closureIndex;
    private readonly AcceptanceWholeProjectClosureReuse _wholeProjectClosureReuse;
    private readonly HashSet<string> _identicalTreeCheckIdentities;
    private readonly ConcurrentDictionary<string, Lazy<string?>> _closureHashes = new(StringComparer.OrdinalIgnoreCase);
    private AcceptanceSharedApparatusInvalidation? _sharedApparatusInvalidation;
    private AcceptanceTestReuseShadow? TestReuseShadow { get; init; }
    private AcceptanceLaneCarryShadow? LaneCarryShadow { get; init; }
    private AcceptanceDisjointLandingLaneReuse.Session DisjointLandingReuse { get; init; } = null!;
    private AcceptanceLaneFlakeLedger LaneFlakeLedger { get; init; } = null!;
    private string WorktreePath { get; init; } = null!;
    private IReadOnlyList<string>? MemberGoalIds { get; init; }
    private Func<IReadOnlyList<PreReviewEvidenceReceipt>?>? ResolvePreReviewEvidenceReceipts { get; init; }
    private Func<string, string, string, IReadOnlyList<string>> ResolveChangedFiles { get; init; } = null!;
    private Action<string> EmitDiagnostic { get; init; } = Console.WriteLine;
    private bool _shadowsPending;
    internal bool HasPendingShadows => (TestReuseShadow is not null || LaneCarryShadow is not null) && _shadowsPending;

    private AcceptancePartitionVerdictCache(
        string goalId,
        string candidateTreeSha,
        string mainSha,
        string manifestIdentity,
        string verifyingCommitSha,
        string attemptId,
        string pairKey,
        string journalPath,
        PartitionVerdictJournalSnapshot journal,
        int partitionCount,
        int priorReuseAttemptCount,
        bool forceFullRerun,
        bool withinAttemptRerunEnabled,
        Func<bool> enforceStructuralCoverage,
        Func<IReadOnlyList<TempRootApparatusLossReceiptV1>> resolveApparatusLossReceipts,
        Func<AcceptanceManifestCheck, string?> resolveClosureHash,
        AcceptanceClosureVerdictIndex closureIndex,
        HashSet<string> identicalTreeCheckIdentities)
    {
        GoalId = goalId;
        CandidateTreeSha = candidateTreeSha;
        MainSha = mainSha;
        ManifestIdentity = manifestIdentity;
        VerifyingCommitSha = verifyingCommitSha;
        AttemptId = attemptId;
        PairKey = pairKey;
        JournalPath = journalPath;
        _journal = journal;
        PartitionCount = partitionCount;
        PriorReuseAttemptCount = priorReuseAttemptCount;
        ForceFullRerun = forceFullRerun;
        _withinAttemptRerunEnabled = withinAttemptRerunEnabled;
        _enforceStructuralCoverage = enforceStructuralCoverage;
        _resolveApparatusLossReceipts = resolveApparatusLossReceipts;
        _resolveClosureHash = resolveClosureHash;
        _closureIndex = closureIndex;
        _wholeProjectClosureReuse = new AcceptanceWholeProjectClosureReuse(closureIndex);
        _identicalTreeCheckIdentities = identicalTreeCheckIdentities;
    }

    internal string GoalId { get; }
    internal string CandidateTreeSha { get; }
    internal string MainSha { get; }
    internal string ManifestIdentity { get; }
    internal string VerifyingCommitSha { get; }
    internal string AttemptId { get; }
    internal string PairKey { get; }
    internal string JournalPath { get; }
    internal int PartitionCount { get; }
    internal int PriorReuseAttemptCount { get; }
    internal bool ForceFullRerun { get; }
    internal IReadOnlyList<DisjointLandingDecision> DisjointLandingDecisions
    {
        get { lock (_gate) return _disjointLandingDecisions.ToArray(); }
    }
    internal AcceptanceSharedApparatusInvalidation? SharedApparatusInvalidation
    {
        get { lock (_gate) return _sharedApparatusInvalidation; }
    }

    internal static AcceptancePartitionVerdictCache? Create(AcceptancePartitionVerdictCacheOptions options) =>
        Create(options, out _);

    internal static AcceptancePartitionVerdictCache? Create(
        AcceptancePartitionVerdictCacheOptions options, out string? unavailableReason)
    {
        unavailableReason = null;
        string goalId;
        if (options.GoalId is not null)
        {
            goalId = options.GoalId.Value;
        }
        else if (options.MemberGoalIds is { Count: > 0 } members && !members.Any(string.IsNullOrWhiteSpace))
        {
            goalId = members.Order(StringComparer.Ordinal).First();
            (options.EmitDiagnostic ?? Console.WriteLine)(
                $"PARTITION_VERDICT_CACHE identity=lead-member goal={goalId} members={members.Count}");
        }
        else
        {
            unavailableReason = "goal-id-unknown";
            return null;
        }

        var partitionCount = options.EffectiveChecks.Count(check =>
            GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _));
        var identicalTreeChecks = (options.IdenticalTreeChecks ?? [])
            .Where(check => AcceptanceIdenticalTreeReuseRule.TryGetCheckIdentity(check, out _)).ToArray();
        var identicalTreeIdentities = identicalTreeChecks.Select(check =>
        {
            AcceptanceIdenticalTreeReuseRule.TryGetCheckIdentity(check, out var identity);
            return identity;
        }).ToHashSet(StringComparer.Ordinal);
        if (partitionCount == 0 && identicalTreeChecks.Length == 0)
        {
            unavailableReason = "no-cacheable-checks";
            return null;
        }

        var candidateTreeSha = options.ResolveCandidateTreeSha(options.WorktreePath);
        var mainSha = options.ResolveMainSha(options.WorktreePath);
        var verifyingCommitSha = options.ResolveVerifyingCommitSha(options.WorktreePath);
        if (string.IsNullOrWhiteSpace(candidateTreeSha))
        {
            unavailableReason = "candidate-tree-unresolved";
            return null;
        }
        if (string.IsNullOrWhiteSpace(mainSha) || string.IsNullOrWhiteSpace(verifyingCommitSha))
        {
            unavailableReason = "revision-unresolved";
            return null;
        }

        var manifestIdentity = options.ResolveManifestIdentity();
        var journalPath = PartitionVerdictJournalPath(options.WorktreePath, goalId);
        var journal = ReadPartitionVerdictJournal(journalPath);
        var pairKey = BuildPairKey(goalId, candidateTreeSha, mainSha, manifestIdentity);
        var priorReuseAttemptCount = LatestPartitionReuseAttemptCount(journal, pairKey);
        var reusableGreenExists = options.EffectiveChecks.Any(check =>
            TryBuildCacheKey(
                goalId,
                candidateTreeSha,
                mainSha,
                manifestIdentity,
                check,
                out _,
                out _,
                out var cacheKey) &&
            LatestGreenVerdict(journal, goalId, cacheKey) is not null);
        reusableGreenExists |= identicalTreeChecks.Any(check =>
            LatestGreenVerdict(journal, goalId,
                BuildIdenticalTreeKey(goalId, candidateTreeSha, mainSha, manifestIdentity, check)) is not null);
        var forceFullRerun = options.ForceFullRerun ||
            (reusableGreenExists && priorReuseAttemptCount + 1 >= options.FullRerunEveryN);
        var attemptId = options.ResolveAttemptId();

        return new AcceptancePartitionVerdictCache(
            goalId,
            GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha),
            GoalAcceptanceVerifier.NormalizeShaToken(mainSha),
            manifestIdentity,
            GoalAcceptanceVerifier.NormalizeShaToken(verifyingCommitSha),
            attemptId,
            pairKey,
            journalPath,
            journal,
            partitionCount + identicalTreeChecks.Length,
            priorReuseAttemptCount,
            forceFullRerun,
            options.WithinAttemptRerunEnabled,
            options.EnforceStructuralCoverage,
            options.ResolveApparatusLossReceipts ?? (() => []),
            options.ResolveClosureHash ?? (check => AcceptanceLaneClosureHasher.TryCompute(options.WorktreePath, check)),
            new AcceptanceClosureVerdictIndex(options.WorktreePath),
            identicalTreeIdentities)
        {
            LaneFlakeLedger = new AcceptanceLaneFlakeLedger(options.WorktreePath),
            WorktreePath = options.WorktreePath,
            MemberGoalIds = options.MemberGoalIds?.ToArray(),
            ResolvePreReviewEvidenceReceipts = options.ResolvePreReviewEvidenceReceipts,
            ResolveChangedFiles = options.ResolveChangedFiles ?? AcceptanceTestReuseShadow.ResolveChangedFilesFromGit,
            EmitDiagnostic = options.EmitDiagnostic ?? Console.WriteLine,
            DisjointLandingReuse = new AcceptanceDisjointLandingLaneReuse.Session(
                options.WorktreePath, goalId, attemptId,
                GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha),
                GoalAcceptanceVerifier.NormalizeShaToken(mainSha), journal.Records, options.ResolveDisjointLandingFacts),
            LaneCarryShadow = partitionCount == 0 ? null : new AcceptanceLaneCarryShadow(options.WorktreePath, goalId, attemptId,
                GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha), options.ResolveLaneCarryChangedFiles),
            TestReuseShadow = partitionCount == 0 ? null : new AcceptanceTestReuseShadow(
                options.WorktreePath, goalId, attemptId,
                GoalAcceptanceVerifier.NormalizeShaToken(mainSha),
                GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha),
                GoalAcceptanceVerifier.NormalizeShaToken(verifyingCommitSha),
                options.ResolveChangedFiles ?? AcceptanceTestReuseShadow.ResolveChangedFilesFromGit)
        };
    }

    internal AcceptanceCheckResult? TryReuse(AcceptanceManifestCheck check)
    {
        if (TryBuildIdenticalTreeKey(check, out var identicalTreeId, out var identity, out var identicalTreeKey))
            return TryReuseIdenticalTree(check, identicalTreeId, identity, identicalTreeKey);
        if (!TryBuildCacheKey(check, out var partitionId, out var filterHash, out var cacheKey))
        {
            RecordMiss(check.Name, PartitionVerdictMissReasons.CacheKeyUnavailable,
                reasonCode: AcceptanceIdenticalTreeReuseRule.UncacheableReasonCode(check.Name));
            return null;
        }
        if (ForceFullRerun)
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.ForcedFullRerun);
            return null;
        }

        var cached = LatestVerdict(_journal, GoalId, cacheKey);
        if (!CanConsiderReuse(_journal, cached, partitionId))
            return null;
        var reuseRule = "pair";
        string? closureHash = null;
        if (cached is null)
        {
            closureHash = ResolveClosureHash(check);
            if (string.IsNullOrWhiteSpace(closureHash))
            {
                if (TryReuseDisjointLanding(check, partitionId, filterHash, cacheKey, closureHash) is { } reused)
                    return reused;
                if (TryReusePreReviewEvidence(check, partitionId, cacheKey, closureHash) is { } preReview)
                    return preReview;
                RecordMiss(partitionId, PartitionVerdictMissReasons.ClosureHashUnavailable);
                return null;
            }
            if (_closureIndex.FindLatest(ManifestIdentity, filterHash, closureHash) is not { } contentVerdict)
            {
                if (TryReuseDisjointLanding(check, partitionId, filterHash, cacheKey, closureHash) is { } reused)
                    return reused;
                if (TryReusePreReviewEvidence(check, partitionId, cacheKey, closureHash) is { } preReview)
                    return preReview;
                RecordMiss(partitionId, PartitionVerdictMissReasons.NoGreenVerdictForClosure, closureHash,
                    ClosureMissReasonCode(_closureIndex.FindLatestForFilter(filterHash), closureHash));
                return null;
            }
            if (!HasAuthoritativeClosureSource(contentVerdict, partitionId))
                return null;
            cached = new PartitionVerdictRecord(
                GoalId, contentVerdict.SourceAttemptId, CandidateTreeSha, MainSha, filterHash,
                partitionId, cacheKey, true, "GREEN", contentVerdict.TestResultPaths,
                contentVerdict.RecordedAt, closureHash);
            reuseRule = "closure";
        }
        if (!HasReusableStructuralCoverageEvidence(cached))
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.MissingStructuralCoverageEvidence, closureHash);
            return null;
        }

        RecordReuse(new PartitionVerdictReuseReceipt(partitionId, cached.AttemptId, cacheKey, reuseRule, closureHash));
        return new AcceptanceCheckResult(
            check.Name,
            true,
            0,
            null,
            ResultSummary:
                $"partition-verdict-cache reused source_attempt_id={cached.AttemptId} cache_key={cacheKey} " +
                $"reuse_rule={reuseRule} closure_hash={closureHash ?? "not-applicable"}",
            TestResultPaths: cached.TestResultPaths,
            TestResultAttemptId: cached.AttemptId,
            TestResultIsExplicitCrossAttemptReuse: true);
    }

    private AcceptanceCheckResult? TryReusePreReviewEvidence(
        AcceptanceManifestCheck check, string partitionId, string cacheKey, string? closureHash)
    {
        IReadOnlyList<PreReviewEvidenceReceipt>? receipts;
        try
        {
            receipts = ResolvePreReviewEvidenceReceipts?.Invoke();
        }
        catch (Exception)
        {
            return null;
        }

        if (receipts is not { Count: > 0 } ||
            AcceptancePreReviewEvidenceCoverage.Match(check, GoalId, CandidateTreeSha, ManifestIdentity, receipts) is not { } match)
            return null;
        if (!HasReusableStructuralCoverageEvidence(match.TestResultPaths))
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.MissingStructuralCoverageEvidence, closureHash);
            return null;
        }

        const string rule = "pre-review-evidence";
        var sourceAttempts = string.Join(",", match.AttemptIds);
        RecordReuse(new PartitionVerdictReuseReceipt(partitionId, sourceAttempts, cacheKey, rule,
            SourceEvidencePointers: match.EvidencePointers));
        return new AcceptanceCheckResult(check.Name, true, 0, null,
            ResultSummary: $"partition-verdict-cache reused source_attempt_id={sourceAttempts} cache_key={cacheKey} " +
                $"reuse_rule={rule} closure_hash=not-applicable evidence_pointers={string.Join(",", match.EvidencePointers)}",
            TestResultPaths: match.TestResultPaths, TestResultAttemptId: sourceAttempts,
            TestResultIsExplicitCrossAttemptReuse: true);
    }

    private AcceptanceCheckResult? TryReuseDisjointLanding(
        AcceptanceManifestCheck check, string partitionId, string filterHash, string cacheKey, string? closureHash)
    {
        GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out var filter);
        var (decision, cached) = DisjointLandingReuse.Decide(partitionId, filterHash, filter,
            record => TryBuildCacheKey(GoalId, record.CandidateTreeSha, record.MainSha, ManifestIdentity,
                check, out _, out _, out var rebuilt) && string.Equals(rebuilt, record.CacheKey, StringComparison.Ordinal),
            HasReusableStructuralCoverageEvidence);
        lock (_gate) _disjointLandingDecisions.Add(decision);
        Console.WriteLine($"DISJOINT_LANDING_REUSE lane={decision.LaneId} decision={decision.Decision} " +
            $"reason={decision.ReasonCode} source_attempt_id={decision.SourceAttemptId}");
        Console.Out.Flush();
        if (cached is null) return null;
        RecordReuse(new PartitionVerdictReuseReceipt(partitionId, cached.AttemptId, cacheKey, "disjoint-landing", closureHash));
        return new AcceptanceCheckResult(check.Name, true, 0, null,
            ResultSummary: $"partition-verdict-cache reused source_attempt_id={cached.AttemptId} cache_key={cacheKey} " +
                $"reuse_rule=disjoint-landing closure_hash={closureHash ?? "not-applicable"}",
            TestResultPaths: cached.TestResultPaths, TestResultAttemptId: cached.AttemptId,
            TestResultIsExplicitCrossAttemptReuse: true);
    }

    internal bool ShouldRerunWithinAttempt(
        AcceptanceManifestCheck check,
        AcceptanceShardCompletionDecision? decision) =>
        _withinAttemptRerunEnabled &&
        SharedApparatusInvalidation is null &&
        decision is { Passed: false, FailedPredicate: { Length: > 0 } } &&
        IsRetryableWithinAttempt(decision.FailedPredicate) &&
        GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out _, out _);

    internal AcceptanceCheckResult ObserveSharedApparatusEvidence(
        AcceptanceManifestCheck check,
        AcceptanceCheckResult result)
    {
        if (result.Passed ||
            !TryBuildCacheKey(check, out var partitionId, out _, out _))
        {
            return result;
        }

        // The preflight probe proves apparatus loss without launching a child to retry.
        if (result.CompletionDecision?.FailedPredicate == AcceptanceShardCompletionPredicates.IncompleteVstestOutput)
        {
            lock (_gate)
            {
                _sharedApparatusInvalidation ??= new AcceptanceSharedApparatusInvalidation(
                    new TempRootApparatusLossReceiptV1(
                        1,
                        AttemptId,
                        $"apparatus-predicate:{AcceptanceShardCompletionPredicates.IncompleteVstestOutput}",
                        string.Empty,
                        [],
                        DateTimeOffset.UtcNow),
                    []);
                return DecorateSharedApparatusFailure(
                    result with { FailureClassification = AcceptanceFailureClassifications.SharedGateApparatusInvalidated },
                    _sharedApparatusInvalidation,
                    partitionId);
            }
        }

        if (result.ChildProcessId is not > 0 ||
            result.ChildProcessStartedAt is null)
        {
            return result;
        }

        lock (_gate)
        {
            _failedPartitions.RemoveAll(failure =>
                failure.PartitionId.Equals(partitionId, StringComparison.OrdinalIgnoreCase) &&
                failure.Result.ChildProcessId == result.ChildProcessId &&
                failure.Result.ChildProcessStartedAt == result.ChildProcessStartedAt);
            _failedPartitions.Add((partitionId, result));
            var observed = AcceptanceSharedApparatusInvalidationClassifier.Classify(
                AttemptId,
                _failedPartitions,
                ReadApparatusLossReceipts());
            if (_sharedApparatusInvalidation is null)
            {
                _sharedApparatusInvalidation = observed;
            }
            else if (observed is not null)
            {
                _sharedApparatusInvalidation = _sharedApparatusInvalidation with
                {
                    AffectedOwners = _sharedApparatusInvalidation.AffectedOwners
                        .Concat(observed.AffectedOwners)
                        .DistinctBy(owner => owner.PartitionId, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                };
            }

            return DecorateSharedApparatusFailure(result, _sharedApparatusInvalidation, partitionId);
        }
    }

    internal IReadOnlyList<AcceptanceCheckResult> ApplySharedApparatusInvalidation(
        IReadOnlyList<AcceptanceCheckResult> results)
    {
        lock (_gate)
        {
            if (_sharedApparatusInvalidation is null)
            {
                return results;
            }

            var collapsed = new List<AcceptanceCheckResult>(results.Count);
            var incidentEmitted = false;
            foreach (var result in results)
            {
                if (result.Passed)
                {
                    collapsed.Add(result);
                    continue;
                }

                var partitionId = _failedPartitions
                    .FirstOrDefault(failure => failure.Result.Name.Equals(result.Name, StringComparison.Ordinal))
                    .PartitionId;
                if (!IsAffectedBySharedApparatusLoss(result, _sharedApparatusInvalidation, partitionId))
                {
                    collapsed.Add(result);
                    continue;
                }

                if (!incidentEmitted)
                {
                    collapsed.Add(DecorateSharedApparatusFailure(result, _sharedApparatusInvalidation, partitionId));
                    incidentEmitted = true;
                }
            }

            return collapsed;
        }
    }

    private IReadOnlyList<TempRootApparatusLossReceiptV1> ReadApparatusLossReceipts()
    {
        try { return _resolveApparatusLossReceipts() ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static AcceptanceCheckResult DecorateSharedApparatusFailure(
        AcceptanceCheckResult result,
        AcceptanceSharedApparatusInvalidation? invalidation,
        string? partitionId = null)
    {
        if (!IsAffectedBySharedApparatusLoss(result, invalidation, partitionId))
        {
            return result;
        }

        var correlatedInvalidation = invalidation!;
        var evidence =
            $"receipt_id={correlatedInvalidation.FirstReceipt.ReceiptId} gate_invocation_id={correlatedInvalidation.FirstReceipt.GateInvocationId} " +
            $"affected_owners={JsonSerializer.Serialize(correlatedInvalidation.AffectedOwners, PartitionVerdictJournalJsonOptions)}";
        return result with
        {
            FailureClassification = AcceptanceFailureClassifications.SharedGateApparatusInvalidated,
            FailureCauseEvidence = new AcceptanceFailureCauseEvidence(
                AcceptanceFailureCause.EnvironmentalApparatus,
                evidence,
                result.Name,
                AcceptanceFailureClassifications.SharedGateApparatusInvalidated)
        };
    }

    private static bool IsAffectedBySharedApparatusLoss(
        AcceptanceCheckResult result,
        AcceptanceSharedApparatusInvalidation? invalidation,
        string? partitionId = null) =>
        invalidation is not null &&
        (result.FailureClassification == AcceptanceFailureClassifications.SharedGateApparatusInvalidated ||
         !string.IsNullOrWhiteSpace(partitionId) && invalidation.AffectedOwners.Any(owner =>
             owner.PartitionId.Equals(partitionId, StringComparison.OrdinalIgnoreCase)) ||
         result.ChildProcessId is { } processId &&
         result.ChildProcessStartedAt is { } processStartedAt &&
         invalidation.AffectedOwners.Any(owner =>
             owner.OwnerProcessId == processId &&
             owner.OwnerStartedAt == processStartedAt));
    private static bool IsRetryableWithinAttempt(string failedPredicate) =>
        failedPredicate is AcceptanceShardCompletionPredicates.TimedOut or
            AcceptanceShardCompletionPredicates.NonzeroExit or
            AcceptanceShardCompletionPredicates.MissingTrx or
            AcceptanceShardCompletionPredicates.MalformedTrx or
            AcceptanceShardCompletionPredicates.ZeroTests or
            AcceptanceShardCompletionPredicates.IncompleteExecution ||
        AcceptanceFailureClassifications.IsEnvironmentalApparatus(failedPredicate);

    internal bool ShouldRerunWithinAttempt(AcceptanceManifestCheck check, bool passed) =>
        ShouldRerunWithinAttempt(
            check,
            new AcceptanceShardCompletionDecision(
                passed,
                passed ? null : AcceptanceShardCompletionPredicates.NonzeroExit,
                false,
                passed ? 0 : 1,
                null,
                null,
                "test-compatibility"));

    internal void RecordWithinAttemptRetry(
        AcceptanceManifestCheck check,
        AcceptanceCheckResult original,
        string originalInvocationId,
        string retryInvocationId,
        AcceptanceRetainedDiagnostic diagnostic)
    {
        if (!TryBuildCacheKey(check, out var partitionId, out var filterHash, out var cacheKey) ||
            original.CompletionDecision is not { Passed: false, FailedPredicate: { Length: > 0 } } decision)
        {
            throw new InvalidOperationException(
                $"Within-attempt retry for '{check.Name}' lacks a typed failed shard-completion decision.");
        }

        var retryReceipt = new PartitionWithinAttemptRetryReceipt(
            partitionId,
            decision.FailedPredicate,
            originalInvocationId,
            retryInvocationId,
            original.ExitCode,
            decision.DiscoveredTestCount,
            decision.ExecutedTestCount,
            decision.TrxOutcome,
            decision.PolicySignal,
            diagnostic.Path,
            diagnostic.Sha256,
            decision.NotExecutedTestCount);
        lock (_gate)
        {
            _retries.Add(retryReceipt);
        }
        var detail =
            $"partition_id={partitionId} predicate={decision.FailedPredicate} " +
            $"original_invocation_id={originalInvocationId} retry_invocation_id={retryInvocationId} " +
            $"exit_code={original.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} " +
            $"discovered={decision.DiscoveredTestCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} " +
            $"executed={decision.ExecutedTestCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} " +
            $"not_executed={decision.NotExecutedTestCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} " +
            $"trx_outcome={decision.TrxOutcome} diagnostic_path={diagnostic.Path} diagnostic_sha256={diagnostic.Sha256}";
        AppendPartitionVerdictJournalEntries(
            JournalPath,
            [new PartitionVerdictJournalEntry(
                $"{AttemptId}:retry:{partitionId}:{retryInvocationId}",
                new GoalId(GoalId),
                "acceptance:partition-within-attempt-retry",
                "completed",
                DateTimeOffset.UtcNow,
                Detail: detail,
                BranchHeadSha: CandidateTreeSha,
                MainHeadSha: MainSha,
                PartitionVerdictCacheKey: cacheKey,
                PartitionPairKey: PairKey,
                PartitionId: partitionId,
                PartitionFilterHash: filterHash,
                PartitionAttemptId: AttemptId,
                PartitionRetryReceipt: retryReceipt)]);
        Console.WriteLine($"PARTITION_VERDICT_RETRY {detail}");
        Console.Out.Flush();
    }

    internal async Task<AcceptanceCheckResult> SelectPartitionVerdictAsync(
        AcceptanceManifestCheck check, AcceptanceCheckResult firstRun, AcceptanceCheckResult probe,
        Func<AcceptanceManifestCheck, Task<AcceptanceCheckResult>> confirm,
        CancellationToken cancellationToken = default)
    {
        if (!AcceptanceProbeRerunCredit.IsEligiblePredicate(firstRun.CompletionDecision?.FailedPredicate))
            return SelectPartitionVerdict(check, firstRun, probe);

        // Validate the retry state before allowing an additional invocation; never await under _gate.
        if (!TryBuildCacheKey(check, out var partitionId, out _, out _) || firstRun.CompletionDecision?.Passed != false)
            throw new InvalidOperationException($"Within-attempt probe for '{check.Name}' lacks a typed failed first-run decision.");
        lock (_gate)
        {
            if (!_retries.Any(receipt => receipt.PartitionId.Equals(partitionId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Within-attempt probe for '{check.Name}' has no recorded retry receipt.");
        }
        var credit = await AcceptanceProbeRerunCredit.EvaluateAsync(check, firstRun, probe, GoalId, MemberGoalIds,
            since => LaneFlakeLedger.Read(check.Name, since),
            () => ResolveChangedFiles(WorktreePath, MainSha, VerifyingCommitSha), WorktreePath,
            confirm, cancellationToken).ConfigureAwait(false);
        if (!credit.Granted && credit.Identities.Count > 0)
            EmitDiagnostic($"LANE_RERUN_CREDIT_DENIED lane=\"{check.Name}\" reason={credit.DenialReason}");
        return SelectPartitionVerdict(check, firstRun, probe, credit.Granted ? credit : null);
    }

    internal AcceptanceCheckResult SelectPartitionVerdict(
        AcceptanceManifestCheck check,
        AcceptanceCheckResult firstRun,
        AcceptanceCheckResult probe) => SelectPartitionVerdict(check, firstRun, probe, null);

    private AcceptanceCheckResult SelectPartitionVerdict(
        AcceptanceManifestCheck check, AcceptanceCheckResult firstRun, AcceptanceCheckResult probe,
        AcceptanceProbeRerunCredit.Decision? credit)
    {
        if (!TryBuildCacheKey(check, out var partitionId, out var filterHash, out var cacheKey) ||
            firstRun.CompletionDecision is not { Passed: false, FailedPredicate: { Length: > 0 } } decision)
        {
            throw new InvalidOperationException(
                $"Within-attempt probe for '{check.Name}' lacks a typed failed first-run decision.");
        }

        var progress = decision.FailedPredicate == AcceptanceShardCompletionPredicates.TimedOut
            ? AcceptanceTimedOutProbeEvidence.ClassifyFirstRunProgress(firstRun.GateHeartbeatPath)
            : null;
        PartitionWithinAttemptRetryReceipt completedReceipt;
        AcceptanceCheckResult verdict;
        bool rerunPass;
        lock (_gate)
        {
            var retryIndex = _retries.FindLastIndex(receipt =>
                receipt.PartitionId.Equals(partitionId, StringComparison.OrdinalIgnoreCase));
            if (retryIndex < 0)
            {
                throw new InvalidOperationException(
                    $"Within-attempt probe for '{check.Name}' has no recorded retry receipt.");
            }

            completedReceipt = _retries[retryIndex] with { FlakeConfirmed = probe.Passed };
            _retries[retryIndex] = completedReceipt;
            verdict = firstRun;
            if (IsApparatusInvalidatingPredicate(decision.FailedPredicate))
            {
                _sharedApparatusInvalidation ??= new AcceptanceSharedApparatusInvalidation(
                    new TempRootApparatusLossReceiptV1(
                        1,
                        AttemptId,
                        $"apparatus-predicate:{decision.FailedPredicate}",
                        string.Empty,
                        [],
                        DateTimeOffset.UtcNow),
                    []);
                verdict = DecorateSharedApparatusFailure(
                    firstRun with
                    {
                        FailureClassification = AcceptanceFailureClassifications.SharedGateApparatusInvalidated
                    },
                    _sharedApparatusInvalidation,
                    partitionId);
            }
            rerunPass = IsWithinAttemptRerunPass(firstRun, decision, probe);
            if (rerunPass)
            {
                verdict = verdict with
                {
                    WithinAttemptRerun = new AcceptanceWithinAttemptRerunEvidence(
                        partitionId,
                        decision.FailedPredicate,
                        completedReceipt.OriginalInvocationId,
                        completedReceipt.RetryInvocationId,
                        probe.CompletionDecision?.ExecutedTestCount ?? probe.ExecutedTestCount!.Value,
                        probe.TestResultPaths!)
                };
            }
            else if (AcceptanceTimedOutProbeEvidence.TryBuild(partitionId, firstRun, probe,
                completedReceipt.OriginalInvocationId, completedReceipt.RetryInvocationId) is { } timedOutEvidence)
            {
                verdict = verdict with { WithinAttemptRerun = timedOutEvidence };
            }
        }

        var rerunVerdict = progress is null ? null : AcceptanceTimedOutProbeEvidence.TryComposeRerunPass(
            firstRun, probe, completedReceipt.OriginalInvocationId, completedReceipt.RetryInvocationId, progress);
        var detail =
            $"partition_id={partitionId} predicate={decision.FailedPredicate} verdict_source={(credit is not null ? "rerun-credit" : rerunVerdict is null ? "first_run" : "rerun")} " +
            $"probe_ran=true flake_confirmed={probe.Passed.ToString().ToLowerInvariant()}" +
            (rerunPass ? $" apparatus_reason={AcceptanceWithinAttemptRerunEvidence.Reason}" : string.Empty) +
            (verdict.WithinAttemptRerun is { FailedPredicate: AcceptanceShardCompletionPredicates.TimedOut } evidence
                ? $" first_trx=none rerun_trx_recorded=true rerun_passed={evidence.RerunPassed.ToString().ToLowerInvariant()}"
                : string.Empty) +
            (progress is null ? string.Empty :
                $" first_run_progress={progress.State} first_run_silence_seconds={progress.SilenceSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}");
        AppendPartitionVerdictJournalEntries(
            JournalPath,
            [new PartitionVerdictJournalEntry(
                $"{AttemptId}:probe:{partitionId}:{completedReceipt.RetryInvocationId}",
                new GoalId(GoalId),
                "acceptance:partition-within-attempt-probe",
                "completed",
                DateTimeOffset.UtcNow,
                Detail: detail,
                BranchHeadSha: CandidateTreeSha,
                MainHeadSha: MainSha,
                PartitionVerdictCacheKey: cacheKey,
                PartitionPairKey: PairKey,
                PartitionId: partitionId,
                PartitionFilterHash: filterHash,
                PartitionVerdict: credit is not null || rerunVerdict is not null || firstRun.Passed ? "GREEN" : "RED",
                PartitionAttemptId: AttemptId,
                PartitionRetryReceipt: completedReceipt)]);
        if (rerunVerdict?.LaneRerun is { } laneRerun)
        {
            try
            {
                LaneFlakeLedger.Append(AcceptanceLaneFlakeRow.FromEvidence(
                    GoalId, AttemptId, check.Name, CandidateTreeSha, laneRerun, DateTimeOffset.UtcNow));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"LANE_FLAKE_LEDGER_WRITE_FAILED lane=\"{check.Name}\" error={ex.Message.ReplaceLineEndings(" ")}");
            }
            Console.WriteLine($"LANE_RERUN lane=\"{check.Name}\" outcome=flake first_predicate=timed-out first_trx=none first_run_progress=growing first_invocation={laneRerun.FirstInvocationId} rerun_invocation={laneRerun.RerunInvocationId}");
            Console.Out.Flush();
        }
        if (credit?.Confirmation is { } confirmation)
        {
            var confirmationId = AcceptanceInvocationEvidenceProvenance.BuildInvocationIdentity(check, confirmation.TestResultRunOrdinal, AttemptId);
            var creditEvidence = new AcceptanceLaneRerunEvidence(completedReceipt.OriginalInvocationId,
                firstRun.TestResultPaths ?? [], credit.Identities, decision.FailedPredicate,
                confirmationId, confirmation.TestResultPaths ?? [], confirmation.FailingTestIdentities ?? [],
                confirmation.CompletionDecision?.FailedPredicate, AcceptanceLaneRerunEvidence.Flake);
            try
            {
                LaneFlakeLedger.Append(AcceptanceLaneFlakeRow.FromEvidence(
                    GoalId, AttemptId, check.Name, CandidateTreeSha, creditEvidence, DateTimeOffset.UtcNow));
            }
            catch (Exception ex)
            {
                EmitDiagnostic($"LANE_FLAKE_LEDGER_WRITE_FAILED lane=\"{check.Name}\" error={ex.Message.ReplaceLineEndings(" ")}");
            }
            EmitDiagnostic($"LANE_RERUN_CREDIT lane=\"{check.Name}\" identities={credit.Identities.Count} history_goals={string.Join(',', credit.HistoryGoals)} confirm_invocation={confirmationId}");
            return probe;
        }
        return rerunVerdict ?? verdict;
    }

    private static bool IsWithinAttemptRerunPass(
        AcceptanceCheckResult firstRun,
        AcceptanceShardCompletionDecision decision,
        AcceptanceCheckResult probe) =>
        (decision.FailedPredicate is AcceptanceShardCompletionPredicates.MissingTrx or
            AcceptanceShardCompletionPredicates.IncompleteVstestOutput or
            AcceptanceShardCompletionPredicates.MalformedTrx) &&
        firstRun.FailingTestIdentities?.Any(identity => !string.IsNullOrWhiteSpace(identity)) != true &&
        probe.Passed &&
        probe.CompletionDecision is { Passed: true } &&
        (probe.CompletionDecision.ExecutedTestCount ?? probe.ExecutedTestCount) > 0 &&
        probe.TestResultPaths is { Count: > 0 } &&
        probe.FailingTestIdentities?.Any(identity => !string.IsNullOrWhiteSpace(identity)) != true;

    private static bool IsApparatusInvalidatingPredicate(string failedPredicate) =>
        failedPredicate is AcceptanceShardCompletionPredicates.MissingTrx or
            AcceptanceShardCompletionPredicates.IncompleteVstestOutput or
            AcceptanceShardCompletionPredicates.MalformedTrx ||
        AcceptanceFailureClassifications.IsEnvironmentalApparatus(failedPredicate);

    internal void RecordExecution(AcceptanceManifestCheck check, AcceptanceCheckResult result, string verdictSource = "first_run")
    {
        // Reuse is already recorded by TryReuse; it is never a new executed verdict.
        if (result.TestResultIsExplicitCrossAttemptReuse)
            return;
        if (TryBuildIdenticalTreeKey(check, out var identicalTreeId, out var identity, out var identicalTreeKey))
        {
            var identicalTreeClosureHash = ResolveClosureHash(check);
            // A verdict without closure evidence cannot be bound to this candidate tree.
            if (string.IsNullOrWhiteSpace(identicalTreeClosureHash))
                return;
            lock (_gate)
            {
                _executed.Add(new PartitionVerdictExecutionReceipt(identicalTreeId, result.Passed ? "GREEN" : "RED"));
                RecordExecutedDuration(result.DurationMilliseconds);
                _freshRecords.Add(new PartitionVerdictRecord(
                    GoalId, AttemptId, CandidateTreeSha, MainSha, identity, identicalTreeId, identicalTreeKey,
                    result.Passed, result.Passed ? "GREEN" : "RED", result.TestResultPaths ?? [],
                    DateTimeOffset.UtcNow, identicalTreeClosureHash, verdictSource, IdenticalTree: true));
            }
            return;
        }
        if (!TryBuildCacheKey(check, out var partitionId, out var filterHash, out var cacheKey))
        {
            return;
        }

        var closureHash = result.Passed ? ResolveClosureHash(check) : null;
        PartitionWithinAttemptRetryReceipt? probeReceipt;
        lock (_gate)
        {
            probeReceipt = _retries.LastOrDefault(receipt =>
                receipt.PartitionId.Equals(partitionId, StringComparison.OrdinalIgnoreCase));
            _executed.Add(new PartitionVerdictExecutionReceipt(
                partitionId,
                result.Passed ? "GREEN" : "RED"));
            RecordExecutedDuration(result.DurationMilliseconds);
            _freshRecords.Add(new PartitionVerdictRecord(
                GoalId,
                AttemptId,
                CandidateTreeSha,
                MainSha,
                filterHash,
                partitionId,
                cacheKey,
                result.Passed,
                result.Passed ? "GREEN" : "RED",
                result.TestResultPaths ?? [],
                DateTimeOffset.UtcNow,
                closureHash,
                verdictSource,
                probeReceipt is not null,
                probeReceipt?.FlakeConfirmed));
        }
        TestReuseShadow?.Observe(check, result);
        LaneCarryShadow?.Observe(check, filterHash, result);
    }

    internal void RecordSemanticDeduplications(
        IReadOnlyList<GoalAcceptanceVerifier.SemanticExecutionDeduplicationReceipt> receipts)
    {
        if (receipts.Count == 0)
        {
            return;
        }

        AppendPartitionVerdictJournalEntries(
            JournalPath,
            receipts.Select(receipt =>
                new PartitionVerdictJournalEntry(
                    $"{AttemptId}:semantic-dedup:{receipt.PartitionId}:{receipt.DroppedPlanIndex}",
                    new GoalId(GoalId),
                    "acceptance:semantic-check-deduplication",
                    "Completed",
                    DateTimeOffset.UtcNow,
                    Detail:
                        $"partition_id={receipt.PartitionId} retained_check={receipt.RetainedCheckName} " +
                        $"dropped_check={receipt.DroppedCheckName} retained_plan_index={receipt.RetainedPlanIndex} " +
                        $"dropped_plan_index={receipt.DroppedPlanIndex} semantic_key_sha256={receipt.SemanticKeySha256}",
                    BranchHeadSha: CandidateTreeSha,
                    MainHeadSha: MainSha,
                    PartitionPairKey: PairKey,
                    PartitionId: receipt.PartitionId,
                    PartitionAttemptId: AttemptId))
                .ToArray());
    }

    internal AcceptanceCheckResult? CompleteAttempt()
    {
        if (_reused.Count == 0 && _executed.Count == 0)
        {
            return null;
        }

        var aggregateVerdict = _executed.Any(executed =>
            executed.Verdict.Equals("RED", StringComparison.OrdinalIgnoreCase))
                ? "RED"
                : "GREEN";
        var attemptCount = 0;
        if (ForceFullRerun ||
            (_reused.Count == 0 && _executed.Count >= PartitionCount))
        {
            attemptCount = 0;
        }
        else if (_reused.Count > 0)
        {
            attemptCount = PriorReuseAttemptCount + 1;
        }
        var summaryRecordedAt = DateTimeOffset.UtcNow;
        var receipt =
            $"partition-verdict-cache reused_partitions={FormatPartitionReuseReceipt(_reused)} " +
            $"executed_partitions={FormatPartitionExecutionReceipt(_executed)} " +
            $"within_attempt_retries={FormatPartitionRetryReceipt(_retries)} " +
            $"aggregate_verdict={aggregateVerdict} verifying_commit_sha={VerifyingCommitSha} " +
            $"effective_manifest_identity={ManifestIdentity} " +
            $"reroll_attempt_count={attemptCount.ToString(System.Globalization.CultureInfo.InvariantCulture)} " +
            $"forced_full_rerun={ForceFullRerun.ToString().ToLowerInvariant()} " +
            FormatMeasurementTokens();
        AppendPartitionVerdictJournalEntries(
            JournalPath,
            BuildPartitionVerdictJournalEntries(this, receipt, aggregateVerdict, attemptCount, summaryRecordedAt));
        var retriedPartitionIds = _retries
            .Select(receipt => receipt.PartitionId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in _freshRecords.Where(record =>
                     record.Passed &&
                     !record.IdenticalTree &&
                     record.VerdictSource != "remote_first_run" &&
                     !string.IsNullOrWhiteSpace(record.ClosureHash) &&
                     !retriedPartitionIds.Contains(record.PartitionId)))
            _closureIndex.AppendGreen(ManifestIdentity, record.PartitionFilterHash, record.ClosureHash!, record.AttemptId, record.TestResultPaths);
        _wholeProjectClosureReuse.AppendGreen(ManifestIdentity, _freshRecords, retriedPartitionIds);
        Console.WriteLine($"PARTITION_VERDICT_CACHE {receipt}");
        Console.Out.Flush();
        _shadowsPending = true;
        return new AcceptanceCheckResult(
            "infrastructure partition verdict cache",
            true,
            0,
            null,
            ResultSummary: receipt,
            Advisory: true);
    }

    internal void CompleteShadows()
    {
        if (!HasPendingShadows) return;
        _shadowsPending = false;
        TestReuseShadow?.Complete();
        LaneCarryShadow?.Complete();
    }

    private void RecordReuse(PartitionVerdictReuseReceipt receipt)
    {
        lock (_gate)
        {
            _reused.Add(receipt);
        }
    }

    private string? ResolveClosureHash(AcceptanceManifestCheck check) =>
        _closureHashes.GetOrAdd(
            check.Project ?? check.Name,
            _ => new Lazy<string?>(() => _resolveClosureHash(check), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    private AcceptanceCheckResult? TryReuseIdenticalTree(AcceptanceManifestCheck check, string partitionId, string identity, string cacheKey)
    {
        if (ForceFullRerun)
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.ForcedFullRerun);
            return null;
        }
        var closureHash = ResolveClosureHash(check);
        if (string.IsNullOrWhiteSpace(closureHash))
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.ClosureHashUnavailable);
            return null;
        }
        var cached = LatestVerdict(_journal, GoalId, cacheKey);
        if (!CanConsiderReuse(_journal, cached, partitionId, closureHash))
            return null;
        var reuseRule = "identical-tree";
        if (cached is null)
        {
            if (!AcceptanceWholeProjectClosureReuse.AppliesTo(partitionId))
            {
                RecordMiss(partitionId, PartitionVerdictMissReasons.NoGreenVerdictForIdenticalTree, closureHash);
                return null;
            }
            if (_wholeProjectClosureReuse.FindGreen(ManifestIdentity, identity, closureHash) is not { } contentVerdict)
            {
                RecordMiss(partitionId, PartitionVerdictMissReasons.NoGreenVerdictForWholeProjectClosure, closureHash);
                return null;
            }
            if (!HasAuthoritativeClosureSource(contentVerdict, partitionId))
                return null;
            cached = new PartitionVerdictRecord(
                GoalId, contentVerdict.SourceAttemptId, CandidateTreeSha, MainSha, identity,
                partitionId, cacheKey, true, "GREEN", contentVerdict.TestResultPaths,
                contentVerdict.RecordedAt, closureHash, IdenticalTree: true);
            reuseRule = "closure";
        }
        else if (!string.Equals(cached.ClosureHash, closureHash, StringComparison.Ordinal))
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.IdenticalTreeClosureHashMismatch, closureHash);
            return null;
        }
        if (!HasReusableStructuralCoverageEvidence(cached))
        {
            RecordMiss(partitionId, PartitionVerdictMissReasons.MissingStructuralCoverageEvidence, closureHash);
            return null;
        }
        RecordReuse(new PartitionVerdictReuseReceipt(partitionId, cached.AttemptId, cacheKey, reuseRule, closureHash));
        return new AcceptanceCheckResult(check.Name, true, 0, null,
            ResultSummary: $"partition-verdict-cache reused source_attempt_id={cached.AttemptId} cache_key={cacheKey} " +
                $"reuse_rule={reuseRule} closure_hash={closureHash}",
            TestResultPaths: cached.TestResultPaths, TestResultAttemptId: cached.AttemptId,
            TestResultIsExplicitCrossAttemptReuse: true);
    }

    private bool TryBuildIdenticalTreeKey(AcceptanceManifestCheck check, out string partitionId, out string identity, out string cacheKey)
    {
        partitionId = cacheKey = string.Empty;
        if (!AcceptanceIdenticalTreeReuseRule.TryGetCheckIdentity(check, out identity) ||
            !_identicalTreeCheckIdentities.Contains(identity))
            return false;
        partitionId = AcceptanceIdenticalTreeReuseRule.PartitionId(check);
        cacheKey = BuildIdenticalTreeKey(GoalId, CandidateTreeSha, MainSha, ManifestIdentity, check);
        return true;
    }

    private static string BuildIdenticalTreeKey(string goalId, string treeSha, string mainSha, string manifestIdentity, AcceptanceManifestCheck check)
    {
        if (!AcceptanceIdenticalTreeReuseRule.TryGetCheckIdentity(check, out var identity))
            throw new InvalidOperationException("An identical-tree key requires an eligible check.");
        return string.Join(':', goalId, GoalAcceptanceVerifier.NormalizeShaToken(treeSha),
            GoalAcceptanceVerifier.NormalizeShaToken(mainSha), manifestIdentity, identity).ToLowerInvariant();
    }

    private bool TryBuildCacheKey(
        AcceptanceManifestCheck check,
        out string partitionId,
        out string filterHash,
        out string cacheKey) =>
        TryBuildCacheKey(
            GoalId,
            CandidateTreeSha,
            MainSha,
            ManifestIdentity,
            check,
            out partitionId,
            out filterHash,
            out cacheKey);

    private static bool TryBuildCacheKey(
        string goalId,
        string candidateTreeSha,
        string mainSha,
        string manifestIdentity,
        AcceptanceManifestCheck check,
        out string partitionId,
        out string filterHash,
        out string cacheKey)
    {
        partitionId = string.Empty;
        filterHash = string.Empty;
        cacheKey = string.Empty;
        if (!GoalAcceptanceVerifier.TryGetInfrastructurePartitionId(check, out partitionId, out var filter))
            return false;

        filterHash = GoalAcceptanceVerifier.ShortHash(filter);
        cacheKey = string.Join(
                ':',
                goalId,
                GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha),
                GoalAcceptanceVerifier.NormalizeShaToken(mainSha),
                manifestIdentity,
                filterHash)
            .ToLowerInvariant();
        return true;
    }

    private static PartitionVerdictRecord? LatestGreenVerdict(
        PartitionVerdictJournalSnapshot journal,
        string goalId,
        string cacheKey)
    {
        var latest = LatestVerdict(journal, goalId, cacheKey);
        return latest?.Passed == true ? latest : null;
    }

    private bool HasReusableStructuralCoverageEvidence(PartitionVerdictRecord cached) =>
        HasReusableStructuralCoverageEvidence(cached.TestResultPaths);

    private bool HasReusableStructuralCoverageEvidence(IReadOnlyList<string> paths) =>
        !_enforceStructuralCoverage() ||
        paths is { Count: > 0 } && paths.All(path => AcceptanceBestEffortFileOperations.TryGetFileLength(path) > 0);

    private static string FormatPartitionReuseReceipt(IReadOnlyList<PartitionVerdictReuseReceipt> reused) =>
        reused.Count == 0
            ? "[]"
            : "[" + string.Join("|", reused.Select(receipt =>
                $"{{partition_id={receipt.PartitionId},source_attempt_id={receipt.SourceAttemptId},cache_key={receipt.CacheKey}," +
                $"reuse_rule={receipt.ReuseRule},closure_hash={receipt.ClosureHash ?? "not-applicable"}" +
                (receipt.SourceEvidencePointers is { Count: > 0 } pointers
                    ? ",evidence_pointers=" + string.Join(",", pointers.Select(Uri.EscapeDataString))
                    : "") + "}")) + "]";

    private static string FormatPartitionExecutionReceipt(IReadOnlyList<PartitionVerdictExecutionReceipt> executed) =>
        executed.Count == 0
            ? "[]"
            : "[" + string.Join("|", executed.Select(receipt =>
                $"{{partition_id={receipt.PartitionId},verdict={receipt.Verdict}}}")) + "]";

    private static string FormatPartitionRetryReceipt(IReadOnlyList<PartitionWithinAttemptRetryReceipt> retries) =>
        retries.Count == 0
            ? "[]"
             : "[" + string.Join("|", retries.Select(receipt =>
                 $"{{partition_id={receipt.PartitionId},predicate={receipt.FailedPredicate}," +
                 $"original_invocation_id={receipt.OriginalInvocationId},retry_invocation_id={receipt.RetryInvocationId}," +
                 $"diagnostic_path={receipt.DiagnosticPath},diagnostic_sha256={receipt.DiagnosticSha256}," +
                 $"verdict_source=first_run,probe_ran=true," +
                 $"flake_confirmed={receipt.FlakeConfirmed?.ToString().ToLowerInvariant() ?? "unknown"}}}")) + "]";

    private static string PartitionVerdictJournalPath(string worktreePath, string goalId) =>
        Path.Combine(
            ResolveHostStateRoot(worktreePath),
            ".orchestrator",
            "goal-operations",
            $"{goalId}.jsonl");

    internal static string ResolveHostStateRoot(string worktreePath)
    {
        if (MainVerificationCheckoutHostMarker.ResolveTrustedHostRoot(worktreePath) is { } hostRoot)
            return hostRoot;

        var fullPath = Path.GetFullPath(worktreePath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var directory = new DirectoryInfo(fullPath);
        if (directory.Parent?.Name.Equals(GoalWorktrees.DirectoryName, StringComparison.OrdinalIgnoreCase) == true &&
            directory.Parent.Parent is not null)
        {
            return directory.Parent.Parent.FullName;
        }

        return fullPath;
    }

    private static PartitionVerdictJournalSnapshot ReadPartitionVerdictJournal(string path)
    {
        lock (PartitionVerdictJournalGate)
        {
            if (!File.Exists(path))
                return new PartitionVerdictJournalSnapshot([], []);

            var records = new List<PartitionVerdictRecord>();
            var summaries = new List<PartitionVerdictJournalSummary>();
            var isComplete = true;
            foreach (var line in SharedJsonlFile.ReadAllLines(path))
            {
                if (TryDeserializePartitionVerdictJournalEntry(line) is not { } entry)
                {
                    if (!string.IsNullOrWhiteSpace(line)) isComplete = false;
                    continue;
                }

                if (entry.Operation.Equals(PartitionVerdictJournalOperation, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionVerdictCacheKey) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionId) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionFilterHash) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionVerdict) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionAttemptId) &&
                    !string.IsNullOrWhiteSpace(entry.BranchHeadSha) &&
                    !string.IsNullOrWhiteSpace(entry.MainHeadSha))
                {
                    records.Add(new PartitionVerdictRecord(
                        entry.GoalId.Value,
                        entry.PartitionAttemptId,
                        GoalAcceptanceVerifier.NormalizeShaToken(entry.BranchHeadSha),
                        GoalAcceptanceVerifier.NormalizeShaToken(entry.MainHeadSha),
                        entry.PartitionFilterHash,
                        entry.PartitionId,
                        entry.PartitionVerdictCacheKey,
                        entry.PartitionVerdict.Equals("GREEN", StringComparison.OrdinalIgnoreCase),
                        entry.PartitionVerdict,
                        entry.PartitionTestResultPaths ?? [],
                        entry.At, entry.PartitionClosureHash));
                }
                else if (entry.Operation.Equals(PartitionVerdictJournalOperation, StringComparison.OrdinalIgnoreCase))
                {
                    isComplete = false;
                }
                else if (entry.Operation.Equals(PartitionVerdictCacheJournalOperation, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(entry.PartitionPairKey) &&
                    entry.PartitionReuseAttemptCount is { } reuseAttemptCount)
                {
                    summaries.Add(new PartitionVerdictJournalSummary(
                        entry.PartitionPairKey,
                        reuseAttemptCount,
                        entry.PartitionForcedFullRerun ?? false,
                        entry.At));
                }
            }

            return new PartitionVerdictJournalSnapshot(records, summaries, isComplete);
        }
    }

    private static PartitionVerdictJournalEntry? TryDeserializePartitionVerdictJournalEntry(string line)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<PartitionVerdictJournalEntry>(line, PartitionVerdictJournalJsonOptions);
            return entry is not null && !string.IsNullOrWhiteSpace(entry.Operation) && !string.IsNullOrWhiteSpace(entry.GoalId?.Value)
                ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AppendPartitionVerdictJournalEntries(
        string path,
        IReadOnlyList<PartitionVerdictJournalEntry> entries)
    {
        if (entries.Count == 0)
            return;

        lock (PartitionVerdictJournalGate)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            SharedJsonlFile.AppendLines(
                path,
                entries.Select(entry => JsonSerializer.Serialize(entry, PartitionVerdictJournalJsonOptions)));
        }
    }

    private static IReadOnlyList<PartitionVerdictJournalEntry> BuildPartitionVerdictJournalEntries(
        AcceptancePartitionVerdictCache cache,
        string receipt,
        string aggregateVerdict,
        int attemptCount,
        DateTimeOffset summaryRecordedAt)
    {
        var entries = cache._freshRecords
            .Select(record => new PartitionVerdictJournalEntry(
                $"{record.CacheKey}:partition-verdict",
                new GoalId(record.GoalId),
                PartitionVerdictJournalOperation,
                record.Passed ? "Completed" : "Failed",
                record.RecordedAt,
                $"partition {record.PartitionId} verdict {record.Verdict} " +
                $"verdict_source={record.VerdictSource ?? "unknown-legacy"} " +
                $"probe_ran={record.ProbeRan.ToString().ToLowerInvariant()} " +
                $"flake_confirmed={record.ProbeConfirmedFlake?.ToString().ToLowerInvariant() ?? "not-applicable"}",
                record.CandidateTreeSha,
                record.MainSha,
                PartitionVerdictCacheKey: record.CacheKey,
                PartitionPairKey: cache.PairKey,
                PartitionId: record.PartitionId,
                PartitionFilterHash: record.PartitionFilterHash,
                PartitionVerdict: record.Verdict,
                PartitionAttemptId: record.AttemptId,
                PartitionTestResultPaths: record.TestResultPaths,
                PartitionClosureHash: record.IdenticalTree ? record.ClosureHash : null))
            .ToList();
        if (cache._sharedApparatusInvalidation is { } invalidation)
        {
            entries.Add(new PartitionVerdictJournalEntry(
                $"{cache.PairKey}:shared-apparatus:{cache.AttemptId}",
                new GoalId(cache.GoalId),
                SharedApparatusInvalidatedJournalOperation,
                "Completed",
                summaryRecordedAt,
                Detail:
                    $"receipt_id={invalidation.FirstReceipt.ReceiptId} " +
                    $"gate_invocation_id={invalidation.FirstReceipt.GateInvocationId} " +
                    $"affected_owner_count={invalidation.AffectedOwners.Count}",
                BranchHeadSha: cache.CandidateTreeSha,
                MainHeadSha: cache.MainSha,
                AcceptanceOutcome: AcceptanceFailureClassifications.SharedGateApparatusInvalidated,
                PartitionPairKey: cache.PairKey,
                PartitionAttemptId: cache.AttemptId,
                SharedApparatusInvalidation: invalidation));
        }
        entries.Add(new PartitionVerdictJournalEntry(
            $"{cache.PairKey}:partition-cache:{cache.AttemptId}",
            new GoalId(cache.GoalId),
            PartitionVerdictCacheJournalOperation,
            aggregateVerdict.Equals("GREEN", StringComparison.OrdinalIgnoreCase) ? "Completed" : "Failed",
            summaryRecordedAt,
            receipt,
            cache.CandidateTreeSha,
            cache.MainSha,
            PartitionPairKey: cache.PairKey,
            PartitionVerdict: aggregateVerdict,
            PartitionAttemptId: cache.AttemptId,
            PartitionReuseAttemptCount: attemptCount,
            PartitionForcedFullRerun: cache.ForceFullRerun));
        return entries;
    }

    private static int LatestPartitionReuseAttemptCount(
        PartitionVerdictJournalSnapshot journal,
        string pairKey) =>
        journal.Summaries
            .Where(summary => summary.PairKey.Equals(pairKey, StringComparison.OrdinalIgnoreCase))
            .LastOrDefault()
            ?.ReuseAttemptCount ?? 0;

    private static string BuildPairKey(
        string goalId,
        string candidateTreeSha,
        string mainSha,
        string manifestIdentity) =>
        string.Join(
                ':',
                goalId,
                "acceptance",
                GoalAcceptanceVerifier.NormalizeShaToken(candidateTreeSha),
                GoalAcceptanceVerifier.NormalizeShaToken(mainSha),
                manifestIdentity)
            .ToLowerInvariant();
}
