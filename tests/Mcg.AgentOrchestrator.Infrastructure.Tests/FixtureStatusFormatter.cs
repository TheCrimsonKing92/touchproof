using System.Text;

internal static class FixtureStatusFormatter
{
    private const string MissingId = "0000000000000000000000000000000000000000";

    internal static bool TryFormat(FixtureRepositoryWriter writer, string head, string? branch, bool porcelainV2,
        Dictionary<string, string> committed, Dictionary<string, string> staged,
        Dictionary<string, byte[]> working, string[] untracked, out string output)
    {
        output = "";
        // Git's default 50% similarity threshold rules out pairs whose sizes differ
        // by more than a factor of two. Other add/delete pairs may become renames.
        var additions = staged.Where(pair => !committed.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray();
        var deletions = committed.Where(pair => !staged.ContainsKey(pair.Key)).Select(pair => pair.Value).ToArray();
        if (additions.Length > 0 && deletions.Length > 0)
        {
            var addedSizes = additions.Select(id => writer.ReadObject(id, "blob").LongLength).ToArray();
            foreach (var id in deletions)
            {
                var removedSize = writer.ReadObject(id, "blob").LongLength;
                if (addedSizes.Any(size => Math.Min(size, removedSize) * 2 >= Math.Max(size, removedSize))) return false;
            }
        }

        var result = new StringBuilder();
        if (porcelainV2)
            result.Append("# branch.oid ").Append(head).Append('\n')
                .Append("# branch.head ").Append(branch ?? "(detached)").Append('\n');
        foreach (var path in committed.Keys.Union(staged.Keys).Order(StringComparer.Ordinal))
        {
            if (!InProcessGitFunnel.SafeFixturePath(path)) return false;
            var headId = committed.GetValueOrDefault(path);
            var indexId = staged.GetValueOrDefault(path);
            var hasWorktreeFile = working.TryGetValue(path, out var bytes);
            var indexChange = headId == indexId ? '.' : headId is null ? 'A' : indexId is null ? 'D' : 'M';
            var worktreeChange = indexId is null ? '.' : !hasWorktreeFile ? 'D' :
                FixtureRepositoryWriter.HashBlob(bytes!) == indexId ? '.' : 'M';
            if (indexChange == '.' && worktreeChange == '.') continue;

            if (porcelainV2)
                result.Append("1 ").Append(indexChange).Append(worktreeChange).Append(" N... ")
                    .Append(Mode(headId is not null)).Append(' ').Append(Mode(indexId is not null)).Append(' ')
                    .Append(Mode(hasWorktreeFile)).Append(' ').Append(headId ?? MissingId).Append(' ')
                    .Append(indexId ?? MissingId).Append(' ').Append(path).Append('\n');
            else
                result.Append(indexChange == '.' ? ' ' : indexChange)
                    .Append(worktreeChange == '.' ? ' ' : worktreeChange).Append(' ').Append(path).Append('\n');
        }
        foreach (var path in untracked) result.Append(porcelainV2 ? "? " : "?? ").Append(path).Append('\n');
        output = result.ToString();
        return true;
    }

    private static string Mode(bool present) => present ? "100644" : "000000";
}
