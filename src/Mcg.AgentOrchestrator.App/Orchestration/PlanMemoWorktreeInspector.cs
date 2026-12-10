using System.Diagnostics.CodeAnalysis;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class PlanMemoWorktreeInspector
{
    internal sealed record Inspection(bool IsDirty, IReadOnlyList<string> IgnoredFiles, string Head);

    internal static bool TryInspect(string worktree, HashSet<string> changedPaths, Func<string, string?> environment,
        [NotNullWhen(true)] out Inspection? inspection, [NotNullWhen(false)] out string? declineReason,
        out WorktreeScanDeadlineFailure? deadline)
    {
        inspection = null;
        declineReason = null;
        deadline = null;
        if (changedPaths.Any(path => Path.IsPathRooted(path) || !WorktreeDirtyTreeHasher.ValidPath(path)))
        {
            declineReason = "changed-path-invalid";
            return false;
        }

        var resolveHeadTree = Volatile.Read(ref WorktreeCleanTreeFastPath.HeadTreeResolver);
        if (resolveHeadTree is null)
        {
            declineReason = "head-tree-resolver-missing";
            return false;
        }

        // Decline when the scanner cannot prove the HEAD listing from the index alone.
        if (!WorktreeChangeSetScanner.TryScan(worktree, environment, resolveHeadTree,
            static _ => null, out var scan, out deadline, path => IsIgnoredPlanningPath(path, changedPaths),
            site: nameof(PlanMemoWorktreeInspector)))
        {
            declineReason = "scanner:" + (WorktreeChangeSetScanner.LastDeclineReason ?? "unknown");
            return false;
        }

        // Git's porcelain v1 path quoting and rename syntax affect the legacy artifact filter.
        // Give Git the decision when a touched path needs that interpretation.
        if (scan.Touched.Keys.Any(path => path.Any(character => character is ' ' or '"' || !char.IsAscii(character))))
        {
            declineReason = "touched-path-character";
            return false;
        }

        // Use GitRevisionReader's file resolver directly so an inconclusive HEAD read
        // reaches the memo's original git fallback.
        if (!GitRefFileResolver.TryResolve(worktree, "HEAD", out var head, environment))
        {
            declineReason = "head-ref-unresolved";
            return false;
        }

        var dirty = scan.Touched.Keys.Any(path => !GitCli.IsOrchestratorInternalArtifactPath(path));
        inspection = new(dirty, scan.IgnoredFiles, head);
        return true;
    }

    private static bool IsIgnoredPlanningPath(string path, HashSet<string> changedPaths)
    {
        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || changedPaths.Contains(path))
            return true;

        // A literal Git pathspec also matches descendants when the path names a directory.
        var lookup = changedPaths.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var end = path.LastIndexOf('/'); end >= 0; end = path.AsSpan(0, end).LastIndexOf('/'))
            if (lookup.Contains(path.AsSpan(0, end))) return true;

        return false;
    }
}
