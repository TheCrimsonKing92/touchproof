using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mcg.AgentOrchestrator.Core;

public sealed record CriterionVerdict(
    [property: JsonPropertyName("criterion_index"), JsonRequired] int CriterionIndex,
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("evidence")] string Evidence);

public static partial class WorkerResultBlockers
{
    internal static bool TryFindUnactionableNeedsWorkFindings(
        string verdict, ReviewFindingRound round, out string repairMessage)
    {
        var unactionable = ReviewerBlockingFindingActorRule.IsUnactionableNeedsWork(verdict, round.Findings);
        repairMessage = unactionable ? ReviewerBlockingFindingActorRule.RepairMessage : string.Empty;
        return unactionable;
    }

    public enum TestsStatus
    {
        Unknown,
        Pass,
        Fail,
        NotRun,
        Deferred,
        Inconclusive
    }

    public enum BlockersStatus
    {
        Unknown,
        None,
        Present
    }

    public static bool TryFindBlocker(TaskVerificationRecord? verification, out string blocker)
    {
        blocker = string.Empty;
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindBlockersField(line, out blocker) ||
                TryFindBlockerMarkedFinding(line, out blocker))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindNeedsWorkVerdict(TaskVerificationRecord? verification, out string blocker)
    {
        blocker = string.Empty;
        if (verification is null)
        {
            return false;
        }

        var hasNeedsWorkVerdict = false;
        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "verdict", out var verdict) &&
                IsNeedsWorkVerdict(verdict))
            {
                hasNeedsWorkVerdict = true;
            }

            if (TryFindBlockersField(line, out var candidate) ||
                TryFindBlockerMarkedFinding(line, out candidate))
            {
                blocker = candidate;
            }
        }

        if (!hasNeedsWorkVerdict)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(blocker))
        {
            return true;
        }

        if (!TryFindReviewFindingRound(verification, out var round, out _))
        {
            return false;
        }

        blocker = string.Join(
            "; ",
            round.Findings
                .Where(finding => finding.State == ReviewFindingState.Open)
                .Select(finding => finding.Description));
        return !string.IsNullOrWhiteSpace(blocker);
    }

    public static bool TryFindBlockedAtCapVerdict(TaskVerificationRecord? verification, out string blocker)
    {
        blocker = string.Empty;
        if (verification is null)
        {
            return false;
        }

        var hasBlockedAtCapVerdict = false;
        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "verdict", out var verdict) &&
                verdict.Trim().Equals("blocked-at-cap", StringComparison.OrdinalIgnoreCase))
            {
                hasBlockedAtCapVerdict = true;
            }

            if (TryFindBlockersField(line, out var candidate) ||
                TryFindBlockerMarkedFinding(line, out candidate))
            {
                blocker = candidate;
            }
        }

        return hasBlockedAtCapVerdict && !string.IsNullOrWhiteSpace(blocker);
    }

    public static bool TryFindUnsuppressedNeedsWorkVerdict(
        TaskVerificationRecord? verification,
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> criteriaCorrections,
        out string blocker,
        out IReadOnlyList<string> suppressedFindings)
    {
        suppressedFindings = [];
        if (!TryFindNeedsWorkVerdict(verification, out blocker))
        {
            return false;
        }

        if (criteriaCorrections.Count == 0)
        {
            return true;
        }

        ReviewFindings.TryFilterWaivedDescriptions(
            SplitBlockerFindings(blocker),
            criteriaCorrections,
            out var kept,
            out var suppressed);
        if (suppressed.Count == 0)
        {
            return true;
        }

        blocker = string.Join("; ", kept);
        suppressedFindings = suppressed.Select(item => item.Finding).ToArray();
        return !string.IsNullOrWhiteSpace(blocker);
    }

    public static bool TryFindUnsuppressedBlockedAtCapVerdict(
        TaskVerificationRecord? verification,
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> criteriaCorrections,
        out string blocker,
        out IReadOnlyList<string> suppressedFindings)
    {
        suppressedFindings = [];
        if (!TryFindBlockedAtCapVerdict(verification, out blocker))
        {
            return false;
        }

        if (criteriaCorrections.Count == 0)
        {
            return true;
        }

        ReviewFindings.TryFilterWaivedDescriptions(
            SplitBlockerFindings(blocker),
            criteriaCorrections,
            out var kept,
            out var suppressed);
        blocker = string.Join("; ", kept);
        suppressedFindings = suppressed.Select(item => item.Finding).ToArray();
        return !string.IsNullOrWhiteSpace(blocker);
    }

    public static bool IsSuppressedByCriteriaCorrection(
        string finding,
        IReadOnlyList<EffectiveAcceptanceCriteriaCorrection> criteriaCorrections) =>
        ReviewFindings.IsWaived(finding, criteriaCorrections);

    public static bool TryFindReviewFindingRound(
        TaskVerificationRecord? verification,
        out ReviewFindingRound round,
        out string diagnostic,
        AgentRole role = AgentRole.Reviewer) =>
        TryFindReviewFindingRound(verification, out round, out diagnostic, out _, out _, role);

    public static bool TryFindReviewFindingRound(
        TaskVerificationRecord? verification,
        out ReviewFindingRound round,
        out string diagnostic,
        out IReadOnlyList<ReviewFindingParseDiagnostic> advisoryRejections,
        out ReviewFindingContractViolation? formatViolation,
        AgentRole role = AgentRole.Reviewer) =>
        TryFindAttributedReviewFindingRound(verification, out round, out diagnostic, out _,
            out advisoryRejections, out formatViolation, role);

    internal static bool TryFindAttributedReviewFindingRound(
        TaskVerificationRecord? verification,
        out ReviewFindingRound round,
        out string diagnostic,
        out string failedField,
        out IReadOnlyList<ReviewFindingParseDiagnostic> advisoryRejections,
        out ReviewFindingContractViolation? formatViolation,
        AgentRole role = AgentRole.Reviewer)
    {
        round = new ReviewFindingRound([], []);
        diagnostic = string.Empty;
        failedField = string.Empty;
        advisoryRejections = [];
        formatViolation = null;
        if (verification is null)
        {
            diagnostic = "reviewer verification is missing.";
            failedField = ReviewFindingConvergence.FindingsField;
            return false;
        }

        TryReadReviewFindingFragments(verification, out var findingsJson, out var touchedAnchorsJson);

        if (string.IsNullOrWhiteSpace(findingsJson) || string.IsNullOrWhiteSpace(touchedAnchorsJson))
        {
            diagnostic = "reviewer WORKER_RESULT must contain one-line findings and touched_anchors JSON arrays.";
            failedField = string.IsNullOrWhiteSpace(findingsJson)
                ? ReviewFindingConvergence.FindingsField
                : ReviewFindingConvergence.TouchedAnchorsField;
            if (findingsJson is not null || touchedAnchorsJson is not null)
                formatViolation = new(ReviewFindingConvergence.FindingFormatViolationCode, diagnostic);
            return false;
        }

        var parsed = ReviewFindingConvergence.ParseJson(
            findingsJson, touchedAnchorsJson, verification.WorkingDirectory, role,
            verification.FindingContractVersion == AgentOutputDirectives.FindingClassDirectiveVersion);
        advisoryRejections = parsed.AdvisoryRejections;
        if (parsed.FatalDiagnostic is { } fatal)
        {
            diagnostic = fatal.Reason;
            failedField = fatal.Field;
            formatViolation = new(ReviewFindingConvergence.FindingFormatViolationCode, diagnostic,
                SubmittedStableId: fatal.StableId);
            return false;
        }

        var reportedRound = parsed.Round;
        round = reportedRound with
        {
            // Outcomes are Conductor-owned. A worker may request evidence but cannot forge a
            // receipt, refusal reason, or execution result in its WORKER_RESULT JSON.
            Findings = reportedRound.Findings
                .Select(finding => finding with { EvidenceOutcome = null })
                .ToArray(),
            // Worker-authored touched_anchors remains a required, validated receipt, but is not
            // authoritative for regression reopening or identity relocation. Only dispatch-
            // preparation's round diff may prove that a structural anchor was touched.
            TouchedAnchors = verification.ReviewFindingTouchedAnchors ?? [],
            TouchProofDiagnostic = verification.ReviewFindingTouchProofDiagnostic
        };
        return true;
    }

    public static bool TryReadReviewFindingFragments(
        TaskVerificationRecord? verification,
        out string? findingsJson,
        out string? touchedAnchorsJson)
    {
        findingsJson = null;
        touchedAnchorsJson = null;
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "findings", out var findings))
            {
                findingsJson = findings;
            }
            else if (TryFindField(line, "touched_anchors", out var touchedAnchors))
            {
                touchedAnchorsJson = touchedAnchors;
            }
        }

        return findingsJson is not null || touchedAnchorsJson is not null;
    }

    public static bool TryFindCriteriaVerdicts(
        TaskVerificationRecord? verification,
        out IReadOnlyList<CriterionVerdict> verdicts,
        out string diagnostic)
    {
        verdicts = [];
        diagnostic = string.Empty;
        if (verification is null)
        {
            diagnostic = "reviewer verification is missing.";
            return false;
        }

        string? verdictsJson = null;
        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "criteria_verdicts", out var value))
            {
                verdictsJson = value;
            }
        }

        if (string.IsNullOrWhiteSpace(verdictsJson))
        {
            diagnostic = "reviewer WORKER_RESULT does not contain a one-line criteria_verdicts JSON array.";
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<CriterionVerdict>>(
                verdictsJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is null ||
                parsed.Any(item =>
                    item is null || item.CriterionIndex < 0 ||
                    item.Verdict is not ("met" or "not-met" or "not-verifiable") ||
                    string.IsNullOrWhiteSpace(item.Evidence)))
            {
                diagnostic = "criteria_verdicts JSON contains an invalid criterion_index, verdict, or evidence value.";
                return false;
            }

            verdicts = parsed;
            return true;
        }
        catch (JsonException ex)
        {
            diagnostic = ex.Message;
            return false;
        }
    }

    public static bool TryFindPassVerdict(TaskVerificationRecord? verification)
    {
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "verdict", out var verdict) &&
                verdict.Trim().Equals("pass", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindHardFailureBlocker(TaskVerificationRecord? verification, out string blocker)
    {
        blocker = string.Empty;
        if (verification is null ||
            !TryFindBlocker(verification, out blocker))
        {
            return false;
        }

        if (!verification.Succeeded || !verification.HasCommittedChanges)
        {
            return true;
        }

        return TryFindFailingTests(verification, out _);
    }

    public static bool TryFindAdvisoryBlocker(TaskVerificationRecord? verification, out string blocker)
    {
        blocker = string.Empty;
        return verification is not null &&
            TryFindBlocker(verification, out blocker) &&
            !TryFindHardFailureBlocker(verification, out _);
    }

    public static bool TryFindTesterWorkerResultBlocker(
        TaskSpec task,
        TaskVerificationRecord? verification,
        out string blocker)
    {
        blocker = string.Empty;
        return task.RequiredRole == AgentRole.Tester &&
            TryGetBlockersStatus(verification, out var status) &&
            status == BlockersStatus.Present &&
            TryFindBlocker(verification, out blocker);
    }

    public static bool IsAdvisoryNoChangeContractBlocker(TaskSpec task, TaskVerificationRecord? verification)
    {
        return verification is { Succeeded: true } &&
            IsNoChangeContractRole(task) &&
            TryFindBlocker(verification, out _) &&
            !TryFindFailingTests(verification, out _);
    }

    public static bool TryFindFailingTests(TaskVerificationRecord? verification, out string tests)
    {
        if (!TryFindTests(verification, out tests))
        {
            tests = string.Empty;
            return false;
        }

        if (TryParseTestsStatus(tests, out var status))
        {
            if (status == TestsStatus.Fail)
            {
                return true;
            }

            tests = string.Empty;
            return false;
        }

        if (TestsReportFailure(tests))
        {
            return true;
        }

        tests = string.Empty;
        return false;
    }

    public static bool TryFindUnstructuredFailingTests(TaskVerificationRecord? verification, out string tests)
    {
        if (TryFindTests(verification, out tests) &&
            !TryParseTestsStatus(tests, out _) &&
            TestsReportFailure(tests))
        {
            return true;
        }

        tests = string.Empty;
        return false;
    }

    public static bool TryGetTestsStatus(TaskVerificationRecord? verification, out TestsStatus status)
    {
        status = TestsStatus.Unknown;
        return TryFindTests(verification, out var tests) &&
            TryParseTestsStatus(tests, out status);
    }

    public static bool TryGetTestsStatus(string workerOutput, out TestsStatus status)
    {
        status = TestsStatus.Unknown;
        return TryFindTests(workerOutput, out var tests) &&
            TryParseTestsStatus(tests, out status);
    }

    public static bool TryGetBlockersStatus(TaskVerificationRecord? verification, out BlockersStatus status)
    {
        status = BlockersStatus.Unknown;
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "blockers", out var value) &&
                TryParseBlockersStatus(value, out status))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryGetBlockersStatus(string workerOutput, out BlockersStatus status)
    {
        status = BlockersStatus.Unknown;
        foreach (var line in EnumerateWorkerResultLines(SplitRetainedLines(workerOutput)))
        {
            if (TryFindField(line, "blockers", out var value) &&
                TryParseBlockersStatus(value, out status))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindBlocker(string workerOutput, out string blocker)
    {
        blocker = string.Empty;
        foreach (var line in EnumerateWorkerResultLines(SplitRetainedLines(workerOutput)))
        {
            if (TryFindBlockersField(line, out blocker) ||
                TryFindBlockerMarkedFinding(line, out blocker))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindBlockers(string workerOutput, out IReadOnlyList<string> blockers)
    {
        blockers = [];
        if (!TryFindBlocker(workerOutput, out var blocker))
        {
            return false;
        }

        blockers = SplitBlockerFindings(blocker);
        return blockers.Count > 0;
    }

    public static bool TryFindPremiseInvalidEvidence(TaskVerificationRecord? verification, out string evidence)
    {
        evidence = string.Empty;
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (!TryFindField(line, "blockers", out var value) ||
                !TryReadCanonicalEvidence(value, "premise-invalid", out evidence))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    public static bool TryFindPremiseInvalidEvidence(string workerOutput, out string evidence)
    {
        evidence = string.Empty;
        foreach (var line in EnumerateWorkerResultLines(SplitRetainedLines(workerOutput)))
        {
            if (TryFindField(line, "blockers", out var value) &&
                TryReadCanonicalEvidence(value, "premise-invalid", out evidence))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindTests(TaskVerificationRecord? verification, out string tests)
    {
        tests = string.Empty;
        if (verification is null)
        {
            return false;
        }

        foreach (var line in EnumerateWorkerResultLines(verification))
        {
            if (TryFindField(line, "tests", out tests))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryFindTests(string workerOutput, out string tests)
    {
        tests = string.Empty;
        foreach (var line in EnumerateWorkerResultLines(SplitRetainedLines(workerOutput)))
        {
            if (TryFindField(line, "tests", out tests))
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryGetAssignedScopeComplete(
        string workerOutput,
        out bool assignedScopeComplete,
        out string? diagnostic)
    {
        assignedScopeComplete = false;
        diagnostic = null;
        var values = EnumerateCompleteWorkerResultLines(SplitRetainedLines(workerOutput))
            .Where(line => TryFindField(line, "assigned_scope_complete", out _))
            .Select(line =>
            {
                TryFindField(line, "assigned_scope_complete", out var value);
                return value;
            })
            .ToArray();
        if (values.Length == 0)
        {
            return false;
        }

        if (values.Length != 1 || !bool.TryParse(values[0], out assignedScopeComplete))
        {
            diagnostic = values.Length > 1
                ? "assigned_scope_complete must appear exactly once with true or false."
                : "assigned_scope_complete requires true or false.";
            assignedScopeComplete = false;
            return false;
        }

        return true;
    }

    public static bool? GetAssignedScopeComplete(TaskVerificationRecord? verification)
    {
        // The dispatch result owner parses this optional field once before recording the
        // verification. Classification uses that durable observation without reparsing output.
        return verification?.AssignedScopeComplete;
    }

    public static bool HasCompleteWorkerResult(string workerOutput)
    {
        var fields = EnumerateWorkerResultLines(SplitRetainedLines(workerOutput))
            .Select(line => TryFindField(line, out var fieldName, out _) ? fieldName : null)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return AgentOutputDirectives.WorkerResultFieldNames.All(fields.Contains);
    }

    public static bool TryFindMalformedEvidenceBoundOutcome(string workerOutput, out string diagnostic)
    {
        diagnostic = string.Empty;
        foreach (var line in EnumerateWorkerResultLines(SplitRetainedLines(workerOutput)))
        {
            if (TryFindField(line, "tests", out var tests) &&
                string.Equals(ReadLeadingWorkerResultToken(tests), "inconclusive", StringComparison.Ordinal) &&
                !TryReadCanonicalEvidence(tests, "inconclusive", out _))
            {
                diagnostic = "tests: inconclusive requires 'inconclusive - <current-round evidence>'.";
                return true;
            }

            if (TryFindField(line, "blockers", out var blockers) &&
                string.Equals(ReadLeadingWorkerResultToken(blockers), "premise-invalid", StringComparison.Ordinal) &&
                !TryReadCanonicalEvidence(blockers, "premise-invalid", out _))
            {
                diagnostic = "blockers: premise-invalid requires 'premise-invalid - <fact and evidence>'.";
                return true;
            }
        }

        if (!TryGetAssignedScopeComplete(workerOutput, out _, out var assignedScopeDiagnostic) &&
            assignedScopeDiagnostic is not null)
        {
            diagnostic = assignedScopeDiagnostic;
            return true;
        }

        return false;
    }

    private static IEnumerable<string> EnumerateWorkerResultLines(TaskVerificationRecord verification)
    {
        return EnumerateWorkerResultLines(EnumerateEvidenceLines(verification));
    }

    private static IEnumerable<string> EnumerateWorkerResultLines(IEnumerable<string> evidenceLines)
    {
        List<string>? latestBlock = null;
        var currentBlock = new List<string>();
        var fieldScanFallback = new List<string>();
        var inBlock = false;

        foreach (var rawLine in evidenceLines)
        {
            var line = NormalizeWorkerResultLine(rawLine);
            if (line.Length > 0)
            {
                fieldScanFallback.Add(line);
            }

            if (IsWorkerResultOpener(line))
            {
                fieldScanFallback.Clear();
                inBlock = true;
                currentBlock.Clear();
                continue;
            }

            if (IsWorkerResultEndMarker(line))
            {
                if (inBlock)
                {
                    latestBlock = [.. currentBlock];
                    currentBlock.Clear();
                    inBlock = false;
                }

                continue;
            }

            if (inBlock && line.Length > 0)
            {
                currentBlock.Add(line);
            }
        }

        if (inBlock)
        {
            latestBlock = [.. currentBlock];
        }

        if (latestBlock is null)
        {
            foreach (var line in fieldScanFallback)
            {
                if (TryFindField(line, out _, out _))
                {
                    yield return line;
                }
            }

            yield break;
        }

        foreach (var line in latestBlock)
        {
            yield return line;
        }
    }

    private static IEnumerable<string> EnumerateCompleteWorkerResultLines(IEnumerable<string> evidenceLines)
    {
        List<string>? latestCompleteBlock = null;
        var currentBlock = new List<string>();
        var inBlock = false;

        foreach (var rawLine in evidenceLines)
        {
            var line = NormalizeWorkerResultLine(rawLine);
            if (IsWorkerResultOpener(line))
            {
                inBlock = true;
                currentBlock.Clear();
                continue;
            }

            if (IsWorkerResultEndMarker(line))
            {
                if (inBlock)
                {
                    latestCompleteBlock = [.. currentBlock];
                    currentBlock.Clear();
                    inBlock = false;
                }

                continue;
            }

            if (inBlock && line.Length > 0)
            {
                currentBlock.Add(line);
            }
        }

        // A newer unterminated block is truncation, not a fallback to an older declaration.
        return inBlock ? [] : latestCompleteBlock ?? [];
    }

    private static bool TryFindBlockersField(string line, out string blocker)
    {
        blocker = string.Empty;
        if (!TryFindField(line, "blockers", out var value))
        {
            return false;
        }

        if (IsNoBlockerValue(value))
        {
            return false;
        }

        blocker = value;
        return true;
    }

    private static IReadOnlyList<string> SplitBlockerFindings(string blocker)
    {
        var findings = blocker
            .Replace("\r\n", "\n")
            .Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.TrimStart('-', '*', ' '))
            .Where(item => item.Length > 0)
            .ToList();

        return findings.Count == 0 ? [blocker.Trim()] : findings;
    }

    private static bool TryFindBlockerMarkedFinding(string line, out string blocker)
    {
        blocker = string.Empty;
        if (!line.Contains("blocker", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ReviewerFindingsLineBlocker.TryReadFindingsLine(line, out blocker))
        {
            return blocker.Length > 0;
        }

        if (ContainsBlockerClassification(line) || line.StartsWith("blocker:", StringComparison.OrdinalIgnoreCase))
        {
            blocker = line;
            return true;
        }

        return false;
    }

    private static bool TryFindField(string line, string fieldName, out string value)
    {
        value = string.Empty;
        if (!TryFindField(line, out var key, out value) ||
            !string.Equals(key, fieldName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static bool TryFindField(string line, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        var sep = line.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0)
        {
            return false;
        }

        key = NormalizeWorkerResultKey(line[..sep]);
        value = line[(sep + 1)..].Trim();
        return true;
    }

    private static bool TestsReportFailure(string value)
    {
        var normalized = value.Trim();
        if (normalized.Length == 0)
        {
            return false;
        }

        if (!normalized.Contains("fail", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !normalized.Contains("failed: 0", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("failures: 0", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("0 failed", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("0 failures", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains("no failures", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseTestsStatus(string value, out TestsStatus status)
    {
        status = ReadLeadingWorkerResultToken(value) switch
        {
            "pass" => TestsStatus.Pass,
            "fail" => TestsStatus.Fail,
            "not-run" => TestsStatus.NotRun,
            "deferred" => TestsStatus.Deferred,
            "inconclusive" when TryReadCanonicalEvidence(value, "inconclusive", out _) => TestsStatus.Inconclusive,
            _ => TestsStatus.Unknown
        };

        return status != TestsStatus.Unknown;
    }

    private static bool TryReadCanonicalEvidence(string value, string token, out string evidence)
    {
        evidence = string.Empty;
        var prefix = $"{token} - ";
        var trimmed = value.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        evidence = trimmed[prefix.Length..].Trim();
        return evidence.Length > 0;
    }

    private static bool TryParseBlockersStatus(string value, out BlockersStatus status)
    {
        var token = ReadLeadingWorkerResultToken(value);
        if (token.Length == 0)
        {
            status = BlockersStatus.Unknown;
            return false;
        }

        status = string.Equals(token, "none", StringComparison.OrdinalIgnoreCase)
            ? BlockersStatus.None
            : BlockersStatus.Present;
        return true;
    }

    private static bool IsNeedsWorkVerdict(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        return normalized.Equals("needs-work", StringComparison.Ordinal) ||
            normalized.StartsWith("needs-work ", StringComparison.Ordinal) ||
            normalized.StartsWith("needs-work-", StringComparison.Ordinal) ||
            normalized.StartsWith("needs-work:", StringComparison.Ordinal);
    }

    private static string ReadLeadingWorkerResultToken(string value)
    {
        var trimmed = value.Trim();
        var length = 0;
        while (length < trimmed.Length)
        {
            var ch = trimmed[length];
            if (char.IsLetterOrDigit(ch) || ch == '-')
            {
                length++;
                continue;
            }

            break;
        }

        return length == 0 ? string.Empty : trimmed[..length].ToLowerInvariant();
    }

    private static bool IsNoChangeContractRole(TaskSpec task)
    {
        return task.RequiredRole switch
        {
            AgentRole.Researcher => true,
            // A Tester never owes file changes: execution defers to the Conductor and tests: deferred
            // is the correct output. Inferring otherwise from task prose rejected correct work whenever
            // a plan happened to mention modifying tests. Mirrors the fix already applied to
            // BackgroundDispatchRunner.IsVerificationOnlyTesterCompletion.
            AgentRole.Tester => true,
            _ => false
        };
    }
    private static bool ContainsBlockerClassification(string line)
    {
        var normalized = line
            .Replace("\"", "", StringComparison.Ordinal)
            .Replace("'", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Trim();

        return normalized.Contains("severity: blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("severity=blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("type: blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("type=blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("kind: blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("kind=blocker", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("isblocker: true", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("isblocker=true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNoBlockerValue(string value)
    {
        if (TryParseBlockersStatus(value, out var status))
        {
            return status == BlockersStatus.None;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (value.StartsWith('<') && value.EndsWith('>'))
        {
            return true;
        }

        return value.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("none ", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("none-", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("none.", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("none:", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateEvidenceLines(TaskVerificationRecord verification)
    {
        if (verification.EvidenceSource == VerificationEvidenceSource.Dispatch && verification.DispatchAttemptAt is not null)
        {
            foreach (var line in SplitRetainedLines(verification.AuthoritativeStandardOutput))
                yield return line;
            yield break;
        }
        // A dispatch's stdout is the worker-authored response. Stderr can contain the
        // launcher prompt and upstream WORKER_RESULT blocks, so it is never an
        // authoritative source for the completed round's result.
        foreach (var line in SplitRetainedLines(verification.StandardOutput))
        {
            yield return line;
        }

        foreach (var line in ReadArtifactLines(verification.StandardOutputPath))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> SplitRetainedLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return line;
        }
    }

    private static IEnumerable<string> ReadArtifactLines(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            yield break;
        }

        StreamReader reader;
        try
        {
            reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        using (reader)
        {
            while (true)
            {
                string? line;
                try
                {
                    line = reader.ReadLine();
                }
                catch (IOException)
                {
                    yield break;
                }
                catch (UnauthorizedAccessException)
                {
                    yield break;
                }

                if (line is null)
                {
                    yield break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    yield return line;
                }
            }
        }
    }

    private static string NormalizeWorkerResultLine(string line)
    {
        return WorkerResultMarkdownEmphasis.Normalize(WorkerResultLineUnwrap.Unwrap(line.Trim()));
    }

    private static bool IsWorkerResultOpener(string line)
    {
        var normalized = NormalizeWorkerResultMarker(line).TrimEnd(':').Trim();
        return string.Equals(normalized, "WORKER_RESULT", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWorkerResultEndMarker(string line)
    {
        var normalized = NormalizeWorkerResultMarker(line);
        return string.Equals(normalized, "END_WORKER_RESULT", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeWorkerResultKey(string key)
    {
        return NormalizeWorkerResultMarker(key).TrimStart('-', ' ').Trim();
    }

    private static string NormalizeWorkerResultMarker(string text)
    {
        var trimmed = text.Trim();
        var buffer = new char[trimmed.Length];
        var length = 0;
        foreach (var ch in trimmed)
        {
            if (ch is not ('#' or '*' or '`'))
            {
                buffer[length++] = ch;
            }
        }

        return new string(buffer, 0, length).Trim();
    }
}
