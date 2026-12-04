using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class CandidateMergeBaseResolver
{
    internal static bool TryResolve(string worktreePath, string integrationBranch, out string mergeBase)
    {
        if (TryResolveInProcess(worktreePath, integrationBranch) is { } resolved)
        {
            mergeBase = resolved;
            return true;
        }

        GitLaunchWindowCensus.NotifyTreeContentFallback();
        return GoalWorktrees.TryResolveCandidateMergeBase(worktreePath, integrationBranch, out mergeBase);
    }

    private static string? TryResolveInProcess(string worktreePath, string integrationBranch)
    {
        try
        {
            if (!GitRefFileResolver.TryResolve(worktreePath, $"refs/heads/{integrationBranch}", out var main) ||
                !GitRefFileResolver.TryResolve(worktreePath, "HEAD", out var head) ||
                !GitRevisionReader.TryLocateRefStore(worktreePath, Environment.GetEnvironmentVariable, out _, out var commonDirectory))
                return null;

            var objects = new MergeTrainGitObjectReader(commonDirectory);
            using var reader = new GoalBranchObjectReader(worktreePath, objects.Read);
            return reader.FindUniqueMergeBase(main, head);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
