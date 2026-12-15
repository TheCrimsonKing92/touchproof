namespace Mcg.AgentOrchestrator.Infrastructure;

// Models clean-side EOL rules for a single observed scan. A normalized hash is
// published only when it proves the worktree file still represents the index blob.
internal sealed class GitCleanEolConversion(string root, string common, Func<string, string?> environment,
    IEnumerable<string> trackedPaths, Func<string, bool> isMissingTrackedAttribute, bool ignoreCase, bool autoCrlf,
    WorktreeDirtyTreeHasher.ReadOptionalText readText, Func<bool> withinDeadline)
{
    private const int MaxBlobBytes = 64 * 1024 * 1024;
    private readonly List<Rule> defaults = [];
    private readonly List<Rule> repositoryOverrides = [];
    private readonly Dictionary<string, List<Rule>> worktreeRules = new(StringComparer.Ordinal);
    private bool? sourcesLoaded;

    private enum TextAttribute { Unspecified, KeepBytes, Text, Auto }

    private sealed record Rule(WorktreeIgnorePatternMatcher Pattern, bool FullPath, bool DirectoryOnly,
        TextAttribute? Text, bool SetsEol, bool UsesBinaryMacro);

    internal bool TryHash(FileStream stream, long length, string path, string indexId, out string id)
    {
        id = "";
        if (length > MaxBlobBytes || !withinDeadline() || !TryResolve(path, out var action)) return false;
        var bytes = new byte[(int)length];
        stream.Position = 0;
        if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length ||
            stream.ReadByte() != -1 || stream.Length != length || !withinDeadline()) return false;

        if (action == TextAttribute.KeepBytes || bytes.AsSpan().IndexOf("\r\n"u8) < 0 ||
            (action == TextAttribute.Auto && IsBinary(bytes)))
        {
            id = WorktreeDirtyTreeHasher.HashBlobBytes(bytes, indexId.Length);
            return withinDeadline();
        }

        if (action == TextAttribute.Auto && WorktreeDirtyTreeHasher.HashBlobBytes(bytes, indexId.Length) == indexId)
        {
            // The raw bytes identify the index blob. Git only preserves indexed CRLF
            // text when it can read that blob, so require a verified loose object here.
            if (!HasReadableIndexBlob(indexId, bytes)) return false;
            id = indexId;
            return withinDeadline();
        }

        var outputLength = 0;
        for (var offset = 0; offset < bytes.Length; offset++)
        {
            if (bytes[offset] == '\r' && offset + 1 < bytes.Length && bytes[offset + 1] == '\n') continue;
            bytes[outputLength++] = bytes[offset];
        }
        // Equality identifies the index blob's contents in process, even for packed objects.
        // In auto mode these normalized bytes contain no CR, proving Git would normalize.
        // Otherwise the comparison cannot establish a clean result, so retain the fallback.
        if (WorktreeDirtyTreeHasher.HashBlobBytes(bytes.AsSpan(0, outputLength), indexId.Length) != indexId)
            return false;
        id = indexId;
        return withinDeadline();
    }

    private bool HasReadableIndexBlob(string indexId, ReadOnlySpan<byte> bytes)
    {
        try
        {
            return GitRefFileResolver.TryReadLooseObjectInStore(Path.Combine(common, "objects"), indexId, "blob",
                MaxBlobBytes, out var indexedBytes) && bytes.SequenceEqual(indexedBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsBinary(ReadOnlySpan<byte> bytes)
    {
        var printable = 0;
        var nonPrintable = 0;
        for (var offset = 0; offset < bytes.Length; offset++)
        {
            var value = bytes[offset];
            switch (value)
            {
                case 0: return true;
                case (byte)'\r':
                    if (offset + 1 == bytes.Length || bytes[offset + 1] != '\n') return true;
                    offset++;
                    break;
                case (byte)'\n': break;
                case (byte)'\b' or (byte)'\t' or (byte)'\f' or 0x1b: printable++; break;
                case 0x1a when offset == bytes.Length - 1: break;
                case < 0x20 or 0x7f: nonPrintable++; break;
                default: printable++; break;
            }
        }
        return (printable >> 7) < nonPrintable;
    }

    private bool TryResolve(string path, out TextAttribute action)
    {
        action = TextAttribute.Unspecified;
        sourcesLoaded ??= TryLoadSources();
        if (sourcesLoaded != true) return false;

        var text = TextAttribute.Unspecified;
        var setsEol = false;
        if (!Apply(defaults, path)) return false;
        foreach (var source in WorktreeDirtyTreeHasher.AttributePaths(path))
        {
            var prefixLength = source.LastIndexOf('/') + 1;
            if (!Apply(worktreeRules[source], path[prefixLength..])) return false;
        }
        if (!Apply(repositoryOverrides, path)) return false;
        action = text != TextAttribute.Unspecified ? text : setsEol ? TextAttribute.Text :
            autoCrlf ? TextAttribute.Auto : TextAttribute.KeepBytes;
        return true;

        bool Apply(List<Rule> rules, string relative)
        {
            var basename = relative[(relative.LastIndexOf('/') + 1)..];
            foreach (var rule in rules)
            {
                if (!withinDeadline()) return false;
                if (rule.DirectoryOnly || !rule.Pattern.IsMatch(rule.FullPath ? relative : basename)) continue;
                // Git's built-in binary macro sets -text. Leave its expansion and overrides to Git.
                if (rule.UsesBinaryMacro) return false;
                if (rule.Text is { } assignment) text = assignment;
                setsEol |= rule.SetsEol;
            }
            return true;
        }
    }

    private bool TryLoadSources()
    {
        if (!WorktreeDirtyTreeHasher.TryGetAttributeSources(common, environment, out var locations, out var highest))
            return false;
        foreach (var location in locations)
            if (!ReadRules(location, defaults)) return false;
        foreach (var path in trackedPaths)
        {
            if (!withinDeadline()) return false;
            foreach (var source in WorktreeDirtyTreeHasher.AttributePaths(path))
            {
                if (worktreeRules.ContainsKey(source)) continue;
                var rules = new List<Rule>();
                if (!ReadRules(Path.Combine(root, source), rules) || isMissingTrackedAttribute(source)) return false;
                worktreeRules.Add(source, rules);
            }
        }
        return ReadRules(highest, repositoryOverrides);
    }

    private bool ReadRules(string path, List<Rule> rules)
    {
        if (!withinDeadline() || !readText(path, out var text)) return false;
        if (text.StartsWith('\uFEFF')) text = text[1..];
        foreach (var raw in text.Split('\n'))
        {
            if (!withinDeadline()) return false;
            var line = raw.Trim(' ', '\t', '\r');
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.Length > 1024 || line.Any(c => c != '\t' && (c < ' ' || c > '~'))) return false;
            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var glob = tokens[0];
            if (glob[0] is '!' or '"' || glob.StartsWith("[attr]", StringComparison.Ordinal) ||
                glob.Contains('\\') || glob.Contains("//", StringComparison.Ordinal) || tokens.Length == 1) return false;
            var directoryOnly = glob.EndsWith('/');
            if (directoryOnly) glob = glob[..^1];
            var fullPath = glob.Contains('/');
            if (glob.StartsWith('/')) glob = glob[1..];
            if (glob.Length == 0 || !WorktreeIgnorePatternMatcher.TryCompile(glob, ignoreCase, out var pattern, out _))
                return false;

            TextAttribute? assignment = null;
            var setsEol = false;
            var usesBinaryMacro = false;
            foreach (var token in tokens.AsSpan(1))
            {
                switch (token)
                {
                    case "text": assignment = TextAttribute.Text; break;
                    case "text=auto": assignment = TextAttribute.Auto; break;
                    case "-text": assignment = TextAttribute.KeepBytes; break;
                    case "!text": assignment = TextAttribute.Unspecified; break;
                    case "eol=lf" or "eol=crlf": setsEol = true; break;
                    case "binary": usesBinaryMacro = true; break;
                    // Diff drivers affect diffs, even when the same rule also sets text.
                    case var driver when driver.StartsWith("diff=", StringComparison.Ordinal): break;
                    default: return false;
                }
            }
            if (assignment.HasValue || setsEol || usesBinaryMacro)
                rules.Add(new(pattern, fullPath, directoryOnly, assignment, setsEol, usesBinaryMacro));
        }
        return true;
    }
}
