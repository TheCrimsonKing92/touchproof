using System.Text.Json;
using System.Xml;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Core.Conductor;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum PassedReceiptReplayPairPolicy { Exact, MainAdvanceCarry, BranchOnly }

internal enum PassedReceiptReplayPredicate
{
    ReceiptState,
    ReplayContextFingerprint,
    BranchHead,
    MainHead,
    ScopePaths,
    ResultFileAvailable,
    ResultIntegrityHash,
    AcceptedArtifactHeads,
    TrxReceipt,
    OutstandingFullGateObligation
}

internal sealed record PassedReceiptReplayVerdict
{
    internal sealed record Rejection(PassedReceiptReplayPredicate Predicate, string Expected, string Actual,
        string? Path = null);

    private PassedReceiptReplayVerdict(ConductorParallelAcceptanceRunResult? run, Rejection? failure,
        Rejection? pendingGateEvidence = null)
    {
        Run = run;
        Failure = failure;
        PendingGateEvidence = pendingGateEvidence;
    }

    internal ConductorParallelAcceptanceRunResult? Run { get; }
    internal Rejection? Failure { get; }
    internal Rejection? PendingGateEvidence { get; }
    internal bool Replayable => Failure is null;

    internal static bool IsPassedReconciled(ConductorParallelAcceptanceAttempt? attempt) =>
        attempt is { Outcome: ConductorParallelAcceptanceAttemptOutcome.Passed, ReconciledAt: not null };

    internal static bool IsGateReceipt(ConductorParallelAcceptanceAttempt? attempt) =>
        IsPassedReconciled(attempt) && attempt!.Kind == ConductorParallelAcceptanceAttemptCoordinator.GateDispatchKind;

    internal static bool HasReplayProof(ConductorParallelAcceptanceAttempt attempt, Goal goal) =>
        CheckState(attempt, goal) is null && CheckContext(attempt, goal) is null &&
        !string.IsNullOrWhiteSpace(attempt.BranchHeadSha) && !string.IsNullOrWhiteSpace(attempt.MainHeadSha);

    internal static PassedReceiptReplayVerdict IncompatibleDispatch(string kind) =>
        Rejected(new(PassedReceiptReplayPredicate.ReceiptState, "unfocused gate dispatch", kind));

    internal static PassedReceiptReplayVerdict Rejected(Rejection failure) => new(null, failure);

