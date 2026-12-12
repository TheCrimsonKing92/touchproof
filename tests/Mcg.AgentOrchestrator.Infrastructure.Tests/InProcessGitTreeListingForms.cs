internal static class InProcessGitTreeListingForms
{
    internal static bool Matches(IReadOnlyList<string> args) =>
        args is ["ls-tree", "-r", var revision] && revision.Length > 0 && !revision.StartsWith('-');

    internal static bool TryRead(FixtureRepositoryWriter writer, IReadOnlyList<string> args, out string output)
    {
        output = "";
        if (!InProcessGitFunnel.TryReadFixtureRevision(writer, args[^1], out var id)) return false;
        var files = writer.ReadCommitFiles(id);
        if (files.Keys.Any(path => !FixtureRepositoryWriter.SafeFixturePath(path))) return false;
        output = string.Concat(files.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"100644 blob {pair.Value}\t{pair.Key}\n"));
        return true;
    }
}
