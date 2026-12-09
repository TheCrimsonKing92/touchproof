using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloCheckoutContextObjectReader
{
    internal static (string Tree, string Baseline)? TryRead(string checkoutPath, string? branchRevision, string? mainRevision)
    {
        if (!GoalWorktrees.IsFullObjectId(branchRevision) || !GoalWorktrees.IsFullObjectId(mainRevision))
            return null;

        try
        {
            if (!GitRevisionReader.TryLocateRefStore(checkoutPath, Environment.GetEnvironmentVariable, out _, out var commonDirectory))
                return null;

            var objects = new MergeTrainGitObjectReader(commonDirectory);
            using var reader = new GoalBranchObjectReader(checkoutPath, objects.Read);
            var tree = reader.ReadCommitTree(branchRevision!);
            var baseline = reader.FindUniqueMergeBase(branchRevision!, mainRevision!);
            return baseline is null ? null : (tree, baseline);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
