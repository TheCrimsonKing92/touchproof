using System.Security.Cryptography;
using System.Text;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class MergeTrainOwnChangePatchId
{
    internal static string? Compute(IReadOnlyList<GoalBranchTreeContentDetector.Entry> changes,
        MergeTrainGitObjectReader objects)
    {
        if (changes.Count == 0) return null;
        Span<byte> sum = stackalloc byte[SHA1.HashSizeInBytes];
        sum.Clear();
        foreach (var change in changes)
        {
            var oldExists = change.OldMode != "000000";
            var newExists = change.NewMode != "000000";
            var path = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(change.Path));
            var patch = new StringBuilder();
            AppendNormalized(patch, $"diff --git a/{path} b/{path}");
            if (!oldExists) patch.Append("newfilemode").Append(change.NewMode);
            else if (!newExists) patch.Append("deletedfilemode").Append(change.OldMode);
            else if (change.OldMode != change.NewMode)
                patch.Append("oldmode").Append(change.OldMode).Append("newmode").Append(change.NewMode);

            if (change.OldId != change.NewId)
            {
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
                    if (!AppendTextChanges(patch, Lines(before), Lines(after))) return null;
                }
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
