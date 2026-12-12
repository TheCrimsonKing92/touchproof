using Mcg.AgentOrchestrator.Core;
using Xunit;
using Repository = ReverseDependencyIndexScopeTests.Repository;

// Parallel-safe: the fixture owns its repository and index cache.
public sealed class ReverseDependencyIndexEntrySharingTests
{
    [Fact]
    public void Read_OneFileRewritten_SharesEveryUnchangedEntry()
    {
        using var repository = Repository.Create();
        for (var index = 0; index < 200; index++)
        {
            repository.Write($"{Repository.TestDirectory}/Support/Helper{index}.cs",
                $"namespace Fixture; public class Helper{index} {{ }}");
        }

        var cache = new ReverseDependencyIndexCache();
        var before = ReadIndex(repository, cache, out _);
        repository.Write(Repository.CoreSource,
            "namespace Mcg.AgentOrchestrator.Core; public sealed class DispatchFailureClassifier { public int Value; }");
        var after = ReadIndex(repository, cache, out var reparsedFileCount);
        Assert.True(before.Files.Count >= 200);
        Assert.Equal(before.Files.Keys.Order(), after.Files.Keys.Order());
        var changedPath = repository.GetPath(Repository.CoreSource);
        Assert.NotSame(before.Files[changedPath], after.Files[changedPath]);
        foreach (var (path, entry) in before.Files)
        {
            if (path != changedPath)
                Assert.Same(entry, after.Files[path]);
        }
        Assert.Equal(1, reparsedFileCount);
    }

    private static ReverseDependencyTestImpactReader.ReverseDependencyIndex ReadIndex(
        Repository repository, ReverseDependencyIndexCache cache, out int reparsedFileCount)
    {
        var selection = ReverseDependencyTestImpactReader.Read(repository.Root, [Repository.CoreSource], cache: cache);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, selection.Outcome);
        Assert.NotNull(selection.CacheReceipt);
        reparsedFileCount = selection.CacheReceipt.ReparsedFileCount;
        Assert.True(cache.TryGet(selection.CacheReceipt.Fingerprint, out var index, out _));
        return index;
    }
}
