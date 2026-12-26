using System.Text.Json;
using System.Xml;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record SoloRepairPartition(
    IReadOnlyList<SoloRepairFinding> Findings,
    AttributedFailure? Introduced);

internal static partial class SoloAcceptanceFailureReceiptReader
{
    internal const string LaneEvidenceUnavailable = "The verifier did not attest tool execution for this selection.";

    internal static SoloRepairPartition? ReadRepairPartition(Goal goal, SoloAcceptanceConsumptionContext? current,
        AcceptanceVerificationSummary? completion = null)
    {
        var summary = goal.LatestAcceptanceFailure;
        if (summary is null) return null;
        if (summary.SoloFailureReceipt is not { } retained)
            return completion is { RequiresSoloFailureReceipt: true }
                ? UnresolvedChecks(summary, null, completion, SoloHoldReasons.CaptureUnavailable)
                : null;
        try
        {
            var (receipt, proof, reason) = ReadProof(goal, current, retainUnresolvedIdentities: true);
            if (receipt is null || proof is null)
                return UnresolvedChecks(summary, retained, completion, reason);

            var checks = proof.Checks.Select(c => c.Check).ToArray();
            var introducedOnly = checks.All(check =>
                    (check.FailingTestIdentities is { Count: > 0 } identities &&
                     check.FailingTestAttributions is { Count: > 0 } origins &&
                     origins.All(origin => origin.Origin == AcceptanceTestFailureOrigin.Introduced) &&
                     SameNames(identities, origins.Select(origin => origin.TestIdentity))) ||
                    SoloCoveredCheckInheritance.CoveredChecks(check, checks) is not null);
            // A successful strict read accounts for confirmed flakes. A refusal still
            // leaves each unambiguous sibling eligible for its own proof.
            var strict = introducedOnly ? Read(goal, current) : null;
            var checkAttributions = (summary.CheckAttributions ?? []).ToLookup(attr => attr.CheckName, StringComparer.Ordinal);

            var findings = new List<SoloRepairFinding>();
            var baselineRows = proof.BaselineChecks.ToDictionary(item => item.Check.Name,
                item => new Lazy<IReadOnlyList<TrxRow>>(() =>
                    ReadRows(item, receipt.ResultsRoot, partitionAmbiguousRows: true).ValidateRows()),
                StringComparer.Ordinal);
            foreach (var item in proof.Checks)
            {
                var check = item.Check;
                if (SoloCoveredCheckInheritance.CoveredChecks(check, checks) is not null) continue;
                var canPartition = !introducedOnly || checkAttributions[check.Name].ToArray() is
                    [{ Origin: AcceptanceFailureOrigin.Introduced, Cause: AcceptanceFailureCause.NotClassified }];
                var strictReadSucceeded = strict?.Failure is not null;
                var candidateRows = new Lazy<ILookup<string, TrxRow>>(() =>
                    ReadRows(item, receipt.ResultsRoot, allowConfirmedFlakes: strictReadSucceeded,
                        partitionAmbiguousRows: !strictReadSucceeded)
                    .ValidateRows().SelectMany(row => (row.AmbiguousIdentities ?? [row.Key])
                        .Select(key => (Key: key, Row: row))).ToLookup(item => item.Key, item => item.Row, StringComparer.Ordinal));
                var identities = (check.FailingTestIdentities ?? []).DefaultIfEmpty("").Distinct(StringComparer.Ordinal);
                foreach (var identity in identities)
                {
                    if (AcceptanceSyntheticFixtureRowClassifier.IsSyntheticIdentity(identity)) continue;

                    var finding = BindRepairSelection(NewUnresolvedFinding(receipt.CandidateSha, receipt.MainSha,
                        receipt.BaselineSha, receipt.AttemptId, receipt.Evidence, check.Name, identity, check.TestProjectPath,
                        SoloHoldReasons.BaselineInheritedOrUncovered), check) with { CandidateArtifacts = item.Artifacts };
                    try
                    {
                        if (!finding.LaneEnvironmentVerified)
                            findings.Add(finding with { Reason = LaneEvidenceUnavailable });
                        else if (strict?.Failure is not null)
                        {
                            if (strict.IntroducedRowFeedback?.TryGetValue((check.Name, identity), out var feedback) != true) continue;
                            var binding = proof.Bindings.Single(b => b.CheckName == check.Name && b.TestIdentity == identity);
                            var baseline = proof.BaselineChecks.Single(b => b.Check.Name == binding.BaselineCheckName);
                            var baselineAttested = baseline.Check.LaneToolResolution is { MissingTool: null } ||
                                baseline.Check is { LaneToolResolution: null, BaselineSourceAbsence: not null };
                            var failed = candidateRows.Value[identity].First(row => row.Value.Outcome == "Failed");
                            findings.Add(finding with { Reason = baselineAttested ? null : LaneEvidenceUnavailable,
                                Feedback = baselineAttested ? feedback : null,
                                FailureSignature = SoloRepairFailureSignature.From(identity, failed.Value.Message),
                                ProofBaselineCheck = binding.BaselineCheckName == finding.BaselineCheck ? null : binding.BaselineCheckName,
                                CandidateArtifacts = item.Artifacts, BaselineArtifacts = baseline.Artifacts });
                        }
                        else if (!canPartition)
                            findings.Add(finding with { Reason = SoloHoldReasons.AuthoritativeAttributionMismatch });
                        else
                            findings.Add(ReadRepairFinding(item, identity, finding, receipt, proof, reason, candidateRows, baselineRows));
                    }
                    catch (Exception ex) when (IsRepairEvidenceError(ex))
                    {
                        findings.Add(finding with { Reason = ex.Message });
                    }
                }
            }
            return new(findings, RestoreIntroduced(findings));
        }
        catch (Exception ex) when (IsRepairEvidenceError(ex))
        {
            return UnresolvedChecks(summary, retained, completion, ex.Message);
        }
    }

