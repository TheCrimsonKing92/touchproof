using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeBaseChangedPathsReader
{
    private const string AbsentMode = "000000";

    internal static string[]? TryRead(string worktreePath, string integrationBranch) =>
        TryRead(worktreePath, integrationBranch, out _);

    internal static string[]? TryRead(string worktreePath, string integrationBranch,
        out RecoveryFailureSourceVerdictMemo.RevisionPair? revisions)
    {
        revisions = null;
        try
        {
            // BuildDiffSpec can choose another base when there is no branch by this name.
            // Require branch shorthand so the general resolver cannot accept a revision expression or object ID.
            if (!IsBranchShorthand(integrationBranch) ||
                !GitRefFileResolver.TryResolve(worktreePath, integrationBranch, out var integration) ||
                !GitRefFileResolver.TryResolve(worktreePath, "HEAD", out var head) ||
                !GitRevisionReader.TryLocateRefStore(worktreePath, Environment.GetEnvironmentVariable, out _, out var commonDirectory))
                return null;

            var objects = new MergeTrainGitObjectReader(commonDirectory);
            using var reader = new GoalBranchObjectReader(worktreePath, objects.Read);
            // Git's three-dot diff chooses a base when there are several. Defer that choice to git.
            if (reader.FindUniqueMergeBase(integration, head) is not { } mergeBase)
                return null;

            var entries = GoalBranchTreeContentDetector.DiffTrees(reader,
                reader.ReadCommitTree(mergeBase), reader.ReadCommitTree(head));
            var hasAddition = false;
            var hasRemoval = false;
            foreach (var entry in entries)
            {
                // Git can suppress gitlinks through diff.ignoreSubmodules or submodule.<name>.ignore.
                // Leave other special modes, such as symlinks, to git's type-change handling as well.
                if (!IsRegularOrAbsent(entry.OldMode) || !IsRegularOrAbsent(entry.NewMode) || !IsPlainPath(entry.Path))
                    return null;

                hasAddition |= entry.OldMode == AbsentMode;
                hasRemoval |= entry.NewMode == AbsentMode;
            }

            // Default rename detection can pair an addition and a removal and emit only the destination.
            if (hasAddition && hasRemoval)
                return null;

            // Accepted paths are ASCII, so ordinal string order matches git's byte order.
            var paths = entries.Select(entry => entry.Path).Order(StringComparer.Ordinal).ToArray();
            revisions = new(head, integration);
            return paths;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsBranchShorthand(string name) =>
        name != "HEAD" && !name.StartsWith('-') && !name.StartsWith("refs/heads/", StringComparison.Ordinal) &&
        !GitRevisionReader.IsBranchObjectId(name) && GitRevisionReader.IsBranchRefName(name);

    private static bool IsRegularOrAbsent(string mode) => mode is "100644" or "100755" or AbsentMode;

    // core.quotePath controls Git's C-style quoting. The fallback parser also trims outer spaces.
    private static bool IsPlainPath(string path) =>
        !path.StartsWith(' ') && !path.EndsWith(' ') &&
        !path.Any(character => character is < ' ' or > '~' or '"' or '\\');
}
