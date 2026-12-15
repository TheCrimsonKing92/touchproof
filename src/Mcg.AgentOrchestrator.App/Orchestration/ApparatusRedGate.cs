using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>
/// Everything the acceptance failure handler learned about one gate completion. Produced by the
/// index write at gate entry and consumed by the classification read, so the expensive work — TRX
/// reads and test-source resolution — happens exactly once per advance.
/// </summary>
internal sealed record ApparatusRedGateReading(
    IReadOnlyList<string> ChangedPaths,
    IReadOnlyList<ApparatusRedFailingTest> FailingTests,
    bool EveryFailedCheckHasTestIdentities,
    IReadOnlyList<string> FailedCheckNames,
    bool WithinAttemptRerunExplained = false,
    IReadOnlyList<AcceptanceCheckResult>? AssemblyCleanupFailures = null,
    int SourceEnumerationCount = 0,
    int SourceReadCount = 0,
    bool CandidateChangeEvidenceComplete = false);

/// <summary>
/// The composition root for apparatus-RED classification: it owns the census store, the test-source
/// resolver, the clock, the cross-goal window and the per-goal re-gate bound. It is the single type
/// <see cref="ConductorDriver"/> references, so the classification verdict and its evidence stay out
/// of the ratcheted driver.
/// </summary>
internal sealed class ApparatusRedGate
{
    internal const int DefaultPerGoalRegateCap = 2;

    // No historical census exists to justify a number — this index is the artifact that creates one.
    // The incident narrative ("the fourth time in three days") is the only signal; revisit after a
    // week of real data.
    internal static readonly TimeSpan DefaultCrossGoalWindow = TimeSpan.FromHours(72);

    private readonly AcceptanceFailingTestIndex _index;
    private readonly Func<Goal, string?> _resolveSourceRoot;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _crossGoalWindow;
    private readonly int _perGoalRegateCap;
    private readonly Func<string?, AcceptanceTestSourceResolver.Request> _createSourceRequest;
    private readonly GateFailureLandingAttributor? _landingAttributor;

    internal static ApparatusRedGate ForWorkspace(OrchestratorWorkspace workspace) =>
        new(AcceptanceFailingTestIndex.PathForOrchestratorDirectory(workspace.OrchestratorDirectory),
            goal => GoalWorktrees.TryResolve(workspace.ExecutionDirectory, goal.Id) ?? workspace.ExecutionDirectory,
            landingAttributor: new GateFailureLandingAttributor(workspace.ExecutionDirectory));

    internal ApparatusRedGate(
        string indexPath,
        Func<Goal, string?>? resolveSourceRoot = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? crossGoalWindow = null,
        int perGoalRegateCap = DefaultPerGoalRegateCap,
        Func<string?, AcceptanceTestSourceResolver.Request>? createSourceRequest = null,
        GateFailureLandingAttributor? landingAttributor = null)
        : this(new AcceptanceFailingTestIndex(indexPath), resolveSourceRoot, utcNow, crossGoalWindow, perGoalRegateCap, createSourceRequest, landingAttributor)
    {
    }

