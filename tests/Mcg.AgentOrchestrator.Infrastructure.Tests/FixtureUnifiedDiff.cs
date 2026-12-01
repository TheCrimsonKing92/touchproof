using System.Text;

internal static class FixtureUnifiedDiff
{
    private const int ContextLines = 3;
    private const string MissingAbbreviation = "0000000";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool TryFormat(FixtureRepositoryWriter writer, Dictionary<string, string> committed,
        Dictionary<string, byte[]> working, out string output)
    {
        output = "";
        if (committed.Keys.Any(path => !InProcessGitFunnel.SafeFixturePath(path) ||
                InProcessGitFunnel.IsAttributesFile(path) || InProcessGitFunnel.HasWorkingAttributes(writer, path)))
            return false;
        if (working.Keys.Any(path => !committed.ContainsKey(path)) &&
            committed.Keys.Any(path => !working.ContainsKey(path))) return false; // Possible rename.

        var patch = new StringBuilder();
        foreach (var path in committed.Keys.Union(working.Keys).Order(StringComparer.Ordinal))
        {
            var oldId = committed.GetValueOrDefault(path);
            var newBytes = working.GetValueOrDefault(path);
            var newId = newBytes is null ? null : FixtureRepositoryWriter.HashBlob(newBytes);
            if (oldId == newId) continue;
            byte[] oldBytes = oldId is null ? [] : writer.ReadObject(oldId, "blob");
            if (!TryReadLines(oldBytes, out var oldLines) || !TryReadLines(newBytes ?? [], out var newLines)) return false;

            patch.Append("diff --git a/").Append(path).Append(" b/").Append(path).Append('\n');
            if (oldId is null) patch.Append("new file mode 100644\n");
            if (newId is null) patch.Append("deleted file mode 100644\n");
            patch.Append("index ").Append(oldId is null ? MissingAbbreviation : InProcessGitFunnel.Abbreviate(writer, oldId))
                .Append("..").Append(newId is null ? MissingAbbreviation : InProcessGitFunnel.Abbreviate(writer, newId))
                .Append(oldId is not null && newId is not null ? " 100644\n" : "\n");
            if (oldLines.Length == 0 && newLines.Length == 0) continue;
            patch.Append("--- ").Append(oldId is null ? "/dev/null" : "a/" + path).Append('\n')
                .Append("+++ ").Append(newId is null ? "/dev/null" : "b/" + path).Append('\n');
            if (!TryAppendHunk(patch, oldLines, newLines)) return false;
        }
        output = patch.ToString();
        return true;
    }

    private static bool TryReadLines(byte[] bytes, out string[] lines)
    {
        lines = [];
        if (bytes.Contains((byte)0)) return false;
        var text = StrictUtf8.GetString(bytes);
        if (text.Length == 0) return true;
        lines = text.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++) lines[i] += "\n";
        if (lines[^1].Length == 0) lines = lines[..^1];
        return true;
    }

    private static bool TryAppendHunk(StringBuilder patch, string[] before, string[] after)
    {
        var common = Math.Min(before.Length, after.Length);
        var prefix = 0;
        while (prefix < common && before[prefix] == after[prefix]) prefix++;
        var suffix = 0;
        while (suffix < common - prefix && before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        var oldEnd = before.Length - suffix;
        var newEnd = after.Length - suffix;
        var removed = before[prefix..oldEnd];
        var added = after[prefix..newEnd];
        // A single unambiguous replacement needs neither Myers tie-breaking nor xdiff's
        // change-group shifting. Repeated context in a change can shift its boundaries.
        var context = before.Take(prefix).Concat(before.Skip(oldEnd)).ToHashSet(StringComparer.Ordinal);
        if (removed.Intersect(added, StringComparer.Ordinal).Any() || removed.Any(context.Contains) ||
            added.Any(context.Contains)) return false;

        var start = Math.Max(0, prefix - ContextLines);
        var trailing = Math.Min(suffix, ContextLines);
        patch.Append("@@ -").Append(Range(start, oldEnd + trailing - start))
            .Append(" +").Append(Range(start, newEnd + trailing - start)).Append(" @@");
        for (var i = start - 1; i >= 0; i--)
        {
            var line = before[i];
            if (line[0] is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$')) continue;
            var label = line.TrimEnd(' ', '\t', '\r', '\n');
            // The native formatter truncates this label at 80 bytes.
            if (Encoding.UTF8.GetByteCount(label) > 80) return false;
            patch.Append(' ').Append(label);
            break;
        }
        patch.Append('\n');
        AppendLines(patch, ' ', before.AsSpan(start, prefix - start));
        AppendLines(patch, '-', removed);
        AppendLines(patch, '+', added);
        AppendLines(patch, ' ', before.AsSpan(oldEnd, trailing));
        return true;
    }

    private static string Range(int start, int count) => count switch
    {
        0 => FormattableString.Invariant($"{start},0"),
        1 => FormattableString.Invariant($"{start + 1}"),
        _ => FormattableString.Invariant($"{start + 1},{count}")
    };

    private static void AppendLines(StringBuilder patch, char prefix, ReadOnlySpan<string> lines)
    {
        foreach (var line in lines)
        {
            patch.Append(prefix).Append(line);
            if (!line.EndsWith('\n')) patch.Append("\n\\ No newline at end of file\n");
        }
    }
}
