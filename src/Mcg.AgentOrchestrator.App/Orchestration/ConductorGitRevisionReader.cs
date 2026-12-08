using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static partial class ConductorGitRevisionReader
{
    internal static GateReadyCandidateRevisionPair ReadRequiredPair(string worktreePath, string integrationBranch) =>
        new(
            ReadRequiredCommit(worktreePath, "HEAD"),
            ReadRequiredCommit(worktreePath, $"{integrationBranch}^{{commit}}"));

    internal static GateReadyCandidateRevisionPair? TryReadGoalPair(
        string? executionDirectory, string integrationBranch, GoalId goalId)
    {
        var path = executionDirectory is null ? null : GoalWorktrees.TryResolve(executionDirectory, goalId);
        if (path is null) return null;
        try { return ReadRequiredPair(path, integrationBranch); }
        catch (InvalidOperationException) { return null; }
    }

    internal static string ReadRequiredCommit(string worktreePath, string reference)
    {
        if (GitRevisionReader.Shared.TryResolve(worktreePath, reference, out var objectId) &&
            TryNormalize(objectId, out var resolved)) return resolved;

        throw new InvalidOperationException(
            $"The in-process revision read could not resolve git reference '{reference}' to a commit.");
    }

    internal static bool IsValid(string? revision) => TryNormalize(revision, out _);

    internal static bool TryNormalize(string? revision, out string normalized)
    {
        normalized = revision?.Trim().ToLowerInvariant() ?? string.Empty;
        return CandidateShaPattern().IsMatch(normalized);
    }

    [GeneratedRegex(
        @"^[0-9a-f]{7,64}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CandidateShaPattern();
}