    internal ApparatusRedGate(
        AcceptanceFailingTestIndex index,
        Func<Goal, string?>? resolveSourceRoot = null,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? crossGoalWindow = null,
        int perGoalRegateCap = DefaultPerGoalRegateCap,
        Func<string?, AcceptanceTestSourceResolver.Request>? createSourceRequest = null,
        GateFailureLandingAttributor? landingAttributor = null)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentOutOfRangeException.ThrowIfNegative(perGoalRegateCap);
        _index = index;
        _resolveSourceRoot = resolveSourceRoot ?? (_ => null);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _crossGoalWindow = crossGoalWindow ?? DefaultCrossGoalWindow;
        _perGoalRegateCap = perGoalRegateCap;
        _createSourceRequest = createSourceRequest ?? (root => new AcceptanceTestSourceResolver.Request(root));
        _landingAttributor = landingAttributor;
    }

    internal IReadOnlyList<string> FormatFailingClassAttribution(
        Goal goal,
        string? mainHeadSha,
        ApparatusRedGateReading? reading,
        IReadOnlyList<AcceptanceCheckResult> actionableCriteria)
    {
        if (_landingAttributor is null || reading is null) return [];
        var attributions = _landingAttributor.Attribute(goal, mainHeadSha, reading, actionableCriteria);
        return attributions.Count == 0 ? [] :
            ["Failing class attribution (candidate diff and main history only; no new test run):", .. attributions.Select(item => item.Line)];
    }

    internal static string FormatExcludedAcceptanceFailure(ExcludedAcceptanceFailure failure) =>
        failure.Kind == AcceptanceRetryExclusionKind.UnconfirmedIntroduced
            ? $"{failure.Identity} (candidate rerun passed; unconfirmed introduction; receipt: {failure.ReceiptPointer})"
            : $"{failure.Identity} (pre-existing/main-red)";

    internal static string BuildUnattributableAcceptanceIdentity(
        string? branchHeadSha,
        string? mainHeadSha,
        IReadOnlyList<ExcludedAcceptanceFailure> excludedFailures)
    {
        var fingerprintSource = string.Join(
            "|",
            excludedFailures
                .OrderBy(failure => failure.Identity, StringComparer.Ordinal)
                .ThenBy(failure => failure.Kind)
                .Select(failure => $"{failure.Kind}:{failure.Identity}"));
        var fingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintSource))).ToLowerInvariant()[..16];
        return $"acceptance-unattributable:{branchHeadSha ?? "unknown"}:{mainHeadSha ?? "unknown"}:{fingerprint}";
    }

    internal int PerGoalRegateCap => _perGoalRegateCap;

    internal AcceptanceFailingTestIndex Index => _index;

    internal ApparatusRedDisposition? ClassifyWithinAttemptRerun(
        Goal goal,
        AcceptanceVerificationSummary acceptance)
    {
        ArgumentNullException.ThrowIfNull(goal);
        try
        {
            return WithinAttemptRerunApparatusClassifier.Classify(
                acceptance,
                AcceptanceFailingTestIndex.CountRegates(_index.Read(), goal.Id.Value),
                _perGoalRegateCap);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Records this gate completion in the cross-goal census and returns the materialized evidence.
    /// Called at the acceptance failure handler's single entry point so it runs for every gate
    /// completion — including the environmental-apparatus and unattributable early returns — which is
    /// what makes the second occurrence of a flake recognisable without reading TRX files.
    /// </summary>
    internal ApparatusRedGateReading? RecordGateCompletion(
        Goal goal,
        AcceptanceVerificationSummary acceptance,
        Lazy<IReadOnlyList<string>> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(acceptance);
        ArgumentNullException.ThrowIfNull(changedPaths);
        if (acceptance.RequiredUnmetCriteria.Count == 0)
        {
            RecordCompletion(goal, acceptance, [], _utcNow());
            return null;
        }

        try
        {
            return RecordGateCompletionCore(goal, acceptance, changedPaths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // An index or resolver failure must never fail or alter a gate outcome.
            return null;
        }
    }

    /// <summary>
    /// Reads the census written above, resolves the cross-goal rule and the per-goal bound, and
    /// returns the verdict. Called strictly between the actionable-criteria confirmation and the
    /// Developer reopen, so a genuine RED reaches today's path byte-identically.
    /// </summary>
    internal ApparatusRedDisposition Classify(Goal goal, ApparatusRedGateReading? reading)
    {
        ArgumentNullException.ThrowIfNull(goal);
        if (reading is null)
        {
            return new ApparatusRedDisposition.Genuine("no gate reading was recorded for this advance");
        }

        var now = _utcNow();
        var records = _index.Read();
        var failingTests = reading.FailingTests
            .Select(failingTest => failingTest with
            {
                HasCrossGoalOccurrence = AcceptanceFailingTestIndex.HasCrossGoalOccurrence(
                    records,
                    goal.Id.Value,
                    failingTest.TestIdentity,
                    failingTest.MessageFingerprint,
                    now,
                    _crossGoalWindow)
            })
            .ToArray();
        return ApparatusRedClassifier.Classify(new ApparatusRedEvidence(
            reading.ChangedPaths,
            failingTests,
            reading.EveryFailedCheckHasTestIdentities,
            AcceptanceFailingTestIndex.CountRegates(records, goal.Id.Value),
            _perGoalRegateCap,
            reading.WithinAttemptRerunExplained));
    }

    /// <summary>Durably records one apparatus re-gate so the per-goal bound survives a restart.</summary>
    internal void RecordRegate(Goal goal, ApparatusRedDisposition.Regate regate)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(regate);
        _index.Append(
            [
                new AcceptanceFailingTestIndexRecord(
                    AcceptanceFailingTestIndex.ContractVersion,
                    AcceptanceFailingTestIndexKinds.ApparatusRegate,
                    goal.Id.Value,
                    _utcNow(),
                    TestIdentity: string.Join(", ", regate.TestIdentities),
                    EvidenceKind: regate.EvidenceKind)
            ],
            _utcNow());
    }

    private ApparatusRedGateReading RecordGateCompletionCore(
        Goal goal,
        AcceptanceVerificationSummary acceptance,
        Lazy<IReadOnlyList<string>> changedPaths)
    {
        var sourceRoot = _resolveSourceRoot(goal);
        var sourceRequest = _createSourceRequest(sourceRoot);
        var normalizedChangedPaths = changedPaths.Value
            .Select(NormalizePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        var failingTests = new List<ApparatusRedFailingTest>();
        var sourceReadingGuards = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var declaredChangedTypes = new Lazy<IReadOnlySet<string>>(() =>
            CandidateChangedTypeReferenceReader.ReadDeclaredTypeNames(sourceRoot, normalizedChangedPaths, sourceRequest));
        var uniqueChecks = acceptance.RequiredUnmetCriteria.GroupBy(check => check.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var cleanupChecks = uniqueChecks.Values.Where(check =>
            AcceptanceAssemblyCleanupAttributionReader.IsBoundCleanupOnly(check, goal.Id.Value,
                acceptance.BranchHeadSha, acceptance.MainHeadSha)).ToDictionary(check => check.Name, StringComparer.Ordinal);
        var everyCheckHasIdentities = true;
        var failureReceiptsMatch = true;
        var failedIdentityBearingChecks = acceptance.RequiredUnmetCriteria
            .Where(check =>
                !check.Passed &&
                check.FailingTestIdentities?.Any(identity => !string.IsNullOrWhiteSpace(identity)) == true)
            .Select(check => check.Name)
            .ToHashSet(StringComparer.Ordinal);
        var rerunExplainedChecks = failedIdentityBearingChecks.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : acceptance.RequiredUnmetCriteria
                .GroupBy(check => check.Name, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
                .Where(WithinAttemptRerunApparatusEvidence.IsExplainedIdentitylessCheck)
                .Select(check => check.Name)
                .ToHashSet(StringComparer.Ordinal);
        var explainedByRerun = false;
        foreach (var check in acceptance.RequiredUnmetCriteria)
        {
            if (cleanupChecks.ContainsKey(check.Name))
            {
                // Retain the assembly failure and its original receipts, never synthetic repository census rows.
                everyCheckHasIdentities = false;
                continue;
            }
            var identities = check.FailingTestIdentities?
                .Where(identity => !string.IsNullOrWhiteSpace(identity))
                .Distinct(StringComparer.Ordinal)
                .ToArray() ?? [];
            if (check.CoveredBy is { Count: > 0 } contributors &&
                contributors.All(name => name != check.Name && uniqueChecks.ContainsKey(name)))
            {
                var cleanupIdentities = contributors.Where(cleanupChecks.ContainsKey)
                    .SelectMany(name => cleanupChecks[name].FailingTestIdentities ?? [])
                    .ToHashSet(StringComparer.Ordinal);
                identities = identities.Where(identity => !cleanupIdentities.Contains(identity)).ToArray();
                if (contributors.All(cleanupChecks.ContainsKey) && identities.Length == 0)
                {
                    everyCheckHasIdentities = false;
                    continue;
                }
            }
            if (identities.Length == 0)
            {
                if (rerunExplainedChecks.Contains(check.Name))
                {
                    explainedByRerun = true;
                    continue;
                }

                if (check.CoveredBy is { Count: > 0 } coveredBy &&
                    coveredBy.All(name => failedIdentityBearingChecks.Contains(name) ||
                        rerunExplainedChecks.Contains(name)))
                {
                    explainedByRerun |= coveredBy.Any(rerunExplainedChecks.Contains);
                    continue;
                }

                everyCheckHasIdentities = false;
                continue;
            }

            var trxFailures = ReceiptTestFailureReader.Read(check, out var completeFailureReceipts);
            if ((check.TestResultPaths is { Count: > 0 } || check.NormalizedTestResultPaths is { Count: > 0 }) &&
                (!completeFailureReceipts || trxFailures.Count == 0 ||
                    trxFailures.Any(failure => !string.Equals(failure.Outcome, "Failed", StringComparison.OrdinalIgnoreCase) ||
                        !identities.Any(identity => IdentityMatches(failure.TestName, identity)) ||
                        ApparatusRedClassifier.MessageNamesCandidatePath(failure.Message, normalizedChangedPaths)) ||
                    identities.Any(identity => !trxFailures.Any(failure => IdentityMatches(failure.TestName, identity)))))
                failureReceiptsMatch = false;
            var confirmedLaneFailures = uniqueChecks.ContainsKey(check.Name)
                ? AcceptanceLaneRerunAttributionReader.ReadConfirmedFailures(
                    check, goal.Id.Value, acceptance.BranchHeadSha, acceptance.MainHeadSha, acceptance.AttemptId)
                : [];
            foreach (var identity in identities)
            {
                var failure = trxFailures.FirstOrDefault(candidate => IdentityMatches(candidate.TestName, identity));
                var signature = failure is null
                    ? ApparatusInfrastructureSignatures.Match(check.OutputTail)
                    : ApparatusInfrastructureSignatures.Match(failure.Message, failure.StackTrace);
                var message = failure is null ? check.OutputTail : failure.Message;
                var messageFingerprint = AcceptanceFailingTestIndex.ComputeMessageFingerprint(message);
                var sourcePaths = sourceRequest.ResolveSourcePaths(check.TestProjectPath, identity);
                var sourcePathsKey = string.Join("\0", sourcePaths);
                if (!sourceReadingGuards.TryGetValue(sourcePathsKey, out var readsRepositorySources))
                {
                    readsRepositorySources = SourceReadingGuardTestDetector.ReadsRepositorySources(
                        sourceRoot, sourcePaths, sourceRequest);
                    sourceReadingGuards.Add(sourcePathsKey, readsRepositorySources);
                }
                var rerunPassed = check.FailingTestAttributions?.Any(attribution =>
                    attribution.TestIdentity.Equals(identity, StringComparison.Ordinal) &&
                    attribution.Origin == AcceptanceTestFailureOrigin.UnconfirmedIntroduced &&
                    attribution.CandidateRerun?.Outcome == "Passed" &&
                    !string.IsNullOrWhiteSpace(attribution.CandidateRerun.ReceiptPointer)) == true;
                var rerunFailed = check.FailingTestAttributions?.Any(attribution =>
                    attribution.TestIdentity.Equals(identity, StringComparison.Ordinal) &&
                    attribution.Origin == AcceptanceTestFailureOrigin.Introduced &&
                    attribution.CandidateRerun?.Outcome == "Failed") == true;
                var confirmedLaneFailure = confirmedLaneFailures.SingleOrDefault(failure => failure.TestIdentity == identity);
                var baselineAttributions = check.FailingTestAttributions?.Where(attribution =>
                    attribution.TestIdentity == identity).ToArray() ?? [];
                var notExecutedReruns = check.FailingTestAttributions?
                    .Where(attribution =>
                        attribution.TestIdentity.Equals(identity, StringComparison.Ordinal) &&
                        attribution.Origin == AcceptanceTestFailureOrigin.Introduced &&
                        attribution.CandidateRerun?.Outcome == "NotExecuted")
                    .Select(attribution => attribution.CandidateRerun!)
                    .ToArray() ?? [];
                var rerunInfrastructureSignature = notExecutedReruns
                    .Select(rerun => ApparatusInfrastructureSignatures.Match(rerun.Error))
                    .FirstOrDefault(match => match is not null);
                failingTests.Add(new ApparatusRedFailingTest(
                    check.Name,
                    identity,
                    signature,
                    sourcePaths,
                    sourcePaths.Any(path => normalizedChangedPaths.Contains(
                        NormalizePath(path),
                        StringComparer.OrdinalIgnoreCase)),
                    HasCrossGoalOccurrence: false,
                    CandidateRerunPassed: rerunPassed,
                    CandidateRerunFailed: rerunFailed || confirmedLaneFailure is not null,
                    FailureMessage: message,
                    MessageFingerprint: messageFingerprint,
                    ReferencedChangedTypes: CandidateChangedTypeReferenceReader.MatchReferencedTypes(
                        sourceRoot, sourcePaths, declaredChangedTypes.Value, sourceRequest),
                    CandidateRerunNotExecuted: notExecutedReruns.Length > 0,
                    CandidateRerunInfrastructureSignature: rerunInfrastructureSignature,
                    ConfirmedLaneFailure: confirmedLaneFailure,
                    BaselineAttribution: baselineAttributions.Length == 1 ? baselineAttributions[0] : null,
                    ReadsRepositorySources: readsRepositorySources));
            }
        }

        var recordedAt = _utcNow();
        RecordCompletion(goal, acceptance, failingTests
                .Select(failingTest => new AcceptanceFailingTestIndexRecord(
                    AcceptanceFailingTestIndex.ContractVersion,
                    AcceptanceFailingTestIndexKinds.GateFailure,
                    goal.Id.Value,
                    recordedAt,
                    CandidateSha: acceptance.BranchHeadSha,
                    CheckName: failingTest.CheckName,
                    TestIdentity: failingTest.TestIdentity,
                    ExceptionSignature: failingTest.ExceptionSignature,
                    ResolvedSourcePath: failingTest.ResolvedSourcePaths.FirstOrDefault(),
                    InsideChangedPaths: failingTest.InsideChangedPaths,
                    EvidenceKind: failingTest.CandidateRerunPassed
                        ? ApparatusRedClassifier.CandidateRerunEvidenceKind
                        : failingTest.CandidateRerunNotExecuted &&
                            !string.IsNullOrWhiteSpace(failingTest.CandidateRerunInfrastructureSignature)
                            ? ApparatusRedClassifier.CandidateRerunNotExecutedEvidenceKind
                            : null,
                    MessageFingerprint: failingTest.MessageFingerprint,
                    GateAttemptId: acceptance.AttemptId))
                .ToArray(),
            recordedAt);

        var candidateChangeEvidenceComplete = normalizedChangedPaths.Length > 0 && failureReceiptsMatch && failingTests.Count > 0 &&
            failingTests.All(test => test.CandidateRerunPassed && test.ResolvedSourcePaths.Count > 0) &&
            failingTests.SelectMany(test => test.ResolvedSourcePaths)
                .Concat(normalizedChangedPaths.Where(path => path.StartsWith("src/", StringComparison.OrdinalIgnoreCase) &&
                    path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .All(path => HasReadableSource(sourceRequest, path));
        return new ApparatusRedGateReading(
            normalizedChangedPaths,
            failingTests,
            everyCheckHasIdentities,
            acceptance.FailedChecks is { Count: > 0 } failedChecks
                ? failedChecks
                : acceptance.RequiredUnmetCriteria.Select(check => check.Name).ToArray(),
            explainedByRerun,
            cleanupChecks.Values.Select(AcceptanceAssemblyCleanupEvidence.AttachCleanupCause).ToArray(),
            sourceRequest.EnumerationCount,
            sourceRequest.ReadCount,
            candidateChangeEvidenceComplete);
    }

    private static bool HasReadableSource(AcceptanceTestSourceResolver.Request request, string path)
    {
        try
        {
            return request.ReadSyntax(path) is { ContainsDiagnostics: false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private void RecordCompletion(
        Goal goal, AcceptanceVerificationSummary acceptance,
        IReadOnlyList<AcceptanceFailingTestIndexRecord> failureRows, DateTimeOffset recordedAt) =>
        _index.Append(string.IsNullOrWhiteSpace(acceptance.AttemptId) ? failureRows :
            [.. failureRows, new(AcceptanceFailingTestIndex.ContractVersion,
                AcceptanceFailingTestIndexKinds.GateCompleted, goal.Id.Value, recordedAt,
                CandidateSha: acceptance.BranchHeadSha, GateAttemptId: acceptance.AttemptId,
                CandidateRerunPassedTests: failureRows
                    .Where(row => row.EvidenceKind == ApparatusRedClassifier.CandidateRerunEvidenceKind)
                    .Select(row => row.TestIdentity!).Distinct(StringComparer.Ordinal).ToArray())], recordedAt);

    private static bool IdentityMatches(string? trxTestName, string identity)
    {
        if (string.IsNullOrWhiteSpace(trxTestName))
        {
            return false;
        }

        return trxTestName.Equals(identity, StringComparison.Ordinal) ||
            trxTestName.EndsWith('.' + identity, StringComparison.Ordinal) ||
            identity.EndsWith('.' + trxTestName, StringComparison.Ordinal);
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('.', '/');
}
