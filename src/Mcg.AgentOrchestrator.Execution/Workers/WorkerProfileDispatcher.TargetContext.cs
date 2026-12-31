using Mcg.AgentOrchestrator.Core;

namespace Mcg.AgentOrchestrator.Infrastructure;

public static partial class WorkerProfileDispatcher
{
    private static void AddGitMetadataAccessFinding(
        List<string> findings,
        TaskSpec task,
        GoalWorktreeGitMetadataAccess? access)
    {
        if (task.RequiredRole is not (AgentRole.Developer or AgentRole.Tester))
        {
            findings.Add("git metadata: write check not required for read-only role");
            return;
        }

        if (access is null)
        {
            findings.Add("git metadata: unavailable before dispatch; goal workspace is not a linked worktree");
            return;
        }

        var status = access.Error is null ? "ok" : "warn";
        findings.Add(
            $"{status}: git metadata index_lock={access.IndexLockPath}; " +
            $"current_identity={access.CurrentIdentity}; " +
            $"current_process_can_write={access.CurrentProcessCanWriteIndexLock}; " +
            $"worker_git_write={access.WorkerWriteDisposition}; " +
            $"commit_contract={access.CommitContract}");
        if (access.Error is not null)
        {
            findings.Add($"git metadata warning: {access.Error}");
        }
    }

    internal static TargetContext? ReadTargetContext(
        WorkerTargetRepositoryFacts? facts, string workingDirectory, string? pinnedHead)
    {
        if (facts is null)
        {
            return TryReadCurrentTargetContext(workingDirectory, pinnedHead: pinnedHead);
        }

        if (!Directory.Exists(workingDirectory) || (!facts.TargetAvailable && pinnedHead is null))
        {
            return null;
        }

        var branch = facts.TargetAvailable ? facts.BranchName : null;
        var head = pinnedHead ?? facts.HeadCommit;
        return string.IsNullOrWhiteSpace(branch) && string.IsNullOrWhiteSpace(head)
            ? null
            : new TargetContext(
                string.IsNullOrWhiteSpace(branch) ? null : branch,
                string.IsNullOrWhiteSpace(head) ? null : head);
    }

    internal static string? ReadMainIdentity(
        WorkerTargetRepositoryFacts? facts, string workingDirectory, string integrationBranch) =>
        facts is null ? ReadCurrentMainIdentityForRetry(workingDirectory, integrationBranch) : facts.MainIdentity;

    internal static TargetContext? TryReadCurrentTargetContext(string workingDirectory,
        Func<string, string, string?>? resolveRevision = null, string? pinnedHead = null)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory))
        {
            return null;
        }

        var branch = GitRevisionReader.TryReadCurrentBranch(workingDirectory, out var currentBranch) &&
            (currentBranch is null || currentBranch.All(char.IsAscii))
            ? new GitCli.GitResult(0, currentBranch ?? "", "")
            : GitCli.Run(workingDirectory, "branch", "--show-current");
        var resolved = pinnedHead ?? (resolveRevision is not null ? resolveRevision(workingDirectory, "HEAD") :
            GitRevisionReader.Shared.TryResolve(workingDirectory, "HEAD", out var id) ? id : null);
        var head = resolved is not null ? new GitCli.GitResult(0, resolved + "\n", "") :
            GitCli.Run(workingDirectory, "rev-parse", "HEAD");
        if ((pinnedHead is null && branch.ExitCode != 0) || head.ExitCode != 0)
        {
            return null;
        }

        var branchName = branch.Output.Trim();
        var headCommit = head.Output.Trim();
        if (string.IsNullOrWhiteSpace(branchName) && string.IsNullOrWhiteSpace(headCommit))
        {
            return null;
        }

        return new TargetContext(
            string.IsNullOrWhiteSpace(branchName) ? null : branchName,
            string.IsNullOrWhiteSpace(headCommit) ? null : headCommit);
    }

    internal sealed record TargetContext(string? BranchName, string? HeadCommit);
}
