using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record MergeTrainFlakeLanding(
    string ReceiptId,
    string IdentityValue,
    DateTimeOffset CompletedAt,
    string CensusGoalId,
    MergeTrainGateOutcome RawOutcome,
    int? RawExitCode,
    IReadOnlyList<string> RawFailedChecks,
    IReadOnlyList<MergeTrainFailedCheckEvidence> RawFailedCheckEvidence,
    IReadOnlyList<string> TestIdentities,
    string TrainGateAttemptId,
    string VerifierAttemptId,
    string CandidateSha,
    string MainSha,
    string MergeBaseSha)
{
    internal string OutcomeDescription =>
        new AcceptanceFlakeLandingDecision.Land(TrainGateAttemptId, CandidateSha, TestIdentities).OutcomeDescription;
}

internal sealed record MergeTrainFlakeLandingContext(
    AcceptanceFailingTestIndex Index,
    Goal CensusGoal,
    Action<Goal, AcceptanceVerificationSummary, AcceptanceFlakeLandingDecision.Refuse>? Stabilize = null)
{
    internal static MergeTrainFlakeLandingContext? CreateForConductor(AcceptanceFailingTestIndex? index,
        Goal censusGoal, Func<RecurringUnrelatedTestDisposition?> getHandler) =>
        index is null ? null : new(index, censusGoal, (goal, summary, refusal) =>
            RecurringUnrelatedTestDisposition.TryFileStabilization(getHandler, goal, summary, refusal));
}

