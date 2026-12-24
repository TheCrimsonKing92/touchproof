using Mcg.AgentOrchestrator.Infrastructure;

internal static class FixtureCommitTreeReader
{
    internal static bool TryRead(string repository, string revision, out string treeId)
    {
        treeId = string.Empty;
        const string suffix = "^{tree}";
        if (!revision.EndsWith(suffix, StringComparison.Ordinal)) return false;

        var basis = revision[..^suffix.Length];
        if (basis.Length == 0 || basis.StartsWith('-') || basis.IndexOfAny(['^', '~', ':', '@', '{', '}']) >= 0 ||
            (basis.Length is 40 or 64 && basis.All(Uri.IsHexDigit)) ||
            !FixtureRefFileReader.TryRead(repository, basis, out var commit)) return false;

        try
        {
            if (GitPathQuery.RefusingEnvironmentVariables.Any(name => Environment.GetEnvironmentVariable(name) is not null) ||
                Environment.GetEnvironmentVariable("GIT_REPLACE_REF_BASE") is not null ||
                Environment.GetEnvironmentVariable("GIT_NO_REPLACE_OBJECTS") is not null)
                return false;

            var common = Path.Combine(repository, ".git");
            if (File.Exists(common))
            {
                var pointer = File.ReadAllText(common).TrimEnd();
                if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal)) return false;
                var git = Path.GetFullPath(pointer[8..], repository);
                common = Path.GetFullPath(File.ReadAllText(Path.Combine(git, "commondir")).TrimEnd(), git);
            }

            if (Directory.Exists(Path.Combine(common, "refs", "replace")) ||
                File.Exists(Path.Combine(common, "info", "grafts")) ||
                !GitRevisionReader.TryReadPackedRefs(common, out var packed) ||
                packed.Any(entry => entry.Name.StartsWith("refs/replace/", StringComparison.Ordinal))) return false;

            // The object reader checks the decompressed type, size and content hash.
            var objects = Path.Combine(common, "objects");
            const int limit = 1_048_576;
            if (!GitRefFileResolver.TryReadLooseObjectInStore(objects, commit, "commit", limit, out var bytes))
                return false;

            var end = bytes.AsSpan().IndexOf("\n\n"u8);
            if (end < 0) return false;
            var headers = System.Text.Encoding.ASCII.GetString(bytes, 0, end).Split('\n');
            if (!headers[0].StartsWith("tree ", StringComparison.Ordinal)) return false;
            var id = headers[0][5..];
            if (id.Length != commit.Length || !id.All(char.IsAsciiHexDigitLower)) return false;

            var index = 1;
            while (index < headers.Length && headers[index].StartsWith("parent ", StringComparison.Ordinal))
            {
                var parent = headers[index++][7..];
                if (parent.Length != commit.Length || !parent.All(Uri.IsHexDigit)) return false;
            }
            if (headers.Length != index + 2 ||
                !headers[index].StartsWith("author ", StringComparison.Ordinal) ||
                !headers[index + 1].StartsWith("committer ", StringComparison.Ordinal) ||
                !GitRefFileResolver.TryReadLooseObjectInStore(objects, id, "tree", limit, out _)) return false;

            treeId = id;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                      ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