    internal static IReadOnlyList<SoloRepairFinding> ReadUnresolvedCompletion(AcceptanceVerificationSummary completion)
    {
        var observed = completion.RequiredUnmetCriteria.ToLookup(check => check.Name, StringComparer.Ordinal);
        var failedChecks = completion.FailedChecks ?? observed.Select(check => check.Key).ToArray();
        return UnresolvedFindings(failedChecks, completion.BranchHeadSha, completion.MainHeadSha, completion.AttemptId,
            observed, completion.SoloFailureReceipt?.Evidence, SoloHoldReasons.CaptureUnavailable)
            .Where(finding => finding.Identity.Length > 0).ToArray();
    }

    private static SoloRepairPartition UnresolvedChecks(AcceptanceFailureSummary summary, SoloAcceptanceFailureReceipt? receipt,
        AcceptanceVerificationSummary? completion, string reason)
    {
        var observed = completion is not null && completion.BranchHeadSha == summary.BranchHeadSha &&
            completion.MainHeadSha == summary.MainHeadSha && completion.AttemptId == summary.AttemptId
            ? completion.RequiredUnmetCriteria.ToLookup(check => check.Name, StringComparer.Ordinal) : null;
        return new(UnresolvedFindings(summary.FailedChecks, summary.BranchHeadSha, summary.MainHeadSha,
            summary.AttemptId, observed, receipt?.Evidence, reason).ToArray(), null);
    }

    private static IEnumerable<SoloRepairFinding> UnresolvedFindings(IReadOnlyList<string> failedChecks,
        string? candidate, string? main, string? attempt, ILookup<string, AcceptanceCheckResult>? observed,
        SoloAcceptanceArtifact? proof, string reason)
    {
        foreach (var name in failedChecks)
        {
            var checks = observed?[name].ToArray();
            var check = checks is [{ Passed: false, Advisory: false } only] ? only : null;
            foreach (var identity in (check?.FailingTestIdentities ?? []).DefaultIfEmpty("").Distinct(StringComparer.Ordinal))
            {
                if (AcceptanceSyntheticFixtureRowClassifier.IsSyntheticIdentity(identity)) continue;

                var finding = NewUnresolvedFinding(candidate ?? "", main ?? "", "",
                    attempt ?? "", proof, name, identity, check?.TestProjectPath, reason);
                yield return check is null ? finding : BindRepairSelection(finding, check) with
                {
                    Reason = check.FailureClassification == AcceptanceFailureClassifications.MissingTool
                        ? LaneEvidenceUnavailable : reason
                };
            }
        }
    }

    private static SoloRepairFinding NewUnresolvedFinding(string candidate, string main, string baseline, string attempt,
        SoloAcceptanceArtifact? proof, string check, string identity, string? project, string reason) =>
        new(candidate, main, baseline, check, identity, project, null, null, false, attempt, proof, [], [], reason);

