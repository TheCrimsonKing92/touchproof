using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloRepairOperatorResolutionCarryForward
{
    internal enum Decision { NotApplicable, Decline, Recheck, Carry }

    internal static bool IsMainMove(SoloRepairFinding finding, string? candidate, string? main) =>
        FindMove(finding, candidate, main) == Decision.Recheck;

    internal static Decision Decide(SoloRepairFinding finding, string candidate, string main,
        IReadOnlyDictionary<string, IReadOnlyList<string>> testSources, IReadOnlyList<string>? changedPaths)
    {
        var move = FindMove(finding, candidate, main);
        return move == Decision.Recheck ? DecideMainMove(finding, testSources, changedPaths) : move;
    }

    // Both callers establish candidate eligibility before consulting the main diff.
    internal static Decision DecideMainMove(SoloRepairFinding finding,
        IReadOnlyDictionary<string, IReadOnlyList<string>> testSources, IReadOnlyList<string>? changedPaths)
    {
        if (changedPaths is null) return Decision.Recheck;

        var selector = AcceptanceTrxTestIdentityResolver.NormalizeSelector(finding.Identity);
        var separator = selector.LastIndexOf('.');
        if (separator <= 0 || !testSources.TryGetValue(selector[..separator], out var files) ||
            files.Count == 0 || files.Any(string.IsNullOrWhiteSpace))
            return Decision.Recheck;

        var changed = changedPaths.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return files.Any(path => changed.Contains(NormalizePath(path))) ? Decision.Recheck : Decision.Carry;
    }

    private static Decision FindMove(SoloRepairFinding finding, string? candidate, string? main)
    {
        if (finding is not { OperatorAttributionPair: { } source, Reason: null } || candidate is null || main is null)
            return Decision.NotApplicable;
        if (source.Candidate != candidate) return Decision.Decline;
        return source.Main == main ? Decision.NotApplicable : Decision.Recheck;
    }

    internal static bool IsIntegrationOnly(string directory, string source, string candidate, string main)
    {
        if (source == candidate) return true;
        if (!GitRevisionReader.IsBranchObjectId(source) || !GitRevisionReader.IsBranchObjectId(candidate) ||
            !GitRevisionReader.IsBranchObjectId(main)) return false;

        try
        {
            var head = candidate;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (!head.Equals(source, StringComparison.OrdinalIgnoreCase))
            {
                if (!visited.Add(head)) return false;
                var listed = GitCli.Run(directory, "rev-list", "--parents", "-n", "1", head);
                if (!listed.Succeeded || listed.DrainTimedOut) return false;
                var parents = listed.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parents.Length != 3 || !parents[0].Equals(head, StringComparison.OrdinalIgnoreCase) ||
                    parents.Any(parent => !GitRevisionReader.IsBranchObjectId(parent))) return false;

                var ancestor = GitCli.Run(directory, "merge-base", "--is-ancestor", parents[2], main);
                if (!ancestor.Succeeded || ancestor.DrainTimedOut ||
                    !GitRevisionReader.Shared.TryResolve(directory, $"{head}^{{tree}}", out var recordedTree))
                    return false;

                var merge = GitCli.Run(directory, "merge-tree", "--write-tree", parents[1], parents[2]);
                var tree = merge.Output.Split(['\r', '\n'], 2)[0];
                if (!merge.Succeeded || merge.DrainTimedOut || merge.Output.Contains('\uFFFD') ||
                    !GitRevisionReader.IsBranchObjectId(tree) ||
                    !recordedTree.Equals(tree, StringComparison.OrdinalIgnoreCase)) return false;

                head = parents[1];
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/');
}
