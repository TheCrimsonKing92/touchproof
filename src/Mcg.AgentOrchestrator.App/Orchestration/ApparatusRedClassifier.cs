using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

/// <summary>One failing test of a RED, with every input the classification needs already resolved.</summary>
internal sealed record ApparatusRedFailingTest(
    string CheckName,
    string TestIdentity,
    string? ExceptionSignature,
    IReadOnlyList<string> ResolvedSourcePaths,
    bool InsideChangedPaths,
    bool HasCrossGoalOccurrence,
    bool CandidateRerunPassed = false,
    bool CandidateRerunFailed = false,
    string? FailureMessage = null,
    string? MessageFingerprint = null,
    IReadOnlyList<string>? ReferencedChangedTypes = null,
    bool CandidateRerunNotExecuted = false,
    string? CandidateRerunInfrastructureSignature = null,
    AcceptanceConfirmedLaneFailure? ConfirmedLaneFailure = null,
    AcceptanceTestFailureAttribution? BaselineAttribution = null,
    bool ReadsRepositorySources = false);

/// <summary>Materialized classification inputs. No I/O happens below this record.</summary>
internal sealed record ApparatusRedEvidence(
    IReadOnlyList<string> ChangedPaths,
    IReadOnlyList<ApparatusRedFailingTest> FailingTests,
    bool EveryFailedCheckHasTestIdentities,
    int RegateCount,
    int RegateCap,
    bool WithinAttemptRerunExplained = false);

internal abstract record ApparatusRedDisposition
{
    internal sealed record AttributionPending(
        IReadOnlyList<ApparatusRedFailingTest> PendingTests, string OtherEvidenceKind) : ApparatusRedDisposition;

    /// <summary>Take today's path unchanged: reopen the Developer exactly as before.</summary>
    internal sealed record Genuine(string Reason) : ApparatusRedDisposition;

    /// <summary>Restore Verified for a re-gate on the next tick, like a typed apparatus fault.</summary>
    internal sealed record Regate(
        string EvidenceKind,
        IReadOnlyList<string> TestIdentities,
        int RegateOrdinal,
        int RegateCap) : ApparatusRedDisposition;

    /// <summary>The per-goal re-gate bound is spent: escalate to the operator, never to a paid round.</summary>
    internal sealed record BoundExhausted(
        string EvidenceKind,
        IReadOnlyList<string> TestIdentities,
        int RegateCount,
        int RegateCap) : ApparatusRedDisposition;
}

internal static class ApparatusRedClassifier
{
    internal const string CrossGoalEvidenceKind = "cross-goal-flake";
    internal const string CandidateRerunEvidenceKind = "candidate-rerun-pass";
    internal const string CandidateRerunNotExecutedEvidenceKind = "candidate-rerun-not-executed";
    internal const string BaselineNotExecutedEvidenceKind = "baseline-not-executed";
    internal const string BoundExhaustedToken = "apparatus-regate-bound-exhausted";