internal static class MergeTrainFlakeLandingPolicy
{
    private const string ArtifactSuffix = ".flake-landing.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static MergeTrainFlakeLanding? TryAccept(
        MergeTrainReceipt raw, AcceptanceVerificationResult verification, AcceptanceAttemptIdentity owner,
        string workspacePath, IReadOnlyList<string> changedFiles, MergeTrainFlakeLandingContext context,
        Func<DateTimeOffset> utcNow)
    {
        if (string.IsNullOrWhiteSpace(raw.GateAttemptId) || string.IsNullOrWhiteSpace(owner.AttemptId) ||
            owner.GoalId != context.CensusGoal.Id.Value || owner.GoalId != raw.Identity.Members[0].GoalId.Value ||
            owner.MainSha != raw.Identity.ObservedMainRevision || owner.CandidateTreeSha != raw.Identity.TrainTreeRevision ||
            !IsCommitSha(owner.VerifyingCommitSha) || !IsCommitSha(owner.MainSha) ||
            verification.AttemptId is { } verifierAttempt && verifierAttempt != owner.AttemptId)
            return null;

        var summary = AcceptanceVerificationSummary.FromVerification(
            verification, verification.Checks?.Where(check => !check.Passed).ToArray() ?? [], raw.FailedChecks,
            owner.VerifyingCommitSha, owner.MainSha, raw.GateTestResultPaths, null, null)
            with { AttemptId = owner.AttemptId };
        if (summary.RequiredUnmetCriteria.Any(check => check.TestResultIsExplicitCrossAttemptReuse ||
                check.TestResultAttemptId is { } checkAttempt && checkAttempt != owner.AttemptId) ||
            summary.SoloFailureReceipt is { } proof && proof.CandidateTreeSha != owner.CandidateTreeSha)
            return null;

        // The verifier attempt identifies a completion, including when a smaller train
        // runs a second gate under the same train attempt.
        var gate = new ApparatusRedGate(context.Index, _ => workspacePath, utcNow);
        var reading = gate.RecordGateCompletion(context.CensusGoal, summary, new(() => changedFiles));
        if (verification.Skipped || raw.GateExitCode is null or 0 ||
            raw.Outcome is not (MergeTrainGateOutcome.Failed or MergeTrainGateOutcome.InfrastructureFailure) ||
            !AcceptanceCohortGateEvidence.HasCoherentTrxEvidence(raw.GateTestResultPaths) ||
            !HasMatchingFailures(raw, summary))
            return null;

        return Decide(raw, context.CensusGoal.Id.Value, summary, reading, context.Index.Read(),
            context.Stabilize is { } stabilize ? refusal => stabilize(context.CensusGoal, summary, refusal) : null);
    }

    internal static MergeTrainFlakeLanding? Decide(
        MergeTrainReceipt raw, string goalId, AcceptanceVerificationSummary summary,
        ApparatusRedGateReading? reading, IReadOnlyList<AcceptanceFailingTestIndexRecord> census,
        Action<AcceptanceFlakeLandingDecision.Refuse>? onStabilizationRefusal = null)
    {
        var decision = AcceptanceFlakeLandingPolicy.Evaluate(goalId, summary, reading, census);
        if (decision is not AcceptanceFlakeLandingDecision.Land land)
        {
            if (decision is AcceptanceFlakeLandingDecision.Refuse { StabilizationCandidates.Count: > 0 } refusal)
                onStabilizationRefusal?.Invoke(refusal);
            return null;
        }

        // Materialization rebases every member onto the observed main. A different
        // baseline would belong to a different train or a main that moved during the gate.
        var baseline = AcceptanceFlakeLandingPolicy.ReadMergeBase(reading!.FailingTests[0].BaselineAttribution);
        return baseline is not null && baseline == raw.Identity.ObservedMainRevision
            ? new(raw.ReceiptId, raw.Identity.Value, raw.CompletedAt, goalId, raw.Outcome, raw.GateExitCode,
                raw.FailedChecks, raw.FailedCheckEvidence ?? [], land.TestIdentities, raw.GateAttemptId!,
                land.AttemptId, land.CandidateSha, raw.Identity.ObservedMainRevision, baseline)
            : null;
    }

    private static bool HasMatchingFailures(MergeTrainReceipt raw, AcceptanceVerificationSummary summary)
    {
        var checkEvidence = raw.FailedCheckEvidence ?? [];
        var checks = summary.RequiredUnmetCriteria;
        if (checkEvidence.Count == 0 || checkEvidence.Count != checks.Count)
            return false;

        for (var i = 0; i < checks.Count; i++)
        {
            var evidence = checkEvidence[i];
            if (!evidence.ExplainedByFatalTrx || evidence.CheckName != checks[i].Name ||
                !evidence.FatalTestIdentities.ToHashSet(StringComparer.Ordinal).SetEquals(
                    (checks[i].FailingTestIdentities ?? []).Select(AcceptanceTrxTestIdentityResolver.NormalizeSelector)))
                return false;
        }

        var checkPaths = checks.SelectMany(check => check.TestResultPaths ?? [])
            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return raw.GateTestResultPaths.All(path => checkPaths.Contains(path) ||
            AcceptanceTrxFailureReader.Read(path) is
                { Status: AcceptanceTrxReadStatus.Readable, Failures.Count: 0 });
    }

    internal static void Write(MergeTrainReceipt receipt, MergeTrainFlakeLanding exemption)
    {
        var path = SidecarPath(receipt) ?? throw new InvalidOperationException("Missing train gate artifact path.");
        AtomicFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(exemption, JsonOptions), flushToDisk: true);
    }

    internal static MergeTrainFlakeLanding? TryRead(MergeTrainReceipt receipt) =>
        TryReadForCensus(receipt, out var exemption) ? exemption : null;

    private static bool TryReadForCensus(MergeTrainReceipt receipt, out MergeTrainFlakeLanding? exemption)
    {
        exemption = null;
        if (receipt is not { Outcome: MergeTrainGateOutcome.Passed, ValidForLanding: true, GateExitCode: 0 })
            return true;

        var requiresSidecar = receipt is { FailedChecks.Count: 0, FailedCheckEvidence.Count: > 0 };
        if (SidecarPath(receipt) is not { } path)
            return !requiresSidecar;
        try
        {
            var recorded = JsonSerializer.Deserialize<MergeTrainFlakeLanding>(File.ReadAllBytes(path), JsonOptions);
            if (recorded is not { TestIdentities.Count: > 0 } ||
                recorded.TestIdentities.Any(string.IsNullOrWhiteSpace) ||
                recorded.ReceiptId != receipt.ReceiptId || recorded.IdentityValue != receipt.Identity.Value ||
                recorded.CompletedAt != receipt.CompletedAt || recorded.TrainGateAttemptId != receipt.GateAttemptId ||
                recorded.CensusGoalId != receipt.Identity.Members[0].GoalId.Value ||
                recorded.MainSha != receipt.Identity.ObservedMainRevision || recorded.MergeBaseSha != recorded.MainSha)
                return false;

            exemption = recorded;
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return !requiresSidecar;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal static bool TryRecordLanded(
        MergeTrainReceipt receipt, AcceptanceFailingTestIndex? index, Func<DateTimeOffset> utcNow,
        out MergeTrainFlakeLanding? exemption)
    {
        if (!TryReadForCensus(receipt, out exemption))
            return false;
        if (exemption is null)
            return true;

        var now = utcNow();
        var accepted = exemption;
        var rows = accepted.TestIdentities.Select(identity => new AcceptanceFailingTestIndexRecord(
            AcceptanceFailingTestIndex.ContractVersion, AcceptanceFailingTestIndexKinds.FlakeLanded,
            accepted.CensusGoalId, now, CandidateSha: accepted.CandidateSha, TestIdentity: identity,
            GateAttemptId: accepted.TrainGateAttemptId)).ToArray();
        return index?.TryAppend(rows, now) == true;
    }

    internal static string? SidecarPath(MergeTrainReceipt receipt) =>
        receipt.GateLanePlanPath is { } path && path.EndsWith(AcceptanceGateLanePlan.ArtifactSuffix, StringComparison.Ordinal)
            ? path[..^AcceptanceGateLanePlan.ArtifactSuffix.Length] + ArtifactSuffix : null;

    private static bool IsCommitSha(string sha) => sha.Length == 40 && sha.All(char.IsAsciiHexDigit);
}
