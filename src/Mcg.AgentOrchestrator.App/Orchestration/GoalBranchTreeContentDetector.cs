using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

// Proves equality only over the branch's changed paths, using immutable revisions.
internal static class GoalBranchTreeContentDetector
{
    internal static GoalBranchContentState Classify(
        string executionDirectory, string mainSha, string branch, string? branchTipSha,
        Func<string, IReadOnlyList<string>, GitCli.GitResult> gitRunner)
    {
        if (string.IsNullOrEmpty(branch) || !IsObjectId(mainSha) || !IsObjectId(branchTipSha))
            return GoalBranchContentState.Inconclusive;

        var mergeBase = gitRunner(executionDirectory, ["merge-base", "--all", mainSha, branchTipSha!]);
        if (!Succeeded(mergeBase)) return GoalBranchContentState.Inconclusive;
        var bases = mergeBase.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (bases.Length != 1 || !IsObjectId(bases[0])) return GoalBranchContentState.Inconclusive;

        return ClassifyDiffs(ReadDiff(bases[0], branchTipSha!), () => ReadDiff(mainSha, branchTipSha!));

        List<Entry>? ReadDiff(string from, string to)
        {
            var result = gitRunner(executionDirectory,
                ["diff-tree", "-r", "-z", "--no-renames", "--no-abbrev", "--ignore-submodules=none", "--no-relative", from, to]);
            return Succeeded(result) ? ParseDiff(result.Output) : null;
        }
    }

    internal static GoalBranchContentState Classify(
        string executionDirectory, string mainSha, string branch, string? branchTipSha,
        Func<string, IReadOnlyList<string>, GitCli.GitResult> gitRunner,
        GoalBranchObjectReader? reader, out bool usedFallback)
    {
        usedFallback = false;
        if (string.IsNullOrEmpty(branch) || !IsObjectId(mainSha) || !IsObjectId(branchTipSha))
            return GoalBranchContentState.Inconclusive;

        if (reader is not null && mainSha.Length == 40 && branchTipSha!.Length == 40)
        {
            try
            {
                var main = mainSha.ToLowerInvariant();
                var tip = branchTipSha.ToLowerInvariant();
                var mergeBase = reader.FindUniqueMergeBase(main, tip);
                if (mergeBase is null) return GoalBranchContentState.Inconclusive;

                var tipTree = reader.ReadCommitTree(tip);
                var baseTree = reader.ReadCommitTree(mergeBase);
                return ClassifyDiffs(DiffTrees(reader, baseTree, tipTree),
                    () => DiffTrees(reader, reader.ReadCommitTree(main), tipTree));
            }
            catch (InvalidDataException) { return GoalBranchContentState.Inconclusive; }
            catch (Exception ex) when (ex is IOException or NotSupportedException)
            {
                // The Git path owns the answer when the reader cannot retrieve the objects.
            }
        }

        usedFallback = true;
        return Classify(executionDirectory, mainSha, branch, branchTipSha, gitRunner);
    }

    private static GoalBranchContentState ClassifyDiffs(List<Entry>? changed, Func<List<Entry>?> readDifferences)
    {
        if (changed is null || changed.Count == 0 || changed.Any(entry => !entry.IsBlobComparison))
            return GoalBranchContentState.Inconclusive;
        var paths = changed.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);

        var differences = readDifferences();
        if (differences is null) return GoalBranchContentState.Inconclusive;
        var relevant = differences.Where(entry => paths.Contains(entry.Path)).ToArray();
        if (relevant.Any(entry => !entry.IsBlobComparison)) return GoalBranchContentState.Inconclusive;

        // Equal blob ids prove byte equality, including symlinks. Paths absent from
        // the diff are equal at both tips (also when absent at both); modes are ignored.
        return relevant.Any(entry => entry.OldMode == "000000" || entry.NewMode == "000000" ||
                                     entry.OldId != entry.NewId)
            ? GoalBranchContentState.AbsentFromMain
            : GoalBranchContentState.EquivalentToMain;
    }

    internal static List<Entry> DiffTrees(GoalBranchObjectReader reader, string from, string to)
    {
        var entries = new List<Entry>();
        var pending = new Stack<(string Path, GoalBranchObjectReader.TreeEntry? Old, GoalBranchObjectReader.TreeEntry? New)>();
        pending.Push(("", new("040000", from), new("040000", to)));
        while (pending.TryPop(out var pair))
        {
            var (path, oldEntry, newEntry) = pair;
            if (oldEntry == newEntry) continue;
            var oldTree = oldEntry?.IsTree == true ? reader.ReadTree(oldEntry.Id) : null;
            var newTree = newEntry?.IsTree == true ? reader.ReadTree(newEntry.Id) : null;
            if (oldTree is not null || newTree is not null)
            {
                var prefix = path.Length == 0 ? "" : path + "/";
                if (oldTree is not null)
                {
                    foreach (var (name, entry) in oldTree)
                        pending.Push((prefix + name, entry, newTree?.GetValueOrDefault(name)));
                    oldEntry = null;
                }
                if (newTree is not null)
                {
                    foreach (var (name, entry) in newTree)
                        if (oldTree?.ContainsKey(name) != true) pending.Push((prefix + name, null, entry));
                    newEntry = null;
                }
                if (oldEntry is null && newEntry is null) continue;
            }
            var decodedPath = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(path));
            if (decodedPath.Contains('\ufffd')) throw new InvalidDataException("Invalid Git diff path.");
            const string absentId = "0000000000000000000000000000000000000000";
            entries.Add(new Entry(decodedPath, oldEntry?.Mode ?? "000000", newEntry?.Mode ?? "000000",
                oldEntry?.Id ?? absentId, newEntry?.Id ?? absentId));
        }
        return entries;
    }

    private static bool Succeeded(GitCli.GitResult result) =>
        result.ExitCode == 0 && result.ProcessStarted && !result.DrainTimedOut;

    private static bool IsObjectId(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    private static List<Entry>? ParseDiff(string output)
    {
        if (output.Length == 0) return [];
        var fields = output.Split('\0');
        if (fields[^1].Length != 0 || fields.Length % 2 != 1) return null;
        var entries = new List<Entry>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Length - 1; i += 2)
        {
            var header = fields[i].Split(' ');
            var path = fields[i + 1];
            if (header.Length != 5 || !header[0].StartsWith(':') || path.Length == 0 ||
                path.Contains('\ufffd') || !paths.Add(path)) return null;
            var oldMode = header[0][1..];
            var newMode = header[1];
            if (!ValidMode(oldMode) || !ValidMode(newMode) ||
                !IsObjectId(header[2]) || !IsObjectId(header[3]) || header[2].Length != header[3].Length ||
                (oldMode == "000000") != header[2].All(c => c == '0') ||
                (newMode == "000000") != header[3].All(c => c == '0')) return null;
            var validStatus = header[4] switch
            {
                "A" => oldMode == "000000" && newMode != "000000",
                "D" => oldMode != "000000" && newMode == "000000",
                "M" or "T" => oldMode != "000000" && newMode != "000000",
                _ => false
            };
            if (!validStatus) return null;
            entries.Add(new Entry(path, oldMode, newMode, header[2], header[3]));
        }
        return entries;
    }

    private static bool ValidMode(string mode) => mode is "000000" or "100644" or "100755" or "120000" or "160000";

    internal sealed record Entry(string Path, string OldMode, string NewMode, string OldId, string NewId)
    {
        internal bool IsBlobComparison => OldMode != "160000" && NewMode != "160000";
    }
}
