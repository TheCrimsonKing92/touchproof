using System.Security.Cryptography;
using System.Text;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainOwnChangePatchId
{
    internal static string? Compute(IReadOnlyList<GoalBranchTreeContentDetector.Entry> changes,
        MergeTrainGitObjectReader objects,
        Func<IReadOnlyList<GoalBranchTreeContentDetector.Entry>?> readPreIntegrationChanges)
    {
        if (changes.Count == 0) return null;
        var renames = FindExactRenames(changes);
        if (renames.Count > 1 && readPreIntegrationChanges() is { } priorChanges)
            PreservePriorRenamePairing(renames, FindExactRenames(priorChanges));
        var destinations = renames.Values.ToHashSet();
        Span<byte> sum = stackalloc byte[SHA1.HashSizeInBytes];
        sum.Clear();
        foreach (var change in changes)
        {
            if (destinations.Contains(change)) continue;

            var patch = new StringBuilder();
            if (renames.TryGetValue(change, out var destination))
            {
                var from = EncodePath(change.Path);
                var to = EncodePath(destination.Path);
                AppendNormalized(patch, $"diff --git a/{from} b/{to}");
                AppendNormalized(patch, $"similarity index 100%\nrename from {from}\nrename to {to}");
            }
            else if (!AppendFilePatch(patch, change, objects))
            {
                return null;
            }

            // Sum the file hashes in little-endian order, as in stable patch IDs.
            var hash = SHA1.HashData(Encoding.Latin1.GetBytes(patch.ToString()));
            var carry = 0;
            for (var i = 0; i < sum.Length; i++)
            {
                carry += sum[i] + hash[i];
                sum[i] = unchecked((byte)carry);
                carry >>= 8;
            }
        }
        return Convert.ToHexStringLower(sum);
    }

    private static Dictionary<GoalBranchTreeContentDetector.Entry, GoalBranchTreeContentDetector.Entry> FindExactRenames(
        IReadOnlyList<GoalBranchTreeContentDetector.Entry> changes)
    {
        // Match moves by object and mode so that edits inherited from main can
        // change the object on both sides without becoming part of the patch.
        var additions = changes.Where(entry => entry.OldMode == "000000")
            .ToLookup(entry => (entry.NewMode, entry.NewId));
        var deletions = changes.Where(entry => entry.NewMode == "000000")
            .GroupBy(entry => (entry.OldMode, entry.OldId));
        var renames = new Dictionary<GoalBranchTreeContentDetector.Entry, GoalBranchTreeContentDetector.Entry>();
        foreach (var sources in deletions)
        {
            if (!additions.Contains(sources.Key)) continue;
            var targets = additions[sources.Key].Select(entry => (Entry: entry, Path: EncodePath(entry.Path)))
                .OrderBy(target => target.Path, StringComparer.Ordinal);
            var sourcesByPath = sources.ToDictionary(entry => EncodePath(entry.Path), StringComparer.Ordinal);
            var available = new SortedSet<string>(sourcesByPath.Keys, StringComparer.Ordinal);
            var availableByName = available.GroupBy(GitPathFileName, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => new Queue<string>(group), StringComparer.Ordinal);
            var unmatched = new List<GoalBranchTreeContentDetector.Entry>();
            foreach (var target in targets)
            {
                // Reserve basename matches before an earlier target can take their sources.
                if (!availableByName.TryGetValue(GitPathFileName(target.Path), out var byName) ||
                    !byName.TryDequeue(out var source))
                {
                    unmatched.Add(target.Entry);
                    continue;
                }
                available.Remove(source);
                renames.Add(sourcesByPath[source], target.Entry);
            }
            foreach (var (source, target) in available.Zip(unmatched))
                renames.Add(sourcesByPath[source], target);
        }

        return renames;
    }

    private static void PreservePriorRenamePairing(
        Dictionary<GoalBranchTreeContentDetector.Entry, GoalBranchTreeContentDetector.Entry> renames,
        Dictionary<GoalBranchTreeContentDetector.Entry, GoalBranchTreeContentDetector.Entry> priorRenames)
    {
        var currentByDestination = renames.ToDictionary(pair => pair.Value.Path, StringComparer.Ordinal);
        var priorBySource = priorRenames.ToDictionary(pair => pair.Key.Path, pair => pair.Value.Path, StringComparer.Ordinal);
        var visited = new HashSet<GoalBranchTreeContentDetector.Entry>();
        foreach (var (start, _) in currentByDestination.Values)
        {
            if (visited.Contains(start)) continue;

            // Follow each prior destination to its current source. A closed
            // cycle can restore the prior pairing without taking a destination
            // from another rename, even when main splits or combines blob groups.
            var cycle = new List<KeyValuePair<GoalBranchTreeContentDetector.Entry, GoalBranchTreeContentDetector.Entry>>();
            var source = start;
            while (visited.Add(source) &&
                   priorBySource.TryGetValue(source.Path, out var priorDestination) &&
                   currentByDestination.TryGetValue(priorDestination, out var currentPair))
            {
                cycle.Add(new(source, currentPair.Value));
                source = currentPair.Key;
            }

            if (source != start || cycle.Count < 2) continue;
            foreach (var (from, to) in cycle)
                renames[from] = to;
        }
    }

    private static string GitPathFileName(string gitPath) => gitPath[(gitPath.LastIndexOf('/') + 1)..];

    private static bool AppendFilePatch(StringBuilder patch, GoalBranchTreeContentDetector.Entry change,
        MergeTrainGitObjectReader objects)
    {
        var oldExists = change.OldMode != "000000";
        var newExists = change.NewMode != "000000";
        var path = EncodePath(change.Path);
        AppendNormalized(patch, $"diff --git a/{path} b/{path}");
        if (!oldExists) patch.Append("newfilemode").Append(change.NewMode);
        else if (!newExists) patch.Append("deletedfilemode").Append(change.OldMode);
        else if (change.OldMode != change.NewMode)
            patch.Append("oldmode").Append(change.OldMode).Append("newmode").Append(change.NewMode);

        if (change.OldId == change.NewId) return true;
        var before = ReadContent(objects, change.OldMode, change.OldId);
        var after = ReadContent(objects, change.NewMode, change.NewId);
        if (IsBinary(before) || IsBinary(after))
        {
            patch.Append(change.OldId).Append(change.NewId);
        }
        else if (before.Length != 0 || after.Length != 0)
        {
            AppendNormalized(patch, "--- " + (oldExists ? $"a/{path}" : "/dev/null"));
            AppendNormalized(patch, "+++ " + (newExists ? $"b/{path}" : "/dev/null"));
            return AppendTextChanges(patch, Lines(before), Lines(after));
        }

        return true;
    }

    private static string EncodePath(string path) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(path));

    private static byte[] ReadContent(MergeTrainGitObjectReader objects, string mode, string id) => mode switch
    {
        "000000" => [],
        "160000" => Encoding.ASCII.GetBytes($"Subproject commit {id}\n"),
        _ => objects.Read(id, "blob")
    };

    private static bool IsBinary(byte[] bytes) => bytes.AsSpan(0, Math.Min(bytes.Length, 8_000)).Contains((byte)0);

    private static ReadOnlySpan<string> Lines(byte[] bytes)
    {
        var lines = Encoding.Latin1.GetString(bytes).Split('\n');
        if (lines[^1].Length == 0) return lines.AsSpan(0, lines.Length - 1);
        // Distinguish a final unterminated line during comparison. Normalization drops the marker.
        lines[^1] += '\n';
        return lines;
    }

    private static bool AppendTextChanges(StringBuilder patch, ReadOnlySpan<string> before, ReadOnlySpan<string> after)
    {
        if (before.IsEmpty || after.IsEmpty)
        {
            foreach (var line in before) AppendNormalized(patch.Append('-'), line);
            foreach (var line in after) AppendNormalized(patch.Append('+'), line);
            return true;
        }

        // Myers diff keeps only the furthest point reached on each diagonal for
        // a given edit count. The trace reconstructs the changed lines without
        // hashing hunk offsets or unchanged lines from main.
        var limit = Math.Min(before.Length + after.Length, 2_048);
        var origin = limit + 1;
        var frontier = new int[2 * origin + 1];
        var trace = new List<int[]>();
        for (var edits = 0; edits <= limit; edits++)
        {
            for (var diagonal = -edits; diagonal <= edits; diagonal += 2)
            {
                var index = origin + diagonal;
                var insertion = diagonal == -edits ||
                    (diagonal != edits && frontier[index - 1] < frontier[index + 1]);
                var x = insertion ? frontier[index + 1] : frontier[index - 1] + 1;
                var y = x - diagonal;
                while (x < before.Length && y < after.Length && before[x] == after[y])
                {
                    x++;
                    y++;
                }
                if (x == before.Length && y == after.Length)
                {
                    AppendEdits(patch, before, after, trace);
                    return true;
                }
                frontier[index] = x;
            }
            trace.Add(frontier.AsSpan(origin - edits, 2 * edits + 1).ToArray());
        }
        return false;
    }

    private static void AppendEdits(StringBuilder patch, ReadOnlySpan<string> before, ReadOnlySpan<string> after,
        List<int[]> trace)
    {
        var changes = new (char Sign, string Line)[trace.Count];
        var x = before.Length;
        var y = after.Length;
        for (var edits = trace.Count; edits > 0; edits--)
        {
            var diagonal = x - y;
            var previous = trace[edits - 1];
            var index = diagonal + edits - 1;
            var insertion = diagonal == -edits || (diagonal != edits && previous[index - 1] < previous[index + 1]);
            var previousDiagonal = insertion ? diagonal + 1 : diagonal - 1;
            var previousX = previous[previousDiagonal + edits - 1];
            var previousY = previousX - previousDiagonal;
            changes[edits - 1] = insertion ? ('+', after[previousY]) : ('-', before[previousX]);
            (x, y) = (previousX, previousY);
        }
        foreach (var (sign, line) in changes) AppendNormalized(patch.Append(sign), line);
    }

    private static void AppendNormalized(StringBuilder patch, string line)
    {
        foreach (var character in line)
            if (character is not (' ' or '\t' or '\r' or '\n' or '\f' or '\v')) patch.Append(character);
    }
}