    /// <summary>
    /// A RED is apparatus only if the whole conjunction holds. Every gap fails closed to
    /// <see cref="ApparatusRedDisposition.Genuine"/>: misclassifying a genuine RED as apparatus would
    /// silently swallow a real failure, which is far costlier than the paid round this replaces.
    /// </summary>
    internal static ApparatusRedDisposition Classify(ApparatusRedEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        if (evidence.ChangedPaths.Count == 0)
        {
            return new ApparatusRedDisposition.Genuine(
                "candidate changed paths are unknown, so the candidate/apparatus boundary cannot be drawn");
        }

        if (!evidence.EveryFailedCheckHasTestIdentities)
        {
            return new ApparatusRedDisposition.Genuine(
                "a failing check carries no test identity, so there is nothing to locate outside the candidate");
        }

        if (evidence.FailingTests.Count == 0)
        {
            return new ApparatusRedDisposition.Genuine("the RED carries no failing test identities");
        }

        var evidenceKinds = new List<string>();
        var pendingTests = new List<ApparatusRedFailingTest>();
        foreach (var failingTest in evidence.FailingTests)
        {
            if (failingTest.ResolvedSourcePaths.Count == 0)
            {
                return new ApparatusRedDisposition.Genuine(
                    $"failing test {failingTest.TestIdentity} could not be placed in a source file");
            }

            if (failingTest.InsideChangedPaths)
            {
                return new ApparatusRedDisposition.Genuine(
                    $"failing test {failingTest.TestIdentity} lives inside the candidate's changed paths");
            }

            if (MessageNamesCandidatePath(failingTest.FailureMessage, evidence.ChangedPaths))
            {
                return new ApparatusRedDisposition.Genuine(
                    $"failing test {failingTest.TestIdentity} names a candidate changed path or type");
            }

            if (!string.IsNullOrWhiteSpace(failingTest.ExceptionSignature))
            {
                evidenceKinds.Add(ApparatusInfrastructureSignatures.EvidenceKind);
                continue;
            }

            // A confirmed inherited failure still needs the existing cross-goal/apparatus
            // evaluation below; baseline attribution alone is not an apparatus reason.
            var hasInheritedBaseline = failingTest.ConfirmedLaneFailure is not null &&
                failingTest.BaselineAttribution is { Origin: AcceptanceTestFailureOrigin.Inherited } inherited &&
                !string.IsNullOrWhiteSpace(inherited.Evidence);
            if (failingTest.CandidateRerunFailed && !hasInheritedBaseline)
            {
                if (failingTest.ConfirmedLaneFailure is not null && failingTest.HasCrossGoalOccurrence &&
                    failingTest.BaselineAttribution is { Origin: AcceptanceTestFailureOrigin.Unattributed } baseline &&
                    !string.IsNullOrWhiteSpace(baseline.Evidence))
                {
                    pendingTests.Add(failingTest);
                    evidenceKinds.Add(CrossGoalEvidenceKind);
                    continue;
                }
                return new ApparatusRedDisposition.Genuine(
                    $"failing test {failingTest.TestIdentity} failed again on the candidate");
            }

            if (failingTest.HasCrossGoalOccurrence)
            {
                evidenceKinds.Add(CrossGoalEvidenceKind);
                continue;
            }

            if (failingTest.CandidateRerunPassed)
            {
                if (failingTest.ReferencedChangedTypes is { Count: > 0 } types)
                {
                    return new ApparatusRedDisposition.Genuine(
                        $"failing test {failingTest.TestIdentity} references candidate-changed type {string.Join(", ", types)}; " +
                        "one passing candidate rerun does not separate a candidate-introduced race from a flake");
                }

                evidenceKinds.Add(CandidateRerunEvidenceKind);
                continue;
            }

            if (failingTest.CandidateRerunNotExecuted &&
                !string.IsNullOrWhiteSpace(failingTest.CandidateRerunInfrastructureSignature))
            {
                if (failingTest.ReferencedChangedTypes is { Count: > 0 } types)
                {
                    return new ApparatusRedDisposition.Genuine(
                        $"failing test {failingTest.TestIdentity} references candidate-changed type {string.Join(", ", types)}; " +
                        "a candidate rerun that did not execute does not exclude a candidate-introduced failure");
                }

                if (failingTest.ReadsRepositorySources)
                {
                    return new ApparatusRedDisposition.Genuine(
                        $"failing test {failingTest.TestIdentity} is a source-reading guard test and cannot be separated " +
                        "from the candidate without a baseline that executed; candidate rerun did not execute: " +
                        failingTest.CandidateRerunInfrastructureSignature);
                }

                evidenceKinds.Add(CandidateRerunNotExecutedEvidenceKind);
                continue;
            }

            if (failingTest.BaselineAttribution is { Origin: AcceptanceTestFailureOrigin.Unattributed } baselineAttribution &&
                ApparatusInfrastructureSignatures.Match(baselineAttribution.Evidence) is not null)
            {
                if (failingTest.ReferencedChangedTypes is { Count: > 0 } types)
                {
                    return new ApparatusRedDisposition.Genuine(
                        $"failing test {failingTest.TestIdentity} references candidate-changed type {string.Join(", ", types)}; " +
                        "a baseline arm that did not execute does not exclude a candidate-introduced failure");
                }

                if (failingTest.ReadsRepositorySources)
                {
                    return new ApparatusRedDisposition.Genuine(
                        $"failing test {failingTest.TestIdentity} is a source-reading guard test and cannot be separated " +
                        "from the candidate without a baseline that executed; baseline evidence: " +
                        baselineAttribution.Evidence);
                }

                evidenceKinds.Add(BaselineNotExecutedEvidenceKind);
                continue;
            }

            return new ApparatusRedDisposition.Genuine(
                $"failing test {failingTest.TestIdentity} has neither a recorded infrastructure signature " +
                "nor a prior cross-goal occurrence");
        }

        if (evidence.WithinAttemptRerunExplained)
        {
            evidenceKinds.Add(WithinAttemptRerunApparatusEvidence.EvidenceKind);
        }

        var evidenceKind = string.Join(
            "+",
            evidenceKinds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        // Finish the census first: any genuine reason wins regardless of identity order. Pending
        // attribution outranks cross-goal history and its cap, without spending another re-gate.
        if (pendingTests.Count > 0)
            return new ApparatusRedDisposition.AttributionPending(
                pendingTests.OrderBy(test => test.CheckName, StringComparer.Ordinal)
                    .ThenBy(test => test.TestIdentity, StringComparer.Ordinal).ToArray(), evidenceKind);
        var identities = evidence.FailingTests
            .Select(failingTest => failingTest.TestIdentity)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        return evidence.RegateCount >= evidence.RegateCap
            ? new ApparatusRedDisposition.BoundExhausted(
                evidenceKind,
                identities,
                evidence.RegateCount,
                evidence.RegateCap)
            : new ApparatusRedDisposition.Regate(
                evidenceKind,
                identities,
                evidence.RegateCount + 1,
                evidence.RegateCap);
    }

    internal static bool MessageNamesCandidatePath(string? message, IReadOnlyList<string> changedPaths)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        foreach (var changedPath in changedPaths)
        {
            var normalized = RepositoryPath.Normalize(changedPath);
            if (ContainsBounded(message, normalized) ||
                ContainsBounded(message, normalized.Replace('/', '\\')))
            {
                return true;
            }

            var fileName = normalized[(normalized.LastIndexOf('/') + 1)..];
            var stem = fileName.Split('.')[0];
            if (stem.Length >= 8 && ContainsBounded(message, stem))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsBounded(string message, string token)
    {
        if (token.Length == 0)
        {
            return false;
        }

        var start = 0;
        while ((start = message.IndexOf(token, start, StringComparison.Ordinal)) >= 0)
        {
            var end = start + token.Length;
            if ((start == 0 || !IsIdentifierCharacter(message[start - 1])) &&
                (end == message.Length || !IsIdentifierCharacter(message[end])))
            {
                return true;
            }

            start++;
        }

        return false;
    }

    private static bool IsIdentifierCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';
}
