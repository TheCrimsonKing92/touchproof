using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;
using ReuseRefusal = Mcg.AgentOrchestrator.App.Orchestration.RetainedFailedEvidenceReuseRefusal;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Reads execution-owner attestations only. Missing legacy attestations grant no reuse authority.
internal static class RetainedFailedFocusedEvidenceReader
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static (ConductorParallelAcceptanceCandidate Candidate, ConductorFocusedEvidenceRequestContext Context)
        CreatePreReviewRequest(Goal goal, PreReviewEvidenceContext context, ConductorAutonomyPolicy policy,
            Func<Goal, AcceptanceGateEngineSettings> getSettings)
    {
        string? basis;
        try
        {
            basis = ConductorDriver.BuildFindingEvidenceExecutionBasisIdentity(getSettings(goal));
        }
        catch (Exception)
        {
            // Unavailable settings cannot establish reuse authority. Execution retains its failure path.
            basis = null;
        }
        const string fingerprint = PreReviewEvidenceReceipts.FindingRoundFingerprint;
        return (ConductorParallelAcceptanceCandidate.Create(goal, 0, [], context.CandidateSha, null),
            new(fingerprint, ConductorDriver.CreateFindingEvidenceBatchId(
                context.CandidateSha!, fingerprint, policy.Name, context.FocusedRequest!), [], ExecutionBasisIdentity: basis));
    }

    internal static bool HasRecordedRedReceipt(ConductorParallelAcceptanceAttempt attempt,
        PreReviewEvidenceReceipt? receipt, string goalId, PreReviewEvidenceContext context) =>
        attempt.ReconciledAt is not null && receipt is { Disposition: PreReviewEvidenceDisposition.Red } &&
        receipt.MatchesCurrentCandidate(goalId, context.CandidateSha!, context.SelectedFocusedTests);

    internal static ConductorParallelAcceptanceAttemptDecision? TryRead(
        ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate,
        string dispatchKind,
        string? request,
        ConductorFocusedEvidenceRequestContext? context,
        out RetainedFailedEvidenceReuseRefusal refusal)
    {
        if (attempt.Kind != ConductorParallelAcceptanceAttemptCoordinator.PreReviewEvidenceDispatchKind ||
            dispatchKind != attempt.Kind)
            return Refuse(ReuseRefusal.KindMismatch, out refusal);
        if (attempt.ReconciledAt is null)
            return Refuse(ReuseRefusal.NotReconciled, out refusal);
        if (attempt.CompletedAt is null)
            return Refuse(ReuseRefusal.NotCompleted, out refusal);
        if (attempt.Outcome != ConductorParallelAcceptanceAttemptOutcome.Failed)
            return Refuse(ReuseRefusal.OutcomeNotFailed, out refusal);
        if (attempt.SupersededBy is not null)
            return Refuse(ReuseRefusal.Superseded, out refusal);
        if (attempt.RegateRequestedAt is not null)
            return Refuse(ReuseRefusal.RegateRequested, out refusal);
        if (attempt.InvalidatedAt is not null)
            return Refuse(ReuseRefusal.Invalidated, out refusal);
        if (context is null)
            return Refuse(ReuseRefusal.NoRequestContext, out refusal);
        if (string.IsNullOrWhiteSpace(attempt.FocusedExecutionBasisIdentity) ||
            string.IsNullOrWhiteSpace(context.ExecutionBasisIdentity))
            return Refuse(ReuseRefusal.ExecutionBasisMissing, out refusal);
        if (!string.Equals(attempt.FocusedExecutionBasisIdentity, context.ExecutionBasisIdentity, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.ExecutionBasisChanged, out refusal);
        if (!string.Equals(attempt.CandidateKey, candidate.CandidateKey, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.CandidateChanged, out refusal);
        if (!string.Equals(attempt.FocusedEvidenceRequest, request, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.RequestChanged, out refusal);
        if (attempt.FocusedEvidenceNegativeControl != context.NegativeControl)
            return Refuse(ReuseRefusal.NegativeControlChanged, out refusal);
        if (!FindingEvidenceRevertPaths.SamePaths(attempt.FocusedEvidenceRevertPaths, context.RevertPaths))
            return Refuse(ReuseRefusal.RevertPathsChanged, out refusal);
        if (!FindingEvidenceMutation.Same(attempt.FocusedEvidenceMutation, context.Mutation))
            return Refuse(ReuseRefusal.MutationChanged, out refusal);
        if (!string.Equals(attempt.FocusedEvidenceRepository, context.RepositoryTarget?.Key, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.RepositoryChanged, out refusal);
        if (!string.Equals(attempt.FindingRoundFingerprint, context.FindingRoundFingerprint, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.FindingRoundChanged, out refusal);
        if (!string.Equals(attempt.FocusedEvidenceBatchId, context.BatchId, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.BatchChanged, out refusal);
        if (attempt.OriginalFocusedReceipt is not { Accepted: true, Passed: false } receipt)
            return Refuse(ReuseRefusal.NoRetainedRedReceipt, out refusal);
        if (!string.Equals(receipt.CandidateSha, attempt.BranchHeadSha, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.ReceiptHeadMismatch, out refusal);
        if (!string.Equals(receipt.ExecutionBasisIdentity, context.ExecutionBasisIdentity, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.ExecutionBasisChanged, out refusal);
        if (!string.Equals(receipt.FindingRoundFingerprint, context.FindingRoundFingerprint, StringComparison.Ordinal))
            return Refuse(ReuseRefusal.FindingRoundChanged, out refusal);
        if (string.IsNullOrWhiteSpace(attempt.ReplayResultFingerprint))
            return Refuse(ReuseRefusal.ReplayFingerprintMissing, out refusal);

        try
        {
            var artifact = JsonSerializer.Deserialize<ConductorParallelAcceptanceRunArtifact>(
                File.ReadAllText(attempt.ResultPath), JsonOptions);
            if (artifact is not { Kind: "focused-evidence", FocusedEvidence: { Accepted: true, Passed: false } evidence } ||
                !string.Equals(artifact.BranchHeadSha, attempt.BranchHeadSha, StringComparison.Ordinal) ||
                !string.Equals(evidence.Request, request, StringComparison.Ordinal) ||
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(artifact, JsonOptions)))) !=
                    attempt.ReplayResultFingerprint)
                return Refuse(ReuseRefusal.ArtifactUnreadable, out refusal);

            var priorClass = PreReviewEvidenceRelaunchProvenance.Classify(attempt, evidence, terminalWithoutRun: false);
            if (priorClass is PreReviewEvidencePriorResultClass.ApparatusFailure or PreReviewEvidencePriorResultClass.Timeout ||
                evidence.Checks?.Any(check => check is { Passed: false, Name: { } name } &&
                    ConductorDriver.IsBlockingTimeoutCheck(name)) == true)
                return Refuse(ReuseRefusal.ApparatusOrTimeout, out refusal);
            if (priorClass != PreReviewEvidencePriorResultClass.TestFailure)
                return Refuse(ReuseRefusal.NotTestFailure, out refusal);
            if (evidence.RevertPathsRejection is not null ||
                (evidence.Arms ?? []).Any(arm => arm?.RevertPathsRejection is not null))
                return Refuse(ReuseRefusal.RevertPathsRejected, out refusal);
            if ((evidence.Arms ?? []).Any(arm => arm?.Disposition is
                    FindingEvidenceArmDisposition.ApparatusFailure or FindingEvidenceArmDisposition.Inconclusive) ||
                (receipt.Arms ?? []).Any(arm => arm?.Disposition is
                    FindingEvidenceArmDisposition.ApparatusFailure or FindingEvidenceArmDisposition.Inconclusive))
                return Refuse(ReuseRefusal.ApparatusOrTimeout, out refusal);
            if ((evidence.Arms ?? []).Any(arm => arm is not { Accepted: true }) ||
                (receipt.Arms ?? []).Any(arm => arm is not { Accepted: true }))
                return Refuse(ReuseRefusal.RetainedEvidenceMismatch, out refusal);

            var arm = receipt.Arms?.SingleOrDefault(value => value.Arm == FindingEvidenceArm.Candidate);
            if (arm is not { Accepted: true, Passed: false, Disposition: FindingEvidenceArmDisposition.Red,
                    ExecutedTestCount: > 0, FailingTestIdentities.Count: > 0, TestResultPaths.Count: > 0 })
                return Refuse(ReuseRefusal.CandidateArmNotRed, out refusal);
            if (evidence.Checks.Count == 0 || evidence.Checks.Any(check => check.ExecutedTestCount is null) ||
                evidence.Checks.Sum(check => check.ExecutedTestCount!.Value) != arm.ExecutedTestCount ||
                !arm.FailingTestIdentities.ToHashSet(StringComparer.Ordinal)
                    .SetEquals(ConductorDriver.ExtractFailingTestIdentities(evidence.Checks)) ||
                !SamePaths(arm.TestResultPaths, evidence.Checks.SelectMany(check => check.TestResultPaths ?? [])) ||
                !SamePaths(attempt.TestResultPaths ?? [], arm.TestResultPaths))
                return Refuse(ReuseRefusal.RetainedEvidenceMismatch, out refusal);

            var selections = (request ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SelectMany(ConductorDriver.ParseDispositionSelections).ToArray();
            var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var selection in FindingEvidenceRoundPlanner.ExpandSelections(selections))
            {
                if (!FindingEvidenceFilterSyntax.TryGetExpandableClass(selection.TestClass, out var testClass, out _))
                    return Refuse(ReuseRefusal.SelectionNotExpandable, out refusal);
                classes.Add(testClass);
            }
            if (!HasRetainedRedCoverage(arm, receipt.Arms!, classes))
                return Refuse(ReuseRefusal.RetainedCoverageMismatch, out refusal);

            refusal = ReuseRefusal.None;
            return ConductorParallelAcceptanceAttemptDecision.Completed(attempt,
                ConductorParallelAcceptanceRunResult.Focused(candidate, evidence));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                   InvalidDataException or ArgumentException or InvalidOperationException or
                                   NotSupportedException or OverflowException or System.Xml.XmlException)
        {
            return Refuse(ReuseRefusal.ArtifactUnreadable, out refusal);
        }
    }

    private static ConductorParallelAcceptanceAttemptDecision? Refuse(ReuseRefusal reason, out ReuseRefusal refusal)
    {
        refusal = reason;
        return null;
    }

    private static bool SamePaths(IEnumerable<string> left, IEnumerable<string> right) =>
        left.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(right.Select(Path.GetFullPath));

    private static bool HasRetainedRedCoverage(FindingEvidenceArmReceipt arm,
        IReadOnlyList<FindingEvidenceArmReceipt> arms, IReadOnlyCollection<string> classes)
    {
        // Keep retained files read-locked while the existing coverage and identity readers inspect them.
        var locks = new List<FileStream>();
        try
        {
            foreach (var retainedArm in arms)
            {
                if (retainedArm.TestResultPaths is not { Count: > 0 } paths ||
                    retainedArm.ReceiptArtifacts is not { Count: > 0 } artifacts) return false;
                var trx = artifacts.Where(value => value.Kind == "trx").ToArray();
                if (trx.Length != paths.Count || !SamePaths(paths, trx.Select(value => value.Path))) return false;
                foreach (var artifact in trx)
                {
                    var stream = File.Open(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    locks.Add(stream);
                    if (artifact.Length <= 0 || stream.Length != artifact.Length ||
                        Convert.ToHexStringLower(SHA256.HashData(stream)) != artifact.Sha256) return false;
                }
            }
            if (!FindingEvidenceTrxCoverage.HasContentBoundRedTrxCoverage(arm, classes)) return false;
            var failures = arm.TestResultPaths!.Select(AcceptanceTrxFailureReader.Read).ToArray();
            return failures.All(result => result.Status == AcceptanceTrxReadStatus.Readable) &&
                arm.FailingTestIdentities!.ToHashSet(StringComparer.Ordinal).SetEquals(failures
                    .SelectMany(result => result.Failures)
                    .Where(failure => failure.Outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase))
                    .Select(failure => failure.TestName));
        }
        finally
        {
            foreach (var stream in locks) stream.Dispose();
        }
    }
}

internal enum RetainedFailedEvidenceReuseRefusal
{
    None,
    KindMismatch,
    NotReconciled,
    NotCompleted,
    OutcomeNotFailed,
    Superseded,
    RegateRequested,
    Invalidated,
    NoRequestContext,
    ExecutionBasisMissing,
    ExecutionBasisChanged,
    CandidateChanged,
    RequestChanged,
    NegativeControlChanged,
    RevertPathsChanged,
    MutationChanged,
    RepositoryChanged,
    FindingRoundChanged,
    BatchChanged,
    NoRetainedRedReceipt,
    ReceiptHeadMismatch,
    ReplayFingerprintMissing,
    ArtifactUnreadable,
    ApparatusOrTimeout,
    NotTestFailure,
    RevertPathsRejected,
    CandidateArmNotRed,
    RetainedEvidenceMismatch,
    SelectionNotExpandable,
    RetainedCoverageMismatch,
}

internal static class RetainedFailedEvidenceReuseRefusalWireValues
{
    internal static string ToWireValue(this ReuseRefusal refusal) => refusal switch
    {
        ReuseRefusal.None => "none",
        ReuseRefusal.KindMismatch => "kind-mismatch",
        ReuseRefusal.NotReconciled => "not-reconciled",
        ReuseRefusal.NotCompleted => "not-completed",
        ReuseRefusal.OutcomeNotFailed => "outcome-not-failed",
        ReuseRefusal.Superseded => "superseded",
        ReuseRefusal.RegateRequested => "regate-requested",
        ReuseRefusal.Invalidated => "invalidated",
        ReuseRefusal.NoRequestContext => "no-request-context",
        ReuseRefusal.ExecutionBasisMissing => "execution-basis-missing",
        ReuseRefusal.ExecutionBasisChanged => "execution-basis-changed",
        ReuseRefusal.CandidateChanged => "candidate-changed",
        ReuseRefusal.RequestChanged => "request-changed",
        ReuseRefusal.NegativeControlChanged => "negative-control-changed",
        ReuseRefusal.RevertPathsChanged => "revert-paths-changed",
        ReuseRefusal.MutationChanged => "mutation-changed",
        ReuseRefusal.RepositoryChanged => "repository-changed",
        ReuseRefusal.FindingRoundChanged => "finding-round-changed",
        ReuseRefusal.BatchChanged => "batch-changed",
        ReuseRefusal.NoRetainedRedReceipt => "no-retained-red-receipt",
        ReuseRefusal.ReceiptHeadMismatch => "receipt-head-mismatch",
        ReuseRefusal.ReplayFingerprintMissing => "replay-fingerprint-missing",
        ReuseRefusal.ArtifactUnreadable => "artifact-unreadable",
        ReuseRefusal.ApparatusOrTimeout => "apparatus-or-timeout",
        ReuseRefusal.NotTestFailure => "not-test-failure",
        ReuseRefusal.RevertPathsRejected => "revert-paths-rejected",
        ReuseRefusal.CandidateArmNotRed => "candidate-arm-not-red",
        ReuseRefusal.RetainedEvidenceMismatch => "retained-evidence-mismatch",
        ReuseRefusal.SelectionNotExpandable => "selection-not-expandable",
        ReuseRefusal.RetainedCoverageMismatch => "retained-coverage-mismatch",
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null)
    };
}