    private static SoloRepairFinding BindRepairSelection(SoloRepairFinding finding, AcceptanceCheckResult check)
    {
        finding = finding with { LaneEnvironmentVerified = check.LaneToolResolution is { MissingTool: null } };
        if (string.IsNullOrWhiteSpace(finding.Identity) || finding.Identity != finding.Identity.Trim() ||
            string.IsNullOrWhiteSpace(finding.Project)) return finding;
        var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity);
        var selection = ConductorAcceptanceCohortFocusedAttribution.TrySelect([selector],
            [check with { FailingTestIdentities = [selector] }]);
        var request = $"{finding.Project}: FullyQualifiedName~{selector}";
        return selection is null ? finding : finding with
        {
            Request = request,
            LegacyRequest = request == selection.Request ? null : selection.Request,
            BaselineCheck = FocusedEvidenceManifestChecks.FocusedTestCheckName(GoalAcceptanceVerifier.ProjectLabel(finding.Project),
                $"FullyQualifiedName~{selector}")
        };
    }

    internal static SoloRepairFinding BindRetainedRepairRequest(SoloRepairFinding finding)
    {
        if (string.IsNullOrWhiteSpace(finding.Project)) return finding;
        var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity);
        var filter = $"FullyQualifiedName~{selector}";
        return finding.Request == $"{GoalAcceptanceVerifier.ProjectLabel(finding.Project)}: {filter}"
            ? finding with { Request = $"{finding.Project}: {filter}" }
            : finding;
    }

    private static bool RepairCheckNameMatches(SoloRepairFinding finding, string actual)
    {
        if (finding.BaselineCheck == actual) return true;
        if (finding.Project is not { } project) return false;
        var filter = $"FullyQualifiedName~{AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity)}";
        var shortName = FocusedEvidenceManifestChecks.FocusedTestCheckName(GoalAcceptanceVerifier.ProjectLabel(project), filter);
        var pathName = FocusedEvidenceManifestChecks.FocusedTestCheckName(project.Replace('\\', '/'), filter);
        return (finding.BaselineCheck == shortName && actual == pathName) ||
            (finding.BaselineCheck == pathName && actual == shortName);
    }

    private static bool MatchesRepairProject(string? expected, string? executed) =>
        !string.IsNullOrWhiteSpace(expected) && executed?.Replace('\\', '/') == expected.Replace('\\', '/');

    internal static AttributedFailure? RestoreIntroduced(IEnumerable<SoloRepairFinding> findings)
    {
        var rows = findings.Where(finding => finding.Feedback is not null)
            .DistinctBy(finding => finding.Identity, StringComparer.Ordinal)
            .OrderBy(finding => finding.Identity, StringComparer.Ordinal).ToArray();
        return rows.Length == 0 ? null : new("solo", rows[0].Attempt, rows[0].ClassifiedCandidate,
            rows.Select(row => row.Identity).ToArray(),
            string.Join(Environment.NewLine, rows.Select(row => $"reproduced {row.Identity}: {row.Feedback}")));
    }

    internal static void VerifyRetainedRepairProof(string goal, SoloRepairFinding finding)
    {
        var envelope = finding.Proof ?? throw new InvalidDataException(SoloHoldReasons.ProofIdentityMismatch);
        var proofDirectory = Path.GetDirectoryName(Path.GetFullPath(envelope.Path))!;
        var proof = JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(ReadArtifact(envelope, proofDirectory));
        var receipt = proof?.Identity;
        if (receipt is not { ContractVersion: 1, CaptureError: null } || receipt.GoalId != goal ||
            receipt.AttemptId != finding.Attempt || receipt.CandidateSha != finding.Candidate ||
            receipt.MainSha != finding.Main || receipt.BaselineSha != finding.Baseline ||
            receipt.Evidence != (envelope with { Sha256 = "" }) ||
            Path.GetFullPath(receipt.ResultsRoot) != proofDirectory)
            throw new InvalidDataException(SoloHoldReasons.ProofIdentityMismatch);

        var check = proof!.Checks.Single(item => item.Check.Name == finding.Check);
        var baseline = proof.BaselineChecks.Single(item => item.Check.Name == (finding.ProofBaselineCheck ?? finding.BaselineCheck));
        if (check.Check.LaneToolResolution is not { MissingTool: null } ||
            (baseline.Check.LaneToolResolution is not { MissingTool: null } &&
             (finding.Inherited || baseline.Check is not { LaneToolResolution: null, BaselineSourceAbsence: not null })))
            throw new InvalidDataException(LaneEvidenceUnavailable);
        if (!MatchesRepairProject(finding.Project, baseline.Check.TestProjectPath))
            throw new InvalidDataException(SoloHoldReasons.BaselineResultMismatch);
        if (!check.Artifacts.SequenceEqual(finding.CandidateArtifacts) ||
            !baseline.Artifacts.SequenceEqual(finding.BaselineArtifacts))
            throw new InvalidDataException(SoloHoldReasons.ProofIdentityMismatch);
        foreach (var artifact in finding.CandidateArtifacts.Concat(finding.BaselineArtifacts))
            ReadArtifact(artifact, receipt.ResultsRoot);
        if (check.CandidateReruns.TryGetValue(finding.Identity, out var rerun))
            ReadArtifact(rerun, receipt.ResultsRoot);
    }

    internal static SoloRepairLinkedBaseline? FindLinkedGateBaseline(Goal goal, SoloRepairFinding finding,
        string candidate, string main, bool allowCandidatePass)
    {
        if (finding.Main != main || finding.Proof is null || finding.Request is null) return null;
        try
        {
            var (receipt, proof) = ReadGateProofForFinding(goal, finding);
            if (receipt is null || proof is null || receipt.GoalId != goal.Id.Value || receipt.Evidence != finding.Proof ||
                !TryReadBoundBaseline(proof, finding, out var baseline, out _) ||
                !baseline.Check.Passed || !Usable(baseline.Check) ||
                !MatchesRepairProject(finding.Project, baseline.Check.TestProjectPath))
                return null;
            var rows = ReadRows(baseline, receipt.ResultsRoot).ValidateRows();
            if (ReadExactRow(rows, finding.Identity)?.Value.Outcome != "Passed" ||
                rows.Any(row => row.Value.Outcome != "Passed"))
                return null;
            var selection = finding with { CandidateArtifacts = [], BaselineArtifacts = [] };
            var link = new SoloRepairLinkedBaseline(receipt, selection, candidate, main, allowCandidatePass, baseline.Check.Name, "");
            return link with { Host = SoloBaselineRepairStore.ReadLinkedGateBaseline(link).Host };
        }
        catch (Exception ex) when (IsRepairEvidenceError(ex)) { return null; }
    }

    private static (SoloAcceptanceFailureReceipt? Receipt, SoloAcceptanceFailureEvidence? Proof) ReadGateProofForFinding(
        Goal goal, SoloRepairFinding finding)
    {
        if (goal.LatestAcceptanceFailure?.AttemptId == finding.Attempt)
        {
            var (receipt, proof, _) = ReadProof(goal, null, retainUnresolvedIdentities: true);
            return (receipt, proof);
        }

        // A newer gate can replace the goal's summary. The retained finding still binds the original bytes.
        if (finding.Proof is not { } artifact || Path.GetFileName(artifact.Path) != "proof.json") return (null, null);
        var root = Path.GetDirectoryName(Path.GetFullPath(artifact.Path))!;
        if (Path.GetFileName(root) != "solo-failure") return (null, null);
        var retained = JsonSerializer.Deserialize<SoloAcceptanceFailureEvidence>(ReadArtifact(artifact, root));
        return (retained?.Identity is { } inner ? inner with { Evidence = artifact } : null, retained);
    }

    private static bool TryReadBoundBaseline(SoloAcceptanceFailureEvidence proof, SoloRepairFinding finding,
        out SoloAcceptanceCheckEvidence baseline, out string reason)
    {
        baseline = null!;
        reason = SoloHoldReasons.TestBindingMismatch;
        if (proof.Bindings.Where(b => b.CheckName == finding.Check && b.TestIdentity == finding.Identity).ToArray() is not [var binding] ||
            proof.BaselineChecks.Where(b => b.Check.Name == binding.BaselineCheckName).ToArray() is not [var retained])
            return false;
        reason = SoloHoldReasons.BaselineResultMismatch;
        var armCheck = proof.Baseline.Checks.Single(b => b.Name == binding.BaselineCheckName);
        if (JsonSerializer.Serialize(armCheck) != JsonSerializer.Serialize(retained.Check) ||
            !RepairCheckNameMatches(finding, binding.BaselineCheckName))
            return false;
        baseline = retained;
        return true;
    }

    private static SoloRepairFinding ReadRepairFinding(SoloAcceptanceCheckEvidence item, string identity,
        SoloRepairFinding finding, SoloAcceptanceFailureReceipt receipt, SoloAcceptanceFailureEvidence proof,
        string currency, Lazy<ILookup<string, TrxRow>> candidateRows,
        IReadOnlyDictionary<string, Lazy<IReadOnlyList<TrxRow>>> baselineRows)
    {
        var check = item.Check;
        if (string.IsNullOrWhiteSpace(identity) || identity != identity.Trim() || !Usable(check) || check.Passed ||
            check.Advisory || check.TestResultIsExplicitCrossAttemptReuse || check.TestResultAttemptId != receipt.AttemptId)
            return finding with { Reason = SoloHoldReasons.CandidateNotIntroduced };
        var project = finding.Project;
        var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(identity);
        if (finding.Request is null)
            return finding with { Reason = SoloHoldReasons.TestBindingMismatch };
        finding = finding with { Reason = SoloHoldReasons.TestBindingMismatch };
        if (currency.Length != 0) return finding with { Reason = currency };
        TrxRow? candidate;
        try { candidate = ReadExactRow(candidateRows.Value[identity], identity); }
        catch (Exception ex) when (IsRepairEvidenceError(ex)) { return finding with { Reason = ex.Message }; }
        if (candidate?.Value.Outcome != "Failed") return finding with { Reason = SoloHoldReasons.FailingTestsAbsent };
        finding = finding with { FailureSignature = SoloRepairFailureSignature.From(identity, candidate.Value.Message) };
        // A check-local fault can explain the arm disposition without invalidating siblings.
        if (!proof.Baseline.Accepted ||
            (proof.Baseline.Disposition == FindingEvidenceArmDisposition.ApparatusFailure &&
             !CanPartitionBaselineApparatusFailure(proof.Baseline.Checks)))
            return finding with { Reason = SoloHoldReasons.BaselineUnavailable };
        var attributions = check.FailingTestAttributions?.Where(a => a.TestIdentity == identity).ToArray();
        if (attributions is not { Length: 1 }) return finding;
        if (!TryReadBoundBaseline(proof, finding, out var baseline, out var reason)) return finding with { Reason = reason };
        var baselineName = baseline.Check.Name;

        finding = finding with { ProofBaselineCheck = baselineName == finding.BaselineCheck ? null : baselineName,
            BaselineArtifacts = baseline.Artifacts };
        if (baseline.Check.Advisory || baseline.Check.TestResultIsExplicitCrossAttemptReuse ||
            baseline.Check.LaneToolResolution?.MissingTool is not null)
            return finding with { Reason = SoloHoldReasons.BaselineApparatusOrUnknown };
        var origin = attributions[0].Origin;
        if (attributions[0].CandidateRerun is { } rerun &&
            (rerun.Outcome != "Failed" || rerun.Error is not null ||
             !item.CandidateReruns.TryGetValue(identity, out var artifact) ||
             ReadExactRow(ReadTrx(artifact, receipt.ResultsRoot, partitionAmbiguousRows: true), identity)?.Value.Outcome != "Failed"))
            return finding with { CandidateArtifacts = [], Reason = SoloHoldReasons.CandidateRerunUnconfirmed };
        if (baseline.Check.BaselineSourceAbsence is { } absence)
        {
            if (!MatchesRepairProject(project, baseline.Check.TestProjectPath))
                return finding with { Reason = SoloHoldReasons.BaselineResultMismatch };
            if (origin != AcceptanceTestFailureOrigin.Introduced || absence.BaselineSha != receipt.BaselineSha ||
                absence.Selector != selector || baseline.Check.FailureClassification != AcceptanceFailureClassifications.FocusedSelectionAbsentAtBaseline ||
                baseline.Check.ExecutedTestCount != 0 || baseline.Check.Passed || baseline.Artifacts.Count != 0)
                return finding with { Reason = SoloHoldReasons.SourceAbsenceInvalid };
        }
        else
        {
            if (!Usable(baseline.Check)) return finding with { Reason = SoloHoldReasons.BaselineApparatusOrUnknown };
            if (!MatchesRepairProject(project, baseline.Check.TestProjectPath))
                return finding with { Reason = SoloHoldReasons.BaselineResultMismatch };
            if (baseline.Check.LaneToolResolution is not { MissingTool: null })
                return finding with { Reason = LaneEvidenceUnavailable };
            IReadOnlyList<TrxRow> rows;
            try { rows = baselineRows[baselineName].Value; }
            catch (Exception ex) when (IsRepairEvidenceError(ex)) { return finding with { Reason = ex.Message }; }
            var exact = ReadExactRow(rows, identity);
            if (origin == AcceptanceTestFailureOrigin.Inherited && receipt.BaselineSha == receipt.MainSha &&
                proof.Baseline.Disposition is FindingEvidenceArmDisposition.Red or FindingEvidenceArmDisposition.ApparatusFailure &&
                !proof.Baseline.Passed &&
                !baseline.Check.Passed && exact?.Value.Outcome == "Failed")
                return finding with { Inherited = true, Reason = null };
            if (origin != AcceptanceTestFailureOrigin.Introduced) return finding;
            if (rows.Any(row => row.AmbiguousIdentities?.Contains(identity, StringComparer.Ordinal) == true)) return finding;
            var selected = rows.Where(row => row.AmbiguousIdentities is null &&
                AcceptanceFailureAttributionPlanner.NormalizeIdentity(row.Key) == selector).ToArray();
            var introduced = baseline.Check.Passed
                ? exact?.Value.Outcome == "Passed" && rows.All(row => row.Value.Outcome == "Passed")
                : (exact is null || exact.Value.Outcome == "Passed") && selected.Count(row => row.Key == identity) <= 1 &&
                  identity != selector && selected.All(row => row.Key != selector) &&
                  !rows.Any(row => row.AmbiguousIdentities?.Contains(selector, StringComparer.Ordinal) == true) &&
                  selected.Any(row => row.Value.Outcome == "Failed");
            if (!introduced) return finding with { Reason = SoloHoldReasons.BaselineInheritedOrUncovered };
        }

        return finding with { Reason = null, Feedback = RepairFeedback(candidate) };
    }

    private static bool CanPartitionBaselineApparatusFailure(IReadOnlyList<AcceptanceCheckResult> checks)
    {
        var faults = checks.Where(FocusedEvidenceExecution.IsFocusedEvidenceApparatusFailure).ToArray();
        return faults.Length > 0 && faults.All(check =>
            check.FailureClassification is AcceptanceFailureClassifications.MissingTool or
                AcceptanceFailureClassifications.BuildPhaseTimeout ||
            check is { Passed: false, FailureClassification: AcceptanceFailureClassifications.FocusedSelectionReceiptUnreadable } ||
            check is
            {
                FailureClassification: AcceptanceFailureClassifications.FocusedSelectionApparatusFailure,
                Passed: false,
                CompletionDecision: { Passed: false, TimedOut: false, TrxOutcome: "missing" },
                TestResultPaths: []
            });
    }

    private static string RepairFeedback(TrxRow row)
    {
        var first = row.Value.Message?.Split(['\r', '\n'])[0] ?? "(no message)";
        return (first.Length <= 2000 ? first : first[..1997] + "...") + $" (trx: {row.Path})";
    }

    private static TrxRow? ReadExactRow(IEnumerable<TrxRow> rows, string identity)
    {
        var matches = rows.Where(row => MatchesRepairIdentity(row, identity)).ToArray();
        return matches is [{ AmbiguousIdentities: null } exact] ? exact : null;
    }

    private static bool MatchesRepairIdentity(TrxRow row, string identity) => row.Key == identity ||
        row.AmbiguousIdentities?.Contains(identity, StringComparer.Ordinal) == true;

    internal static SoloRepairFailureSignature? ReadFocusedFailureSignature(
        SoloRepairCheckReceipt receipt, string identity, string resultsRoot)
    {
        TrxRow? ReadRow(IEnumerable<SoloAcceptanceArtifact> artifacts) =>
            ReadExactRow(artifacts.SelectMany(artifact => ReadTrx(artifact, resultsRoot)), identity);

        try
        {
            // Use the candidate failure as in normal acceptance. If only main failed, use its exact row.
            var row = ReadRow(receipt.CandidateArtifacts ?? []);
            if (row?.Value.Outcome == "Passed" && receipt.Outcome == "inherited")
                row = ReadRow(receipt.Artifacts);
            return row?.Value.Outcome == "Failed" ? SoloRepairFailureSignature.From(identity, row.Value.Message) : null;
        }
        catch (Exception ex) when (IsRepairEvidenceError(ex))
        {
            // A retained receipt without a readable assertion still supports per-test grouping.
            return null;
        }
    }

    internal static SoloRepairCheckReceipt ReadRepairCheck(FocusedEvidenceRunResult result, FindingEvidenceArm arm,
        string revision, SoloRepairFinding finding, string resultsRoot) =>
        ReadRepairCheck(result, arm, revision, finding, resultsRoot, out _, detectBaselineRowAbsence: false);

    internal static SoloRepairCheckReceipt ReadRepairCheck(FocusedEvidenceRunResult result, FindingEvidenceArm arm,
        string revision, SoloRepairFinding finding, string resultsRoot, out bool identityNotReproduced,
        bool detectBaselineRowAbsence)
    {
        identityNotReproduced = false;
        var arms = result.Arms?.Where(item => item.Arm == arm).ToArray();
        if (arms is [{ Checks: [var executed] }] && executed.LaneToolResolution?.MissingTool is { } missingTool)
            return new("unresolved", $"Acceptance lane environment cannot resolve {missingTool}.", []);
        SoloRepairCheckReceipt Inconclusive(string reason) =>
            new("unresolved", $"The verifier did not execute a conclusive selection on {revision}: {reason}" +
                DescribeInconclusiveSelection(finding, result, arm, arms), []);

        if (!result.Accepted)
            return Inconclusive("the focused result was not accepted");
        if (result.Request != finding.Request)
            return Inconclusive("the result request does not match the finding request");
        if (arms is not { Length: 1 })
            return Inconclusive($"expected one {arm} arm, received {arms?.Length ?? 0}");
        if (arms[0].Sha != revision)
            return Inconclusive($"the {arm} arm revision {arms[0].Sha ?? "(unavailable)"} does not match the requested revision");
        if (!arms[0].Accepted)
            return Inconclusive($"the {arm} arm was not accepted");
        if (arms[0].Disposition != (arms[0].Passed ? FindingEvidenceArmDisposition.Green : FindingEvidenceArmDisposition.Red))
            return Inconclusive($"the {arm} arm disposition does not match its pass status");

        if (arms[0].Checks is not [var check] || check is null)
            return Inconclusive($"expected one executed check on the {arm} arm");
        if (check.LaneToolResolution is not { MissingTool: null })
            return Inconclusive("lane tool resolution was not recorded");
        if (!Usable(check))
            return Inconclusive(DescribeUnusableCheck(check));
        if (check.Advisory)
            return Inconclusive("the check was advisory");
        if (check.TestResultIsExplicitCrossAttemptReuse)
            return Inconclusive("the check reused results from another attempt");
        if (finding.BaselineCheck is not null && !RepairCheckNameMatches(finding, check.Name))
            return Inconclusive($"check name {check.Name} does not match {finding.BaselineCheck}");
        if (check.TestResultPaths is not { Count: > 0 } paths)
            return Inconclusive("the check returned no result artifacts");
        if (!MatchesRepairProject(finding.Project, check.TestProjectPath))
            return new("unresolved", "The focused execution does not identify the original test project.", []);

        var artifacts = paths.Select(path =>
        {
            var bytes = File.ReadAllBytes(path);
            var digest = SoloAcceptanceFailureEvidenceWriter.Digest(bytes);
            var retained = Path.Combine(resultsRoot, digest + ".trx");
            File.WriteAllBytes(retained, bytes);
            return new SoloAcceptanceArtifact(retained, digest);
        }).ToArray();
        var evidence = new SoloAcceptanceCheckEvidence(check, artifacts, new Dictionary<string, SoloAcceptanceArtifact>());
        var partitionBaselineRows = detectBaselineRowAbsence && arm == FindingEvidenceArm.Baseline && arms[0].Passed && check.Passed;
        var rows = ReadRows(evidence, resultsRoot, partitionAmbiguousRows: partitionBaselineRows).ValidateRows();
        var exact = ReadExactRow(rows, finding.Identity);
        if (arms[0].Passed && check.Passed && exact?.Value.Outcome == "Passed" &&
            rows.All(row => row.Value.Outcome != "Failed"))
        {
            // An exact baseline pass requires strict validation of the entire artifact set.
            if (partitionBaselineRows)
                ReadRows(evidence, resultsRoot).ValidateRows();
            return new("passed", SoloBaselineRepairStore.ExactIdentityPassed, artifacts) { LaneEnvironmentVerified = true };
        }
        if (!arms[0].Passed && !check.Passed && exact?.Value.Outcome == "Failed")
        {
            var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity);
            var classified = AcceptanceFailureAttributionPlanner.ClassifyBaselineFailures([finding.Identity], [selector],
                new Dictionary<string, string>(StringComparer.Ordinal) { [selector] = check.Name }, arms[0]);
            if (classified.Single().Origin == AcceptanceTestFailureOrigin.Inherited)
                return new("failed", check.Name, artifacts, Feedback: RepairFeedback(exact)) { LaneEnvironmentVerified = true };
        }
        identityNotReproduced = partitionBaselineRows &&
            IsConclusivePassWithoutIdentity(arms[0], check, rows, finding.Identity);
        var reason = exact?.Value.Outcome switch
        {
            null => "The verifier did not produce a unique executed row for the original identity.",
            _ when arms[0].Passed != check.Passed => "The arm and check disagree on the outcome.",
            "Passed" when check.Passed => "Another executed row failed despite the passing check.",
            "Failed" when !check.Passed => "The original failure could not be attributed to the check.",
            var outcome => $"The original row outcome {outcome} conflicts with the check outcome."
        };
        return new("unresolved", reason + DescribeExecutedRows(result.Request, rows), artifacts);
    }

    private static string DescribeUnusableCheck(AcceptanceCheckResult check)
    {
        if (check.FailureCauseEvidence?.Cause is not (null or AcceptanceFailureCause.NotClassified))
            return $"the check reported failure cause {check.FailureCauseEvidence.Cause}";
        if (check.FailureClassification is not (null or AcceptanceShardCompletionPredicates.FailingTrx))
            return $"the check reported failure classification {check.FailureClassification}";
        if (check.ExecutedTestCount is not > 0)
            return "the check recorded no executed tests";
        if (check.CompletionDecision?.TimedOut == true)
            return "the check timed out";
        return $"the check exit code {check.ExitCode?.ToString() ?? "(unavailable)"} conflicts with Passed={check.Passed}";
    }

    private static string DescribeInconclusiveSelection(SoloRepairFinding finding, FocusedEvidenceRunResult result,
        FindingEvidenceArm kind, FocusedEvidenceArmRunResult[]? arms)
    {
        var detail = $". Finding request: {finding.Request ?? "(unavailable)"}; " +
            $"result request: {result.Request ?? "(unavailable)"}; " +
            $"result accepted: {result.Accepted}; {kind} arm count: {arms?.Length.ToString() ?? "(unavailable)"}.";
        if (arms is not { Length: > 0 })
            return detail + $" No {kind} arm information is available.";

        var descriptions = new List<string>();
        foreach (var arm in arms)
        {
            var checks = arm.Checks is { Count: > 0 }
                ? string.Join(" | ", arm.Checks.Select(check =>
                    $"{check?.Name ?? "(unavailable)"} (executed tests: {check?.ExecutedTestCount?.ToString() ?? "(unavailable)"})"))
                : "none";
            descriptions.Add($"Arm revision: {arm.Sha ?? "(unavailable)"}; accepted: {arm.Accepted}; " +
                $"passed: {arm.Passed}; disposition: {arm.Disposition}; checks: {checks}.");
        }
        return detail + " " + string.Join(" ", descriptions);
    }

    private static string DescribeExecutedRows(string? request, IReadOnlyList<TrxRow> rows)
    {
        const int limit = 20;
        // Use the validated snapshot so a later file change cannot alter the diagnostic.
        var detail = $" Filter request: {request ?? "(unavailable)"}.";
        if (rows.Count == 0)
            return detail + " No executed row identities were available from the result files.";

        var identities = rows.Take(limit).Select(row =>
            row.AmbiguousIdentities is null ? row.Key : $"{row.Key} (ambiguous)");
        detail += " Executed rows: " + string.Join(" | ", identities);
        return rows.Count > limit ? detail + $" ({rows.Count - limit} more omitted)" : detail;
    }

    private static bool IsConclusivePassWithoutIdentity(FocusedEvidenceArmRunResult arm, AcceptanceCheckResult check,
        IReadOnlyList<TrxRow> rows, string identity) =>
        arm.Passed && check.Passed && check.ExecutedTestCount is > 0 && rows.Count > 0 &&
        rows.All(row => row.Value.Outcome != "Failed" && !MatchesRepairIdentity(row, identity));

    internal static SoloRepairCheckReceipt WithBaselineRowNotReproduced(SoloRepairCheckReceipt candidate,
        IReadOnlyList<SoloAcceptanceArtifact> baselineArtifacts, string identity, string baselineSha) => candidate with
        {
            Detail = $"The original exact identity {identity} was not reproduced. " +
                $"Baseline revision {baselineSha} executed the selection without that row.",
            Artifacts = baselineArtifacts,
            CandidateArtifacts = candidate.Artifacts
        };

    internal static SoloRepairCheckReceipt ReadRepairAttribution(FocusedEvidenceRunResult result, string candidateSha,
        string baselineSha, SoloRepairFinding finding, string resultsRoot, bool allowCandidatePass = false)
    {
        var candidate = ReadRepairCheck(result, FindingEvidenceArm.Candidate, candidateSha, finding, resultsRoot);
        var baseline = ReadRepairCheck(result, FindingEvidenceArm.Baseline, baselineSha, finding, resultsRoot,
            out var identityNotReproduced, detectBaselineRowAbsence: true);
        if (candidate.Outcome == "passed" && result.Passed && baseline.Outcome is "failed" or "passed")
        {
            if (baseline.Outcome == "failed")
                return baseline with { Outcome = "inherited", CandidateArtifacts = candidate.Artifacts };
            return candidate with { Artifacts = baseline.Artifacts, CandidateArtifacts = candidate.Artifacts };
        }
        if (candidate.Outcome == "passed" && result.Passed)
        {
            if (identityNotReproduced)
                return WithBaselineRowNotReproduced(candidate, baseline.Artifacts, finding.Identity, baselineSha);
            var selector = AcceptanceFailureAttributionPlanner.NormalizeIdentity(finding.Identity);
            var rejection = ReadBaselineAbsenceRejection(result, baselineSha, finding, selector, baseline.Detail);
            if (rejection is null)
                return candidate with
                {
                    Detail = $"The original exact identity {finding.Identity} was not reproduced. " +
                        $"Selector {selector} in {finding.Project} was absent at baseline revision {baselineSha}.",
                    CandidateArtifacts = candidate.Artifacts
                };
            return new("unresolved", $"{SoloBaselineRepairStore.CandidateDidNotConfirm(candidateSha, candidate.Detail)} {rejection}",
                baseline.Artifacts, candidate.Artifacts);
        }
        if (candidate.Outcome != "failed")
            return new("unresolved", SoloBaselineRepairStore.CandidateDidNotConfirm(candidateSha, candidate.Detail),
                baseline.Artifacts, candidate.Artifacts);
        if (result.Passed)
            return new("unresolved", "The candidate check failed while the focused result reported a pass.",
                baseline.Artifacts, candidate.Artifacts);
        return baseline with
        {
            Outcome = baseline.Outcome switch { "failed" => "inherited", "passed" => "introduced", _ => "unresolved" },
            CandidateArtifacts = candidate.Artifacts,
            Feedback = candidate.Feedback
        };
    }

    private static string? ReadBaselineAbsenceRejection(FocusedEvidenceRunResult result, string baselineSha,
        SoloRepairFinding finding, string selector, string unresolvedDetail)
    {
        var arms = result.Arms?.Where(arm => arm.Arm == FindingEvidenceArm.Baseline).ToArray();
        if (arms is null or [])
            return "The verifier returned no baseline arm.";
        if (arms is not [var baseline])
            return "The verifier returned multiple baseline arms.";
        if (baseline.Sha != baselineSha)
            return $"The baseline arm revision {baseline.Sha} does not match the requested revision {baselineSha}.";
        if (baseline.Checks is [])
            return "The baseline arm returned no check.";
        if (baseline.Checks is not [var check])
            return "The baseline arm returned multiple checks.";
        if (FocusedEvidenceExecution.IsFocusedEvidenceApparatusFailure(check))
            return $"The baseline check reported an apparatus failure ({check.FailureClassification}). {unresolvedDetail}";
        if (check.FailureClassification != AcceptanceFailureClassifications.FocusedSelectionAbsentAtBaseline)
            return unresolvedDetail;
        if (check.Passed || check.ExecutedTestCount != 0 || check.TestResultPaths is { Count: > 0 } ||
            check.Advisory || check.TestResultIsExplicitCrossAttemptReuse)
            return "The baseline absence check must be a non-advisory, non-passing check with zero executed tests and no result artifacts or reuse.";
        if (!MatchesRepairProject(finding.Project, check.TestProjectPath))
            return $"The baseline absence check project {check.TestProjectPath} does not match {finding.Project}.";

        if (check.BaselineSourceAbsence is { } absence)
        {
            if (absence.BaselineSha != baselineSha)
                return $"The baseline absence revision {absence.BaselineSha} does not match the requested revision {baselineSha}.";
            if (absence.Selector == selector)
                return null;
        }
        else
        {
            // The focused verifier records its canonical token in the check name.
            var suffix = $" [FullyQualifiedName~{selector}]";
            if (check.Name.EndsWith(suffix, StringComparison.Ordinal) &&
                (finding.BaselineCheck is null || RepairCheckNameMatches(finding, check.Name[..^suffix.Length])))
                return null;
        }

        return $"The baseline absence check does not identify the original selector {selector}.";
    }

    internal static bool IsRepairEvidenceError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or XmlException or
            ArgumentException or InvalidOperationException or NullReferenceException;
}
