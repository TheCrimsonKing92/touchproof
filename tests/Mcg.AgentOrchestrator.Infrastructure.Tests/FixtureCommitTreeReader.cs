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

        // The shared loose-object resolver follows commondir, checks object sizes and hashes,
        // and rejects replacements. Prove the type first since Git also peels a tree to itself.
        return GitRefFileResolver.TryResolve(repository, commit + "^{commit}", out var verified) &&
               verified == commit &&
               GitRefFileResolver.TryResolve(repository, commit + suffix, out treeId);
    }
}
