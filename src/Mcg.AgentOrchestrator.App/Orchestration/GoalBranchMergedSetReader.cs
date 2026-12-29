using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GoalBranchMergedSetReader
{
    internal static bool TryRead(GoalBranchObjectReader reader, string headCommit,
        IReadOnlyDictionary<string, string> goalTips, out IReadOnlySet<string> merged, string? commonDirectory = null)
    {
        merged = new HashSet<string>(StringComparer.Ordinal);
        if (!IsSha1(headCommit) || goalTips.Values.Any(id => !IsSha1(id))) return false;

        try
        {
            // Opening HEAD through the reader checks shallow history and ancestry overrides.
            var head = headCommit.ToLowerInvariant();
            var headParents = reader.ReadCommitParents(head);
            if (reader.HasShallowHistory) return false;
            var graph = commonDirectory is null ? null : GoalCommitGraphReader.TryLoad(commonDirectory);
            var reachable = new HashSet<string>(StringComparer.Ordinal) { head };
            var pending = new Stack<string>();
            foreach (var parent in headParents) pending.Push(parent);
            while (pending.TryPop(out var commit))
            {
                if (!reachable.Add(commit)) continue;
                var parents = graph?.GetValueOrDefault(commit) ?? reader.ReadCommitParents(commit);
                foreach (var parent in parents) pending.Push(parent);
            }

            var branches = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (branch, tip) in goalTips)
            {
                var id = tip.ToLowerInvariant();
                if (reachable.Contains(id)) branches.Add(branch);
                else reader.ReadCommitParents(id);
            }
            merged = branches;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or
                                   UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSha1(string id) => id.Length == 40 && id.All(Uri.IsHexDigit);
}
