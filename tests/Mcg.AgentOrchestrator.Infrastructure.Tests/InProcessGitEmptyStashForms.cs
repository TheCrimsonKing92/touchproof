internal static class InProcessGitEmptyStashForms
{
    internal static bool CanList(FixtureRepositoryWriter writer) =>
        new[] { "refs/stash", "logs/refs/stash", "packed-refs" }.All(path =>
            InProcessGitFunnel.SafeFileLocation(writer.CommonDirectory, path) &&
            !Path.Exists(Path.Combine(writer.CommonDirectory, path)));
}
