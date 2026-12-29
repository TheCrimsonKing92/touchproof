using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class SourceArmCustodyTransitions
{
    internal enum State
    {
        Requested, CandidateChecked, Provisioned, Fenced, Mutated, Running, Restored, RestorationUnverified, Preserved
    }

    internal sealed class Custody(string root, string candidateSha)
    {
        internal State Current { get; private set; } = State.Requested;
        internal State? RestorationOutcome { get; private set; }
        internal string? Reason { get; private set; }
        internal string? Tree { get; private set; }

        private void Require(State expected)
        {
            if (Current != expected)
                throw new InvalidOperationException($"Expected source arm {expected}, found {Current}.");
        }

        private void Preserve(string reason)
        {
            Reason = reason;
            Current = State.Preserved;
        }

        internal void CheckCandidate(bool accepted)
        {
            Require(State.Requested);
            if (accepted) Current = State.CandidateChecked;
            else Preserve("candidate-rejected");
        }

        internal GitCli.GitResult Provision(string candidatePath, string path)
        {
            Require(State.CandidateChecked);
            Tree = path;
            if (Path.GetDirectoryName(Path.GetFullPath(path)) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) ||
                Path.Exists(path))
            {
                Preserve("path-identity-mismatch");
                return new(1, "", Reason!);
            }

            // An interrupted add gives us no authority to remove a partial checkout.
            GitCli.GitResult add;
            try
            {
                add = GitCli.Run(candidatePath, "worktree", "add", "--detach", path, candidateSha);
            }
            catch
            {
                Preserve("creation-interrupted");
                throw;
            }
            if (!add.Succeeded || add.DrainTimedOut)
                Preserve("creation-failed");
            else
            {
                Reason = null;
                Current = State.Provisioned;
            }
            return add;
        }

        internal bool Fence(string path)
        {
            Require(State.Provisioned);
            if (path != Tree || !Directory.Exists(path))
                Preserve("path-identity-mismatch");
            else
            {
                Reason = "status-unreadable";
                var head = GitCli.Run(path, "rev-parse", "HEAD");
                var status = GitCli.Run(path, "status", "--porcelain", "--untracked-files=all");
                if (!head.Succeeded || head.DrainTimedOut || !status.Succeeded || status.DrainTimedOut)
                    Preserve("status-unreadable");
                else if (!string.Equals(head.Output.Trim(), candidateSha, StringComparison.OrdinalIgnoreCase))
                    Preserve("head-moved");
                else if (status.Output.Length != 0)
                    Preserve("dirty-worktree");
                else
                {
                    Reason = null;
                    Current = State.Fenced;
                }
            }
            return Current == State.Fenced;
        }

        internal void Mutate(bool completed)
        {
            Require(State.Fenced);
            Current = completed ? State.Mutated : State.Running;
        }

        internal void Start()
        {
            Require(State.Mutated);
            Current = State.Running;
        }

        internal void Restore(Func<string, GitCli.GitResult> remove)
        {
            Require(State.Running);
            try
            {
                var result = remove(Tree!);
                Reason = result.DrainTimedOut ? "removal-timed-out" :
                    !result.Succeeded ? "removal-failed" :
                    RemainingTreeReason();
            }
            catch (Exception)
            {
                Reason = "removal-threw";
            }
            Current = Reason is null ? State.Restored : State.RestorationUnverified;
            RestorationOutcome = Current;
        }

        private string? RemainingTreeReason()
        {
            // Path.Exists also returns false on access errors. Only absence verifies removal.
            try
            {
                File.GetAttributes(Tree!);
                return "directory-remains";
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "directory-unreadable";
            }
        }

        internal void PreserveTree()
        {
            Require(State.RestorationUnverified);
            Preserve(Reason!);
        }

        internal void Settle(Func<string, GitCli.GitResult> remove)
        {
            switch (Current)
            {
                case State.Requested: CheckCandidate(false); return;
                case State.CandidateChecked: Preserve("creation-skipped"); return;
                case State.Provisioned: Preserve(Reason ?? "fence-incomplete"); return;
                case State.Fenced: Mutate(false); break;
                case State.Mutated: Start(); break;
                case State.Preserved or State.Restored: return;
            }
            if (Current == State.Running) Restore(remove);
            if (Current == State.RestorationUnverified) PreserveTree();
        }

        internal string Receipt(string summary) => Current != State.Preserved || Tree is null ? summary :
            $"{summary}; source-arm custody={Current} outcome={RestorationOutcome ?? Current} reason={Reason} path={Tree}";
    }

    internal static async Task<FocusedEvidenceArmRunResult> RunAsync(
        string candidatePath, string candidateSha, SourceRevertedEvidenceContinuation? continuation,
        Func<Custody, Task<FocusedEvidenceArmRunResult>> body)
    {
        var root = OrchestratorTempRoot.GetPurposeDirectory(AcceptanceTempRootNames.FocusedEvidenceBaselinesRootDirectoryName);
        var custody = new Custody(root, candidateSha);
        if (continuation is not null) continuation.Custody = custody;
        FocusedEvidenceArmRunResult result;
        try
        {
            result = await body(custody).ConfigureAwait(false);
        }
        finally
        {
            custody.Settle(path => GitCli.Run(candidatePath, "worktree", "remove", "--force", path));
        }
        return result with { Summary = custody.Receipt(result.Summary) };
    }
}
