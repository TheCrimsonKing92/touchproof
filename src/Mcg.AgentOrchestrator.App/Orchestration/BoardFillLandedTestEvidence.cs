using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record BoardFillLandedTestEvidence(string GoalId, string Commit, IReadOnlySet<string> ChangedTests);

internal static class BoardFillLandedTestEvidenceReader
{
    internal static IReadOnlyList<BoardFillLandedTestEvidence> Read(string itemId, IEnumerable<Goal> goals,
        string directory, string integrationBranch) =>
        FromLinked(AuthorLinkedLandedGoals.Collect(itemId, goals, directory, integrationBranch),
            commit => ChangedPaths(directory, commit));

    internal static IReadOnlyList<BoardFillLandedTestEvidence> FromLinked(
        IReadOnlyList<AuthorLinkedLandedGoal> linked, Func<string, IReadOnlyList<string>?> changedPaths)
    {
        var result = new List<BoardFillLandedTestEvidence>();
        foreach (var goal in linked)
        {
            if (string.IsNullOrWhiteSpace(goal.Commit)) continue;
            IReadOnlyList<string>? paths;
            try { paths = changedPaths(goal.Commit); }
            catch (Exception) { continue; } // Other integrations can still supply evidence.
            if (paths is null) continue;
            var tests = paths.Where(path => path.StartsWith("tests/", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            result.Add(new(goal.GoalId, goal.Commit, tests));
        }
        return result;
    }

    private static IReadOnlyList<string>? ChangedPaths(string directory, string commit)
    {
        // Compare a merge with the receiving branch. Splitting renames keeps only destinations.
        var diff = GitCli.RunWithRawUtf8Output(directory, "show", "--format=", "--root",
            "--diff-merges=first-parent", "--no-renames", "--diff-filter=d", "--name-only", "-z", commit, "--");
        if (!diff.Succeeded || diff.DrainTimedOut || !diff.ProcessStarted) return null;
        return diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
