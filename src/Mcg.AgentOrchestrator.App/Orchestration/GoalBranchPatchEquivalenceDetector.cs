using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class GoalBranchPatchEquivalenceDetector
{
    internal static bool TryClassify(
        GoalBranchObjectReader? reader, string mainSha, string? tipSha, out GoalBranchContentState state)
    {
        state = GoalBranchContentState.Inconclusive;
        if (reader is null || !IsSha1(mainSha) || !IsSha1(tipSha)) return false;

        try
        {
            var main = mainSha.ToLowerInvariant();
            var tip = tipSha!.ToLowerInvariant();
            var mergeBase = reader.FindUniqueMergeBase(main, tip);
            if (mergeBase is null || reader.HasShallowHistory) return false;

            var branchPatches = ReadPatches(reader, tip, mergeBase);
            if (branchPatches.Count == 0)
            {
                state = GoalBranchContentState.NoCommitsAhead;
                return true;
            }

            var mainPatches = ReadPatches(reader, main, mergeBase);
            var hasAbsentPatch = false;
            foreach (var branchPatch in branchPatches)
            {
                if (mainPatches.Any(patch => patch.Entries.SetEquals(branchPatch.Entries))) continue;
                if (mainPatches.Any(patch => patch.Paths.SetEquals(branchPatch.Paths) ||
                                             (patch.HasWhitespacePath || branchPatch.HasWhitespacePath)))
                    return false;
                hasAbsentPatch = true;
            }

            state = hasAbsentPatch ? GoalBranchContentState.AbsentFromMain : GoalBranchContentState.EquivalentToMain;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static List<Patch> ReadPatches(GoalBranchObjectReader reader, string tip, string mergeBase)
    {
        var patches = new List<Patch>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(string Id, bool DescendsFromBase)>();
        pending.Push((tip, true));
        while (pending.TryPop(out var node))
        {
            var (commit, descendsFromBase) = node;
            if (commit == mergeBase || !visited.Add(commit)) continue;
            if (!descendsFromBase)
            {
                // A merge parent can reach an ancestor of the base without passing through it.
                var common = reader.FindUniqueMergeBase(commit, mergeBase);
                if (common == commit) continue;
                descendsFromBase = common == mergeBase;
            }

            var parents = reader.ReadCommitParents(commit);
            if (parents.Count == 0)
                throw new NotSupportedException("Patch comparison requires a parent tree.");
            if (parents.Count == 1)
                patches.Add(ReadPatch(reader, parents[0], commit));
            foreach (var parent in parents)
                pending.Push((parent, descendsFromBase && parents.Count == 1));
        }
        return patches;
    }

    private static Patch ReadPatch(GoalBranchObjectReader reader, string parent, string commit)
    {
        var entries = GoalBranchTreeContentDetector.DiffTrees(reader,
            reader.ReadCommitTree(parent), reader.ReadCommitTree(commit));
        var paths = entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);
        if (entries.Any(entry => !entry.IsBlobComparison ||
                                 (entry.OldMode != "000000" && entry.NewMode != "000000" &&
                                  entry.OldMode != entry.NewMode)) ||
            paths.Any(path => HasChangedAncestor(path, paths)))
            throw new NotSupportedException("Patch comparison requires supported blob changes.");

        // Git can ignore whitespace in path names when comparing patches.
        var hasWhitespacePath = paths.Any(path => path.Any(char.IsWhiteSpace));
        return new(entries.ToHashSet(), paths, hasWhitespacePath);
    }

    private static bool HasChangedAncestor(string path, HashSet<string> paths)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            if (paths.Contains(path[..slash])) return true;
        return false;
    }

    private static bool IsSha1(string? value) => value is { Length: 40 } && value.All(Uri.IsHexDigit);

    private sealed record Patch(
        HashSet<GoalBranchTreeContentDetector.Entry> Entries, HashSet<string> Paths, bool HasWhitespacePath);
}
