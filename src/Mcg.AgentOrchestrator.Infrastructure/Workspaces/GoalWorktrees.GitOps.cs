using System.Diagnostics;
using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static partial class GoalWorktrees
{
    public static bool HasChangesAgainstMain(string executionDirectory, GoalId goalId, string? trunkBranch = null)
    {
        var worktree = TryResolve(executionDirectory, goalId);
        if (worktree is null)
        {
            return false;
        }

        var baseBranch = GetCurrentBranchName(executionDirectory) ?? TrunkBranchName.Resolve(trunkBranch);
        var result = GitCli.Run(worktree, "diff", "--name-only", $"{baseBranch}...HEAD");
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output);
    }

    /// <summary>
    /// True when the goal worktree has no uncommitted changes (git status --porcelain is empty).
    /// </summary>
    public static bool IsWorktreeClean(string executionDirectory, GoalId goalId)
    {
        var worktree = TryResolve(executionDirectory, goalId);
        if (worktree is null)
        {
            return false;
        }

        return !GitCli.IsWorktreeDirty(worktree);
    }

    public static string? TryGetBranchDiff(string executionDirectory, GoalId goalId, string? trunkBranch = null)
    {
        var worktreePath = TryResolve(executionDirectory, goalId);
        if (worktreePath is null)
        {
            return null;
        }

        var range = $"{TrunkBranchName.Resolve(trunkBranch)}...HEAD";
        var statResult = GitCli.Run(worktreePath, "diff", "--stat", range);
        var patchResult = GitCli.Run(worktreePath, "diff", range);

        if (statResult.ExitCode != 0 && patchResult.ExitCode != 0)
        {
            return null;
        }

        var stat = statResult.Output.Trim();
        var patch = patchResult.Output.Trim();

        if (string.IsNullOrWhiteSpace(stat) && string.IsNullOrWhiteSpace(patch))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(stat) ? patch : $"{stat}{Environment.NewLine}---{Environment.NewLine}{patch}";
    }

    public static bool IsBranchMergedIntoCurrent(string executionDirectory, GoalId goalId)
    {
        RequireGitWorkTree(executionDirectory);

        var branch = BranchName(goalId);
        return !BranchExists(executionDirectory, branch) ||
            IsBranchAncestorOfHead(executionDirectory, branch, GitCli.DefaultTimeoutMilliseconds);
    }

    public static bool HasBranch(string executionDirectory, GoalId goalId)
    {
        RequireGitWorkTree(executionDirectory);
        return BranchExists(executionDirectory, BranchName(goalId));
    }

    private static bool IsBranchAncestorOfHead(string executionDirectory, string branch, int timeoutMilliseconds) =>
        GitCli.Run(executionDirectory, timeoutMilliseconds, "merge-base", "--is-ancestor", branch, "HEAD").ExitCode == 0;

    public static GoalWorktreeMergeResult? TryFastForwardMerge(
        string executionDirectory,
        GoalId goalId,
        Func<string?>? mutationBlocker = null)
    {
        var branch = BranchName(goalId);
        if (!BranchExists(executionDirectory, branch))
        {
            return null;
        }

        var changedFiles = ResolveChangedFilesAgainstHead(executionDirectory, goalId);
        if (!changedFiles.Succeeded)
        {
            return new GoalWorktreeMergeResult(
                false,
                branch,
                $"Fast-forward blocked: changed-file determination failed: {changedFiles.FailureReason}",
                null);
        }

        var blockReason = mutationBlocker?.Invoke();
        if (!string.IsNullOrWhiteSpace(blockReason))
        {
            return new GoalWorktreeMergeResult(
                false,
                branch,
                $"Fast-forward blocked before merge: {blockReason}",
                null,
                changedFiles.Files);
        }

        var merge = GitCli.Run(executionDirectory, "merge", "--ff-only", branch);
        if (merge.ExitCode == 0)
        {
            return new GoalWorktreeMergeResult(
                true,
                branch,
                $"Fast-forwarded to {branch}.",
                null,
                changedFiles.Files);
        }

        return new GoalWorktreeMergeResult(
            false,
            branch,
            $"Branch {branch} cannot fast-forward; merge it explicitly after review.",
            $"git merge {branch}",
            changedFiles.Files);
    }

    public static GoalWorktreeChangedFilesResult ResolveChangedFilesAgainstHead(
        string executionDirectory,
        GoalId goalId) =>
        ResolveChangedFilesAgainstHead(
            executionDirectory,
            goalId,
            static (workingDirectory, args) => GitCli.Run(workingDirectory, args));

    internal static GoalWorktreeMergeResult TryAdvanceFastForwardRefs(
        string executionDirectory, GoalId goalId, string targetRef, string main, string candidate,
        Func<string?> mutationBlocker, IClock clock, bool fromAcceptance)
    {
        var branch = BranchName(goalId);
        var candidateRef = $"refs/heads/{branch}";
        const string revisionChanged = "the revision pair changed after baseline repair validation or normal acceptance";
        var changedFiles = ResolveChangedFiles(executionDirectory, main, candidate, static (directory, args) => GitCli.Run(directory, args));
        GoalWorktreeMergeResult Blocked(string reason) => new(false, branch,
            $"Fast-forward blocked before merge: {reason}", null, changedFiles.Files);
        GoalWorktreeMergeResult Stale() => Blocked(revisionChanged) with { RevisionPairChanged = true };
        bool Matches(string reference, string revision) =>
            GitRevisionReader.Shared.TryResolve(executionDirectory, reference, out var actual) && actual == revision;

        if (!changedFiles.Succeeded) return Blocked($"changed-file determination failed: {changedFiles.FailureReason}");
        if (mutationBlocker() is { Length: > 0 } blockReason) return Blocked(blockReason);
        if (!IsCheckoutOnRef(executionDirectory, targetRef) || !Matches(targetRef, main) || !Matches(candidateRef, candidate)) return Stale();

        CliFastForwardReceipt? receipt = null;
        var alreadyMerged = CompletedGitCommand(GitCli.Run(executionDirectory, "merge-base", "--is-ancestor", candidate, main));
        if (!alreadyMerged)
        {
            if (!CompletedGitCommand(GitCli.Run(executionDirectory, "merge-base", "--is-ancestor", main, candidate)))
                return new(false, branch, $"Branch {branch} cannot fast-forward; merge it explicitly after review.",
                    $"git merge {branch}", changedFiles.Files);
            if (!TryEnsureNoGitOperation(executionDirectory, static (dir, args) => GitCli.Run(dir, args), out _))
                return Blocked("checkout has an active or unreadable Git operation");
            var checkout = GitCli.Run(executionDirectory, "read-tree", "-n", "-m", "-u", main, candidate);
            if (!CompletedGitCommand(checkout)) return Blocked($"checkout cannot be fast-forwarded: {checkout.Error.Trim()}");
            receipt = new(goalId.Value, targetRef, main, candidate, clock.UtcNow, fromAcceptance);
            var write = GitCli.RunWithStandardInput(executionDirectory, GitCli.DefaultTimeoutMilliseconds,
                System.Text.Json.JsonSerializer.Serialize(receipt), "hash-object", "-w", "--stdin");
            if (!CompletedGitCommand(write)) return Blocked($"cannot write the fast-forward receipt: {write.Error.Trim()}");
            receipt = receipt with { ObjectId = write.Output.Trim() };
        }

        // The goal-bound receipt exists only if the exact ref update committed.
        var targetCommand = alreadyMerged ? $"verify {targetRef} {main}" : $"update {targetRef} {candidate} {main}";
        var commands = targetRef == candidateRef ? $"{targetCommand}\n" : $"verify {candidateRef} {candidate}\n{targetCommand}\n";
        if (receipt is not null) commands += $"create {CliFastForwardRef(goalId)} {receipt.ObjectId}\n";
        var update = GitCli.RunWithStandardInput(executionDirectory, GitCli.DefaultTimeoutMilliseconds,
            commands, "update-ref", "-m", $"merge {branch}: Fast-forward", "--stdin");
        if (!CompletedGitCommand(update))
        {
            if (!Matches(targetRef, main) || !Matches(candidateRef, candidate)) return Stale();
            return Blocked($"ref transaction failed: {update.Error.Trim()}");
        }

        return receipt is null
            ? new(true, branch, $"Fast-forwarded to {branch}.", null, changedFiles.Files)
            : new(false, branch, "Target ref advanced; checkout synchronization pending.", null, changedFiles.Files)
                { FastForwardReceipt = receipt };
    }

    internal static CliFastForwardReceipt? ReadCliFastForward(string directory, GoalId goalId)
    {
        if (!GitRevisionReader.Shared.TryResolve(directory, CliFastForwardRef(goalId), out var objectId)) return null;
        var read = GitCli.Run(directory, "cat-file", "blob", objectId);
        if (!CompletedGitCommand(read) ||
            System.Text.Json.JsonSerializer.Deserialize<CliFastForwardReceipt>(read.Output) is not { } receipt ||
            receipt.GoalId != goalId.Value ||
            receipt.TargetRef?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
            !IsFullRevision(receipt.PriorRevision) || !IsFullRevision(receipt.PromotedRevision) ||
            receipt.PriorRevision == receipt.PromotedRevision || receipt.PublishedAt == default ||
            receipt.PublishedAt.Offset != TimeSpan.Zero)
            throw new InvalidOperationException($"Cannot read the CLI fast-forward receipt for {goalId.Value}.");
        return receipt with { ObjectId = objectId };

        static bool IsFullRevision(string? value) => value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);
    }

    internal static GoalWorktreeMergeResult SynchronizeCliFastForward(
        string directory, GoalId goalId, CliFastForwardReceipt receipt, IReadOnlyList<string>? changedFiles = null)
    {
        var branch = BranchName(goalId);
        GoalWorktreeMergeResult Pending(string reason) => new(false, branch,
            $"The target ref advanced, but its checkout could not be refreshed: {reason}.", null, changedFiles)
            { FastForwardReceipt = receipt };

        if (!IsCheckoutOnRef(directory, receipt.TargetRef) ||
            !GitRevisionReader.Shared.TryResolve(directory, receipt.TargetRef, out var tip))
            return Pending($"attach the root checkout to {receipt.TargetRef}");
        if (!CompletedGitCommand(GitCli.Run(directory, "merge-base", "--is-ancestor", receipt.PromotedRevision, tip)))
            return Pending($"confirm the recorded promotion {receipt.PromotedRevision} is reachable from {receipt.TargetRef}");
        if (!TryEnsureNoGitOperation(directory, static (dir, args) => GitCli.Run(dir, args), out _))
            return Pending("finish the active Git operation in the root checkout");

        var refresh = tip == receipt.PromotedRevision
            ? GitCli.Run(directory, "read-tree", "-m", "-u", receipt.PriorRevision, tip)
            : GitCli.Run(directory, "diff-index", "--cached", "--quiet", tip, "--");
        if (!CompletedGitCommand(refresh))
            return Pending(string.IsNullOrWhiteSpace(refresh.Error)
                ? "synchronize the root index with its current branch"
                : refresh.Error.Trim());
        if (!IsCheckoutOnRef(directory, receipt.TargetRef) ||
            !GitRevisionReader.Shared.TryResolve(directory, receipt.TargetRef, out var currentTip) || currentTip != tip)
            return Pending("the root checkout changed during synchronization");

        if (changedFiles is null)
        {
            var changed = ResolveChangedFiles(directory, receipt.PriorRevision, receipt.PromotedRevision,
                static (dir, args) => GitCli.Run(dir, args));
            if (!changed.Succeeded) return Pending($"cannot recover the change list: {changed.FailureReason}");
            changedFiles = changed.Files;
        }
        return new(true, branch, $"Fast-forwarded to {branch}.", null, changedFiles) { FastForwardReceipt = receipt };
    }

    internal static void AcknowledgeCliFastForward(string directory, GoalId goalId, CliFastForwardReceipt receipt)
    {
        var result = GitCli.Run(directory, "update-ref", "-d", CliFastForwardRef(goalId), receipt.ObjectId);
        if (!CompletedGitCommand(result))
            throw new InvalidOperationException($"Cannot acknowledge the CLI fast-forward for {goalId.Value}: {result.Error.Trim()}");
    }

    private static string CliFastForwardRef(GoalId id) => $"refs/mcg/cli-fast-forward/{id.Value}";

    private static bool IsCheckoutOnRef(string directory, string reference) =>
        GitMetadataLookup.Run(directory, ["symbolic-ref", "--quiet", "HEAD"], GitCli.Run) is
            { Succeeded: true, DrainTimedOut: false } head && head.Output.Trim() == reference;

    private static bool CompletedGitCommand(GitCli.GitResult command) => command is { Succeeded: true, DrainTimedOut: false };

    internal static GoalWorktreeChangedFilesResult ResolveChangedFilesAgainstHead(
        string executionDirectory,
        GoalId goalId,
        Func<string, string[], GitCli.GitResult> gitRunner)
    {
        ArgumentNullException.ThrowIfNull(gitRunner);
        RequireGitWorkTree(executionDirectory);
        var branch = BranchName(goalId);
        if (!BranchExists(executionDirectory, branch))
        {
            return new GoalWorktreeChangedFilesResult(
                false,
                [],
                $"goal branch '{branch}' does not exist");
        }

        return ResolveChangedFiles(executionDirectory, "HEAD", branch, gitRunner);
    }

    private static GoalWorktreeChangedFilesResult ResolveChangedFiles(
        string executionDirectory, string baseline, string candidate, Func<string, string[], GitCli.GitResult> gitRunner)
    {
        var changedFiles = CommitPairReadMemo.Shared.ChangedFiles(executionDirectory, baseline, candidate, gitRunner);
        if (changedFiles.UncacheableCommand is { DrainTimedOut: true })
        {
            return new GoalWorktreeChangedFilesResult(
                false,
                [],
                "git diff output drain timed out");
        }

        if (changedFiles.UncacheableCommand is { Succeeded: false } diff)
        {
            return new GoalWorktreeChangedFilesResult(
                false,
                [],
                string.IsNullOrWhiteSpace(diff.Error)
                    ? $"git diff exited {diff.ExitCode}"
                    : diff.Error.Trim());
        }

        var files = changedFiles.Value
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new GoalWorktreeChangedFilesResult(true, files, null);
    }

    internal static GoalWorktreeRebaseResult? TrySquashMergeCommitsOntoBase(
        string executionDirectory, string worktreePath, string branch, string baseBranch, GoalId goalId, string mainHead)
    {
        if (!(GitRevisionReader.Shared.TryResolve(executionDirectory, $"refs/heads/{branch}", out var oldHead) ||
              TryReadGit(executionDirectory, ["rev-parse", "--verify", $"refs/heads/{branch}"], out oldHead)) ||
            !CommitShaPattern.IsMatch(mainHead) || !CommitShaPattern.IsMatch(oldHead) ||
            !HasMergeCommitsOutsideBase(executionDirectory, mainHead, oldHead) ||
            !TryReadCleanMergeTree(executionDirectory, mainHead, oldHead, out var tree))
        {
            return null;
        }

        // Keep the committed resolution's tree, rather than replaying the commits it resolved.
        var commit = GitCli.Run(worktreePath,
            [.. ConductorGitIdentity.ConductorArguments,
            "commit-tree", tree, "-p", mainHead, "-m", ComposeSquashCommitMessage(executionDirectory, baseBranch, mainHead, oldHead, tree, goalId)]);
        var newHead = commit.Output.Trim();
        if (!commit.Succeeded || commit.DrainTimedOut || !CommitShaPattern.IsMatch(newHead)) return null;

        // The old SHA makes this a compare-and-swap; never overwrite a concurrently moved branch.
        var update = GitCli.Run(worktreePath,
            "update-ref", "-m", $"squashed-merge-commits from {oldHead} tree {tree}", $"refs/heads/{branch}", newHead, oldHead);
        if (!update.Succeeded || update.DrainTimedOut)
        {
            return new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.Failed, branch,
                $"Squash ref update for {branch} from {oldHead} to {newHead} failed: {DescribeGitFailure(update)}",
                [], $"goal-recovery {Prefix(goalId)}");
        }

        var reset = GitCli.Run(worktreePath, "reset", "--hard", newHead);
        if (IsRebaseStatPathFailure(reset)) reset = RunGitDirect(worktreePath, "reset", "--hard", newHead);
        if (!reset.Succeeded || reset.DrainTimedOut)
        {
            var restore = GitCli.Run(worktreePath,
                "update-ref", "-m", "squash-reset-failed", $"refs/heads/{branch}", oldHead, newHead);
            return new GoalWorktreeRebaseResult(GoalWorktreeRebaseStatus.Failed, branch,
                $"Squash materialization for {branch} from {oldHead} to {newHead} failed: " +
                $"{DescribeGitFailure(reset)}; ref restore: {DescribeGitFailure(restore)}. Inspect the worktree before recovery.",
                [], $"goal-recovery {Prefix(goalId)}");
        }

        var materialized = ValidatePostRebaseMaterialization(worktreePath, branch, baseBranch, goalId);
        return materialized.Status == GoalWorktreeRebaseStatus.Rebased
            ? materialized with { Detail = "squashed-merge-commits" }
            : materialized;
    }

    public static GoalWorktreeRebaseResult TryRebaseOntoMain(string executionDirectory, GoalId goalId, AdditiveConflictMergeOptions? additiveMerge = null, string? trunkBranch = null)
    {
        RequireGitWorkTree(executionDirectory);

        var branch = BranchName(goalId);
        var baseBranch = GetCurrentBranchName(executionDirectory) ?? TrunkBranchName.Resolve(trunkBranch);
        if (!BranchExists(executionDirectory, branch))
        {
            return new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.MissingBranch,
                branch,
                $"Goal branch {branch} is missing.",
                [],
                "goal-recovery");
        }

        var worktreePath = TryResolve(executionDirectory, goalId);
        if (worktreePath is null)
        {
            return new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.MissingWorktree,
                branch,
                $"Goal branch {branch} has no registered worktree.",
                [],
                $"workspace create {Prefix(goalId)}");
        }

        if (TryResumeAdditiveMergeWithCurrentTrunk(worktreePath, branch, baseBranch,
                trunkBranch ?? baseBranch, goalId, out var pending) is { } resumed)
        {
            if (resumed.Status != GoalWorktreeRebaseStatus.Rebased)
                return resumed;

            if (pending!.RatchetOnly)
            {
                return new(GoalWorktreeRebaseStatus.Failed, branch,
                    $"Saved ratchet merge for {branch} still requires a build check and evidence rebind before Developer dispatch.",
                    [], null);
            }

            try
            {
                pending.Complete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return AdditiveMergeValidationFailure(branch, goalId, exception.Message);
            }
            return resumed;
        }

        if (GitCli.IsWorktreeDirty(worktreePath))
        {
            return new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.DirtyWorktree,
                branch,
                $"Goal worktree for {branch} has uncommitted changes; commit or discard them before rebase recovery.",
                [],
                $"goal-recovery {Prefix(goalId)}");
        }

        if (GitCli.Run(executionDirectory, "merge-base", "--is-ancestor", "HEAD", branch).ExitCode == 0)
        {
            return new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.AlreadyFastForwardable,
                branch,
                $"Branch {branch} can already fast-forward into main; no rebase needed.",
                [],
                $"acceptance {Prefix(goalId)}");
        }

        var integratedMain = ResolveRequiredRef(executionDirectory, $"{baseBranch}^{{commit}}");
        var squash = TrySquashMergeCommitsOntoBase(executionDirectory, worktreePath, branch, baseBranch, goalId, integratedMain);
        if (squash is not null)
        {
            if (squash.Status == GoalWorktreeRebaseStatus.Rebased)
                SourceSizeRatchetRetightener.RetightenAndCommit(worktreePath, integratedMain, Prefix(goalId));
            return squash;
        }

        // Use the "merge" backend (a real per-commit 3-way merge), NOT "--apply" (the legacy am/patch
        // backend). --apply matches on patch CONTEXT, so it spuriously conflicts when main changed lines
        // NEAR the goal's changes in the same file — even non-overlapping — a base-skew false-conflict
        // that forces an escalation + manual re-dispatch. --merge only conflicts on actually-overlapping
        // hunks. (--no-stat + the RunGitDirect fallback keep the Windows stat-path workaround intact.)
        var rebase = GitCli.Run(worktreePath, "rebase", "--merge", "--no-stat", integratedMain);
        if (IsRebaseStatPathFailure(rebase))
        {
            rebase = RunGitDirect(worktreePath, "rebase", "--merge", "--no-stat", integratedMain);
        }
        if (rebase.ExitCode == 0)
        {
            var materialized = ValidatePostRebaseMaterialization(worktreePath, branch, baseBranch, goalId);
            if (materialized.Status == GoalWorktreeRebaseStatus.Rebased)
                SourceSizeRatchetRetightener.RetightenAndCommit(worktreePath, integratedMain, Prefix(goalId));
            return materialized;
        }

        var conflictFiles = GetConflictFiles(worktreePath);
        _ = GitCli.Run(worktreePath, "rebase", "--abort");
        if (conflictFiles.Length > 0 && additiveMerge is not null &&
            TryMergeAdditiveConflict(worktreePath, branch, baseBranch, goalId, integratedMain, conflictFiles, additiveMerge) is { } merged)
            return merged;
        if (conflictFiles.Length > 0)
        {
            return new GoalWorktreeRebaseResult(
                GoalWorktreeRebaseStatus.Conflict,
                branch,
                $"Rebase of {branch} onto {baseBranch} found conflicts; branch was restored to its pre-rebase state.",
                conflictFiles,
                PreLandingConflictRemedy.Build(Prefix(goalId), conflictFiles));
        }

        // Report the EXIT CODE and both streams, not just whichever one happened to be non-empty. git writes
        // its "Rebasing (n/m)" progress to stderr, so the old form produced messages like
        // "Rebase of goal/X onto main failed: Rebasing (1/6)" - a step, not a fact. That happened nine times
        // on 2026-08-01 and told the operator nothing: no exit code, no error text, and an EMPTY conflict list
        // (so it had not conflicted - it was unable to complete). Diagnosing it took correlating tick logs by
        // hand. Whatever the cause, the record has to carry enough to tell "conflicted" from "could not run".
        // Collapse CR/LF before splicing into a single-line record. git separates "Rebasing (n/m)" from what
        // follows with a BARE CARRIAGE RETURN, so the fatal text landed after a \r and every downstream
        // single-line renderer swallowed it - the operator saw "...failed: Rebasing (1/3)" and not
        // "Committer identity unknown ... fatal: unable to auto-detect email address". The full text was in
        // the record all along; only the rendering lost it, which is the worst way to lose evidence because
        // the record looks complete.
        var stdErr = CollapseControlWhitespace(rebase.Error);
        var stdOut = CollapseControlWhitespace(rebase.Output);
        var streams = string.Join(
            "; ",
            new[]
            {
                string.IsNullOrWhiteSpace(stdErr) ? null : $"stderr={stdErr}",
                string.IsNullOrWhiteSpace(stdOut) ? null : $"stdout={stdOut}",
            }.Where(part => part is not null));
        var detail = string.IsNullOrWhiteSpace(streams)
            ? $"exit={rebase.ExitCode}; no output captured"
            : $"exit={rebase.ExitCode}; {streams}";
        return new GoalWorktreeRebaseResult(
            GoalWorktreeRebaseStatus.Failed,
            branch,
            $"Rebase of {branch} onto {baseBranch} failed with no conflicting paths, so it could not complete rather than conflicting ({detail}); branch was restored to its pre-rebase state.",
            [],
            $"goal-recovery {Prefix(goalId)}");
    }

    private static string CollapseControlWhitespace(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : string.Join(
                " | ",
                value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static bool BranchExists(string executionDirectory, string branch)
    {
        return BranchExists(executionDirectory, branch, GitCli.DefaultTimeoutMilliseconds);
    }

    internal static bool BranchExists(string executionDirectory, string branch, int gitTimeoutMilliseconds)
    {
        if (GitRevisionReader.TryConfirmBranchAbsent(executionDirectory, branch)) return false;
        if (GitRevisionReader.Shared.TryResolve(executionDirectory, $"refs/heads/{branch}", gitTimeoutMilliseconds, out _))
            return true;
        return GitCli.Run(executionDirectory, gitTimeoutMilliseconds, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}").ExitCode == 0;
    }


    internal static string? GetCurrentBranchName(string executionDirectory)
    {
        if (GitRevisionReader.TryReadCurrentBranch(executionDirectory, out var current)) return current;
        var result = GitCli.Run(executionDirectory, "branch", "--show-current");
        var branch = result.Output.Trim();
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(branch) ? branch : null;
    }

    private static string[] GetConflictFiles(string worktreePath)
    {
        var result = GitCli.Run(worktreePath, "diff", "--name-only", "--diff-filter=U");
        if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
        {
            return [];
        }

        return result.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsRegisteredWorktree(string executionDirectory, string path)
    {
        return IsRegisteredWorktree(executionDirectory, path, GitCli.DefaultTimeoutMilliseconds);
    }

    private static bool IsRegisteredWorktree(string executionDirectory, string path, int gitTimeoutMilliseconds)
    {
        return RegisteredWorktreePaths(executionDirectory, gitTimeoutMilliseconds).Contains(NormalizePath(path));
    }


    private static bool IsRebaseStatPathFailure(GitCli.GitResult result)
    {
        if (result.ExitCode == 0)
        {
            return false;
        }

        var message = $"{result.Output}{Environment.NewLine}{result.Error}";
        return message.Contains("failed to stat", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("...", StringComparison.Ordinal);
    }

    internal static GitCli.GitResult RunGitDirect(string workingDirectory, params string[] args)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "git",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory
            };

            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("core.longpaths=true");
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = GitExecutable.Prepare(startInfo)
                ? HandleListProcessLauncher.StartSuppressed(startInfo)
                : HandleListProcessLauncher.Start(startInfo);
            if (process is null)
            {
                return new GitCli.GitResult(1, string.Empty, "failed to start git process");
            }

            var outputDrain = PipeDrain.Start(process.StandardOutput, "worktree-git-stdout-drain");
            var errorDrain = PipeDrain.Start(process.StandardError, "worktree-git-stderr-drain");
            if (!process.WaitForExit(GitCli.DefaultTimeoutMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return new GitCli.GitResult(-1, outputDrain.Text, $"git {string.Join(' ', args)} timed out after {GitCli.DefaultTimeoutMilliseconds}ms");
            }

            var drainDeadline = Environment.TickCount64 + PipeDrain.DefaultTimeoutMilliseconds;
            var outputDrained = outputDrain.Join(drainDeadline);
            var errorDrained = errorDrain.Join(drainDeadline);
            if (!outputDrained || !errorDrained)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                var diagnostic = PipeDrain.DescribeTimeout(
                    "worktree git",
                    PipeDrain.DefaultTimeoutMilliseconds,
                    outputDrain,
                    errorDrain);
                return new GitCli.GitResult(
                    process.ExitCode,
                    outputDrain.Text,
                    PipeDrain.AppendDiagnostic(errorDrain.Text, diagnostic),
                    DrainTimedOut: true);
            }

            return new GitCli.GitResult(process.ExitCode, outputDrain.Text, errorDrain.Text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return new GitCli.GitResult(1, string.Empty, ex.Message);
        }
    }

    private static HashSet<string> RegisteredWorktreePaths(string executionDirectory)
    {
        return RegisteredWorktreePaths(executionDirectory, GitCli.DefaultTimeoutMilliseconds);
    }

    private static HashSet<string> RegisteredWorktreePaths(string executionDirectory, int gitTimeoutMilliseconds)
    {
        var result = GitCli.Run(executionDirectory, gitTimeoutMilliseconds, "worktree", "list", "--porcelain");
        if (result.ExitCode != 0)
        {
            return [];
        }

        return result.Output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => NormalizePath(line["worktree ".Length..]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when <paramref name="executionDirectory"/> is inside a git work tree.
    /// Lets callers decide whether deterministic worktree chorekeeping is possible before
    /// attempting it (e.g. dispatch auto-create falls back to the execution directory otherwise).
    /// </summary>
    public static bool IsGitWorkTree(string executionDirectory)
    {
        return IsGitWorkTree(executionDirectory, GitCli.DefaultTimeoutMilliseconds);
    }

    private static bool IsGitWorkTree(string executionDirectory, int gitTimeoutMilliseconds)
    {
        var result = GitPathQuery.Run(executionDirectory,
            () => GitCli.Run(executionDirectory, gitTimeoutMilliseconds, "rev-parse", "--is-inside-work-tree"),
            "--is-inside-work-tree");
        return result.ExitCode == 0 && result.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    internal static void RequireGitWorkTree(string executionDirectory)
    {
        RequireGitWorkTree(executionDirectory, GitCli.DefaultTimeoutMilliseconds);
    }

    internal static void RequireGitWorkTree(string executionDirectory, int gitTimeoutMilliseconds)
    {
        if (GitRevisionReader.TryConfirmWorkTree(executionDirectory)) return;
        // Carry the probe evidence into the diagnostic. A bare "not a work tree" message cannot
        // distinguish a genuinely non-git directory from a probe that exited 0 with empty output,
        // timed out, or never started - and those have different causes and different fixes.
        var result = GitPathQuery.Run(executionDirectory,
            () => GitCli.Run(executionDirectory, gitTimeoutMilliseconds, "rev-parse", "--is-inside-work-tree"),
            "--is-inside-work-tree");
        if (result.ExitCode == 0 && result.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var stdout = result.Output ?? string.Empty;
        var shownStdout = stdout.Trim();
        if (shownStdout.Length > 60)
        {
            shownStdout = shownStdout[..60];
        }

        var stderr = (result.Error ?? string.Empty).Trim();
        if (stderr.Length > 200)
        {
            stderr = stderr[..200];
        }

        throw new InvalidOperationException(
            $"Goal workspaces require '{executionDirectory}' to be inside a git work tree. " +
            $"probe='git rev-parse --is-inside-work-tree'; exit={result.ExitCode}; " +
            $"processStarted={result.ProcessStarted}; drainTimedOut={result.DrainTimedOut}; " +
            $"stdoutBytes={stdout.Length}; stdout='{shownStdout}'; stderr='{stderr}'; " +
            $"directoryExists={Directory.Exists(executionDirectory)}");
    }

}