    internal static PassedReceiptReplayVerdict Evaluate(
        ConductorParallelAcceptanceAttempt attempt, ConductorParallelAcceptanceCandidate candidate,
        PassedReceiptReplayPairPolicy pairPolicy, string resultPath, Func<string, string> readResultText,
        Func<string, string> hashResult, JsonSerializerOptions jsonOptions, Func<bool> matchesUnfocusedRequest,
        Func<bool>? carryWasRefused = null)
    {
        var historical = pairPolicy == PassedReceiptReplayPairPolicy.BranchOnly;
        var exact = pairPolicy == PassedReceiptReplayPairPolicy.Exact;
        if (CheckState(attempt, candidate.Goal) is { } stateFailure)
            return Rejected(stateFailure);
        if (exact && !matchesUnfocusedRequest())
            return Rejected(new(PassedReceiptReplayPredicate.ReceiptState, "unfocused gate receipt", "focused request metadata"));
        if (CheckContext(attempt, candidate.Goal) is { } contextFailure)
            return Rejected(contextFailure);

        // Carry and historical reads compare SHAs. Exact admission and reconciliation
        // preserve the ordinal comparison of the dispatch candidate key.
        CriterionEvidenceObligation[] outstanding = historical ? [] : BlockingObligations(attempt, candidate.Goal);
        var requiresExactPair = exact || outstanding.Length != 0;
        var exactPairMatches = requiresExactPair &&
            !string.IsNullOrWhiteSpace(candidate.BranchHeadSha) && !string.IsNullOrWhiteSpace(candidate.MainHeadSha) &&
            string.Equals(attempt.CandidateKey, candidate.CandidateKey, StringComparison.Ordinal);
        var comparison = requiresExactPair ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var sameBranch = exactPairMatches || string.Equals(attempt.BranchHeadSha, candidate.BranchHeadSha, comparison);
        var sameMain = exactPairMatches || string.Equals(attempt.MainHeadSha, candidate.MainHeadSha, comparison);
        var canCarry = !exact && !historical && !sameMain && outstanding.Length == 0 &&
            carryWasRefused?.Invoke() != true;

        if (string.IsNullOrWhiteSpace(attempt.BranchHeadSha) || (!sameBranch && !canCarry))
            return Rejected(new(PassedReceiptReplayPredicate.BranchHead, Value(candidate.BranchHeadSha), Value(attempt.BranchHeadSha)));
        if (string.IsNullOrWhiteSpace(attempt.MainHeadSha) || (!historical && !sameMain && !canCarry))
            return Rejected(new(PassedReceiptReplayPredicate.MainHead, Value(candidate.MainHeadSha), Value(attempt.MainHeadSha)));

        if (attempt.ScopePaths is not { } scopes || !scopes.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(
                candidate.ScopePaths.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            return Rejected(new(PassedReceiptReplayPredicate.ScopePaths, Paths(candidate.ScopePaths), Paths(attempt.ScopePaths)));

        var run = ReadPassedReplayRun(attempt, candidate, scopes, resultPath, readResultText, hashResult, jsonOptions);
        if (!run.Replayable)
            return run;

        // Ordinary receipt replay uses content-bound proof. A historical pass or a
        // binding repair also requires the retained execution evidence.
        if ((historical || outstanding.Length != 0) &&
            CheckPassingReplayTestEvidence(attempt, run.Run!.Acceptance!) is { } trxFailure)
            return Rejected(trxFailure);

        if (outstanding.Length == 0)
            return run;

        if (!exact && !matchesUnfocusedRequest())
            return Rejected(new(PassedReceiptReplayPredicate.OutstandingFullGateObligation,
                "unfocused gate receipt for reconciliation", "focused request metadata"));

        var nonReconcilable = outstanding.FirstOrDefault(item =>
            !item.IsLandingPrerequisite || item.Owner != CriterionEvidenceOwner.Acceptance ||
            item.State != CriterionEvidenceState.Pending || item.RequiredScope != CriterionEvidenceScopes.FullAcceptanceGate ||
            !string.Equals(item.ExpectedCandidateSha, attempt.BranchHeadSha, StringComparison.OrdinalIgnoreCase));
        return nonReconcilable is not null
            ? Rejected(DescribeOutstanding(nonReconcilable, $"Pending Acceptance gate evidence bound to {attempt.BranchHeadSha}"))
            : new(run.Run, null, DescribeOutstanding(outstanding[0], "reconciled full-gate evidence"));
    }

    internal static Rejection? CheckAfterReconciliation(ConductorParallelAcceptanceAttempt attempt, Goal goal) =>
        CheckState(attempt, goal) ?? CheckContext(attempt, goal) ??
        (BlockingObligations(attempt, goal).FirstOrDefault() is { } pending
            ? DescribeOutstanding(pending, "reconciled full-gate evidence")
            : null);

    private static Rejection? CheckState(ConductorParallelAcceptanceAttempt attempt, Goal goal) =>
        IsGateReceipt(attempt) && attempt.GoalId == goal.Id.Value && attempt.SupersededBy is null &&
        attempt.InvalidatedAt is null && attempt.RegateRequestedAt is null && attempt.ReplayLandedAt is null
            ? null
            : new(PassedReceiptReplayPredicate.ReceiptState,
                $"goal={goal.Id.Value} gate Passed reconciled current",
                $"goal={attempt.GoalId} {attempt.Kind} {attempt.Outcome} reconciled={attempt.ReconciledAt:O} " +
                $"supersededBy={attempt.SupersededBy} invalidated={attempt.InvalidatedAt:O} " +
                $"regate={attempt.RegateRequestedAt:O} landed={attempt.ReplayLandedAt:O}");

    private static Rejection? CheckContext(ConductorParallelAcceptanceAttempt attempt, Goal goal)
    {
        var expected = ConductorParallelAcceptanceAttemptCoordinator.BuildReplayContextFingerprint(goal);
        return attempt.ReplayContextFingerprint is not null && attempt.ReplayContextFingerprint == expected
            ? null : new(PassedReceiptReplayPredicate.ReplayContextFingerprint, Value(expected), Value(attempt.ReplayContextFingerprint));
    }

    private static CriterionEvidenceObligation[] BlockingObligations(ConductorParallelAcceptanceAttempt attempt, Goal goal) =>
        goal.GetOutstandingCriterionEvidenceObligations(attempt.BranchHeadSha).Where(item =>
            item.Owner is not (CriterionEvidenceOwner.Operator or CriterionEvidenceOwner.Worker) ||
            item.RequiredScope == CriterionEvidenceScopes.FullAcceptanceGate).ToArray();

    private static Rejection DescribeOutstanding(CriterionEvidenceObligation item, string expected) =>
        new(PassedReceiptReplayPredicate.OutstandingFullGateObligation, expected,
            $"id={item.Id} owner={item.Owner} state={item.State} scope={item.RequiredScope} candidate={Value(item.ExpectedCandidateSha)}");

    private static PassedReceiptReplayVerdict ReadPassedReplayRun(ConductorParallelAcceptanceAttempt attempt,
        ConductorParallelAcceptanceCandidate candidate, IReadOnlyList<string> scopes, string resultPath,
        Func<string, string> readResultText, Func<string, string> hashResult, JsonSerializerOptions jsonOptions)
    {
        string resultText;
        try
        {
            resultText = readResultText(resultPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Rejected(new(PassedReceiptReplayPredicate.ResultFileAvailable, "readable result file",
                ex is FileNotFoundException or DirectoryNotFoundException ? "missing" : ex.GetType().Name, resultPath));
        }

        var actualHash = hashResult(resultText);
        if (actualHash != attempt.ReplayResultFingerprint)
            return Rejected(new(PassedReceiptReplayPredicate.ResultIntegrityHash,
                Value(attempt.ReplayResultFingerprint), actualHash, resultPath));

        ConductorParallelAcceptanceRunArtifact? artifact;
        try
        {
            artifact = JsonSerializer.Deserialize<ConductorParallelAcceptanceRunArtifact>(resultText, jsonOptions);
        }
        catch (JsonException ex)
        {
            return Rejected(new(PassedReceiptReplayPredicate.AcceptedArtifactHeads, "accepted passing run", ex.GetType().Name, resultPath));
        }

        if (artifact is not { Kind: "accepted", Acceptance: { Passed: true, UnmetCriteria: not null } acceptance } ||
            acceptance.RequiredUnmetCriteria.Count > 0)
            return Rejected(new(PassedReceiptReplayPredicate.AcceptedArtifactHeads, "accepted passing run",
                $"kind={Value(artifact?.Kind)} passed={artifact?.Acceptance?.Passed} " +
                $"unmet={artifact?.Acceptance?.UnmetCriteria?.Count}", resultPath));

        if (!string.Equals(artifact.BranchHeadSha, attempt.BranchHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(artifact.MainHeadSha, attempt.MainHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(acceptance.BranchHeadSha, attempt.BranchHeadSha, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(acceptance.MainHeadSha, attempt.MainHeadSha, StringComparison.OrdinalIgnoreCase))
            return Rejected(new(PassedReceiptReplayPredicate.AcceptedArtifactHeads,
                $"branch={attempt.BranchHeadSha} main={attempt.MainHeadSha}",
                $"artifact={Value(artifact.BranchHeadSha)}:{Value(artifact.MainHeadSha)} " +
                $"acceptance={Value(acceptance.BranchHeadSha)}:{Value(acceptance.MainHeadSha)}", resultPath));

        var original = ConductorParallelAcceptanceCandidate.Create(candidate.Goal, attempt.SlotIndex,
            scopes, attempt.BranchHeadSha, attempt.MainHeadSha);
        return new(ConductorParallelAcceptanceRunResult.Accepted(original, acceptance), null);
    }

    private static Rejection? CheckPassingReplayTestEvidence(
        ConductorParallelAcceptanceAttempt attempt, AcceptanceVerificationSummary acceptance)
    {
        if (acceptance.FailedChecks is { Count: > 0 } failedChecks)
            return new(PassedReceiptReplayPredicate.TrxReceipt, "no failed required checks", $"failedChecks={failedChecks.Count}");
        if (attempt.TestResultPaths is not { Count: > 0 } paths)
            return new(PassedReceiptReplayPredicate.TrxReceipt, "retained TRX paths", "missing");
        if (acceptance.TestResultPaths is null || !paths.SequenceEqual(acceptance.TestResultPaths, StringComparer.OrdinalIgnoreCase))
            return new(PassedReceiptReplayPredicate.TrxReceipt, Paths(acceptance.TestResultPaths), Paths(paths));

        string? inspecting = null;
        try
        {
            string ResolvePath(string path) => Path.IsPathFullyQualified(path)
                ? path : Path.GetFullPath(path, Path.GetDirectoryName(attempt.MetadataPath)!);
            var advisoryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var advisoryPath in acceptance.AdvisoryUnmetCriteria.SelectMany(check => check.TestResultPaths ?? []))
            {
                inspecting = advisoryPath;
                advisoryPaths.Add(ResolvePath(advisoryPath));
            }
            foreach (var path in paths.Order(StringComparer.Ordinal))
            {
                inspecting = path;
                if (string.IsNullOrWhiteSpace(path))
                    return new(PassedReceiptReplayPredicate.TrxReceipt, "passing TRX", "empty path", path);
                inspecting = ResolvePath(path);
                // The aggregate inspector tolerates missing paths when another exists.
                var trx = AcceptanceShardCompletionAdjudicator.InspectTrxCompletion([inspecting]);
                var completion = AcceptanceShardCompletionAdjudicator.DecideTestShard(false, 0, trx);
                if (!completion.Passed && !(advisoryPaths.Contains(inspecting) &&
                    completion.FailedPredicate is AcceptanceShardCompletionPredicates.FailingTrx or
                        AcceptanceShardCompletionPredicates.AssemblyCleanupFailure))
                    return new(PassedReceiptReplayPredicate.TrxReceipt, "passing TRX", Value(completion.FailedPredicate), inspecting);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            return new(PassedReceiptReplayPredicate.TrxReceipt, "passing TRX", ex.GetType().Name, inspecting);
        }
    }

    private static string Paths(IReadOnlyList<string>? paths) => paths is null ? "missing" : JsonSerializer.Serialize(paths);
    private static string Value(string? value) => value ?? "missing";
}
