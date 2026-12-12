using Mcg.AgentOrchestrator.Core;

public sealed class ReverseDependencyRepositoryIdentityRefTests
{
    [Fact]
    public void PackedBranchLockUsesHeadFallbackUntilLockIsRemoved()
    {
        using var repository = new GitRefStoreReaderTests.Fixture();
        repository.WritePackedBranch();
        const string lockName = "refs/heads/main.lock";
        repository.Write(lockName, "");

        const string identityPrefix = "git:directory;head=ref: refs/heads/main;resolved=";
        Assert.Equal(identityPrefix + "ref: refs/heads/main",
            ReverseDependencyTestImpactReader.ReadRepositoryIdentity(repository.Root));

        File.Delete(Path.Combine(repository.GitDirectory, lockName));

        Assert.Equal(identityPrefix + GitRefStoreReaderTests.PackedId,
            ReverseDependencyTestImpactReader.ReadRepositoryIdentity(repository.Root));
    }
}
