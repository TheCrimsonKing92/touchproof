public sealed class VerifiedRepositoryRootTests
{
    [Xunit.Fact]
    public void EnvironmentRootWinsForGitDirectoryAndFileAndInvalidValuesUseCallerPath()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), "verified-root-tests", Guid.NewGuid().ToString("N"));
        var candidateRoot = Path.Combine(sandbox, "candidate");
        try
        {
            Directory.CreateDirectory(Path.Combine(candidateRoot, "tests"));
            File.WriteAllText(Path.Combine(candidateRoot, "Mcg.AgentOrchestrator.sln"), "");

            string Resolve(string? value) => VerifiedRepositoryRoot.Resolve(
                name => name == VerifiedRepositoryRoot.VariableName ? value : null);

            foreach (var invalid in new[] { null, "", "relative", "invalid\0path", candidateRoot, Path.Combine(sandbox, "missing") })
            {
                var error = Assert.Throws<DirectoryNotFoundException>(() => Resolve(invalid));
                Assert.Contains("MCG_ORCHESTRATOR_REPOSITORY_ROOT", error.Message, StringComparison.Ordinal);
            }

            Directory.CreateDirectory(Path.Combine(candidateRoot, ".git"));
            Assert.Equal(candidateRoot, Resolve(candidateRoot));
            Directory.Delete(Path.Combine(candidateRoot, ".git"));
            File.WriteAllText(Path.Combine(candidateRoot, ".git"), "gitdir: elsewhere");
            Assert.Equal(candidateRoot, Resolve(candidateRoot));
        }
        finally
        {
            if (Directory.Exists(sandbox))
                Directory.Delete(sandbox, recursive: true);
        }
    }
}
