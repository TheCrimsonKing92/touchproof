internal static class InProcessGitSymbolicHeadQuietForms
{
    internal static bool TryRead(FixtureRepositoryWriter writer, out string output, out int exit)
    {
        output = "";
        exit = 1;
        if (!InProcessGitFunnel.TryReadFixtureRevision(writer, "HEAD", out _)) return false;
        if (writer.HeadReference() is not { } reference) return true;
        output = reference + "\n";
        exit = 0;
        return true;
    }
}
