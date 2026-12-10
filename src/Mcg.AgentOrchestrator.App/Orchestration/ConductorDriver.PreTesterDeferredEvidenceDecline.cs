using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal enum PreTesterDeferredEvidenceDeclineClause
{
    None,
    RunnerNotConfigured,
    InvalidCandidate,
    InvalidBaseCommit,
    BaseEqualsCandidate,
    CandidateDiffUnavailable
}

internal static class PreTesterDeferredEvidenceDecline
{
    internal static PreTesterDeferredEvidenceDeclineClause Evaluate(
        bool runnerConfigured, TaskSpec developer, string? candidateSha, out string testsField)
    {
        WorkerResultBlockers.TryFindTests(developer.LastVerification, out testsField);
        var baseCommit = developer.LastDispatch?.BaseCommit;

        if (!runnerConfigured)
            return PreTesterDeferredEvidenceDeclineClause.RunnerNotConfigured;
        if (!ConductorGitRevisionReader.IsValid(candidateSha))
            return PreTesterDeferredEvidenceDeclineClause.InvalidCandidate;
        if (!ConductorGitRevisionReader.IsValid(baseCommit))
            return PreTesterDeferredEvidenceDeclineClause.InvalidBaseCommit;
        if (string.Equals(candidateSha, baseCommit, StringComparison.OrdinalIgnoreCase))
            return PreTesterDeferredEvidenceDeclineClause.BaseEqualsCandidate;
        return PreTesterDeferredEvidenceDeclineClause.None;
    }

    internal static string? Format(
        TaskSpec developer, PreTesterDeferredEvidenceDeclineClause clause, string? candidateSha, string? detail)
    {
        if (developer.LastDispatch is null ||
            clause != PreTesterDeferredEvidenceDeclineClause.CandidateDiffUnavailable &&
            developer.LastVerification is not { WorkerResultPresent: true })
            return null;

        var slug = clause switch
        {
            PreTesterDeferredEvidenceDeclineClause.RunnerNotConfigured => "runner-not-configured",
            PreTesterDeferredEvidenceDeclineClause.InvalidCandidate => "invalid-candidate",
            PreTesterDeferredEvidenceDeclineClause.InvalidBaseCommit => "invalid-base-commit",
            PreTesterDeferredEvidenceDeclineClause.BaseEqualsCandidate => "base-equals-candidate",
            PreTesterDeferredEvidenceDeclineClause.CandidateDiffUnavailable => "candidate-diff-unavailable",
            _ => throw new InvalidDataException("A pre-Tester decline must have a failing clause.")
        };
        return $"pre-tester-deferred-evidence declined: clause={slug} " +
            $"candidate={FormatPreTesterGuardValue(candidateSha)} " +
            $"base={FormatPreTesterGuardValue(developer.LastDispatch.BaseCommit)}" +
            (detail is null ? "" : $" reason={detail.ReplaceLineEndings(" ")}");
    }

    private static string FormatPreTesterGuardValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "<none>";
        var trimmed = value.Trim();
        return new string(trimmed.Take(64)
            .Select(character => char.IsWhiteSpace(character) ? '_' : character)
            .ToArray());
    }
}
