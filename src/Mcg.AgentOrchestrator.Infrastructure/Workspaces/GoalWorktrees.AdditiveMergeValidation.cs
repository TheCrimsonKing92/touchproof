using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static partial class GoalWorktrees
{
    internal const string AdditiveMergeCompletedDetail = "additive-conflict-auto-merge";

    internal static GoalWorktreeRebaseResult? TryResumeAdditiveMergeValidation(
        string worktree, string branch, string baseBranch, GoalId goalId,
        out PendingAdditiveMergeValidation? pending)
    {
        pending = null;
        try
        {
            pending = PendingAdditiveMergeValidation.Read(worktree);
            if (pending is null)
                return null;
            if (!TryEnsureNoGitOperation(worktree, (dir, args) => RunAdditiveGit(dir, args), out var failure))
                return AdditiveMergeValidationFailure(branch, goalId, failure);
            if (!TryReadCleanAdditiveHead(worktree, branch, out var head, out var deadline) ||
                (head != pending.CandidateHead && head != pending.OriginalHead))
                return AdditiveMergeValidationFailure(branch, goalId,
                    deadline?.Describe() ?? "pending additive merge checkout or candidate has changed");

            if (head == pending.OriginalHead)
            {
                // The reset restored HEAD before rollback validation could finish.
                pending.Complete();
                pending = null;
                return null;
            }

            // The landing or dispatch caller still has to apply its candidate-specific obligations.
            return Rebased(branch, baseBranch, goalId, [], null) with { Detail = AdditiveMergeCompletedDetail };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or InvalidDataException)
        {
            return AdditiveMergeValidationFailure(branch, goalId, exception.Message);
        }
    }

    internal static GoalWorktreeRebaseResult? TryResumeAdditiveMergeWithCurrentTrunk(
        string worktree, string branch, string baseBranch, string trunkBranch, GoalId goalId,
        out PendingAdditiveMergeValidation? pending)
    {
        var resumed = TryResumeAdditiveMergeValidation(worktree, branch, baseBranch, goalId, out pending);
        if (resumed?.Status != GoalWorktreeRebaseStatus.Rebased)
            return resumed;

        var ancestry = RunAdditiveGit(worktree, "merge-base", "--is-ancestor",
            $"refs/heads/{trunkBranch}", pending!.CandidateHead);
        return CompleteGit(ancestry) ? resumed : AdditiveMergeValidationFailure(branch, goalId,
            $"could not confirm that the saved additive merge contains current {trunkBranch}");
    }

    private static GoalWorktreeRebaseResult AdditiveMergeValidationFailure(string branch, GoalId goalId, string detail) =>
        new(GoalWorktreeRebaseStatus.Failed, branch,
            $"Additive conflict auto-merge could not verify the checkout for {branch} ({detail}).",
            [], $"goal-recovery {Prefix(goalId)}", Detail: detail);

    // The private Git directory scopes this record to the checkout and keeps it outside status scans.
    internal sealed record PendingAdditiveMergeValidation(
        string MarkerPath, string OriginalHead, string CandidateHead, bool RatchetOnly)
    {
        internal static PendingAdditiveMergeValidation Record(
            string worktree, string originalHead, string candidateHead, bool ratchetOnly)
        {
            var path = ResolvePath(worktree);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, [originalHead, candidateHead, ratchetOnly.ToString()]);
                File.Move(temporary, path);
            }
            finally
            {
                File.Delete(temporary);
            }
            return new(path, originalHead, candidateHead, ratchetOnly);
        }

        internal static PendingAdditiveMergeValidation? Read(string worktree)
        {
            var path = ResolvePath(worktree);
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (FileNotFoundException) { return null; }

            if (lines.Length != 3 || !IsObjectId(lines[0]) || !IsObjectId(lines[1]) ||
                lines[0] == lines[1] || !bool.TryParse(lines[2], out var ratchetOnly))
                throw new InvalidDataException("The pending additive merge validation record is invalid.");
            return new(path, lines[0], lines[1], ratchetOnly);
        }

        internal void Complete() => File.Delete(MarkerPath);

        private static bool IsObjectId(string head) => head.Length is 40 or 64 && head.All(Uri.IsHexDigit);

        private static string ResolvePath(string worktree)
        {
            var directory = GitPathQuery.Run(worktree,
                () => RunAdditiveGit(worktree, "rev-parse", "--path-format=absolute", "--git-dir"),
                "--path-format=absolute", "--git-dir");
            var path = directory.Output.TrimEnd('\r', '\n');
            if (!CompleteGit(directory) || !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException("Could not locate the worktree Git directory for additive merge validation.");
            return Path.Combine(path, "mcg-additive-merge-validation");
        }
    }
}
