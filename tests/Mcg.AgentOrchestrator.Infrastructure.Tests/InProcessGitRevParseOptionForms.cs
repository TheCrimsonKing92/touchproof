internal static class InProcessGitRevParseOptionForms
{
    internal static bool TryRead(FixtureRepositoryWriter writer, out string output)
    {
        output = "";
        if (!InProcessGitFunnel.TryReadFixtureRevision(writer, "HEAD", out var id)) return false;
        var reference = writer.HeadReference();
        if (reference is null)
        {
            output = "HEAD\n";
            return true;
        }

        var branch = reference["refs/heads/".Length..];
        if (!InProcessGitFunnel.TryReadFixtureRevision(writer, branch, out var branchId) || id != branchId)
            return false;
        output = branch + "\n";
        return true;
    }
}
