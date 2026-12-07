using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairInProcessRevisionReader
{
    internal static GateReadyCandidateRevisionPair? TryReadGoalPair(
        string? executionDirectory, string integrationBranch, GoalId goalId)
    {
        var (branch, main) = ReadGoalRevisions(executionDirectory, integrationBranch, goalId);
        return branch is not null && main is not null ? new(branch, main) : null;
    }

    internal static (string? BranchRevision, string? MainRevision) ReadGoalRevisions(
        string? executionDirectory, string integrationBranch, GoalId goalId)
    {
        if (executionDirectory is null || GoalWorktrees.TryResolve(executionDirectory, goalId) is not { } path)
            return default;

        // A branch ref already names a commit. Reading it directly also works with packed objects.
        return (ReadCommit(path, "HEAD"), ReadCommit(path, integrationBranch));
    }

    private static string? ReadCommit(string worktreePath, string reference) =>
        GitMetadataLookup.TryAnswerRead(worktreePath, ["rev-parse", reference],
                Environment.GetEnvironmentVariable, out var answer) &&
        answer.ExitCode == 0 && ConductorGitRevisionReader.TryNormalize(answer.Output, out var commit)
            ? commit
            : null;
}
