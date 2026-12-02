using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Repository = ReverseDependencyIndexScopeTests.Repository;

// Parallel-safe: each test uses its own pool and any repository and cache are private.
public sealed class IdentifierStringPoolTests
{
    private const string ConsumerSource = "src/Mcg.AgentOrchestrator.App/Cli/RunGoalService.cs";

    [Fact]
    public void Parse_SharedIdentifiers_ReuseInstancesAcrossSources()
    {
        const string shared = "SharedIdentifier";
        var first = $"public class First : {shared} {{ public void SharedMember() {{ }} }}";
        var second = $"public class Second : {shared} {{ public void SharedMember() {{ }} }}";
        var pool = new IdentifierStringPool();
        var firstType = Assert.Single(Parse(first, pool).DeclaredTypes);
        var secondType = Assert.Single(Parse(second, pool).DeclaredTypes);

        var canonical = FindIdentifier(firstType.ReferencedIdentifiers, shared);
        Assert.Same(canonical, FindIdentifier(secondType.ReferencedIdentifiers, shared));
        Assert.Same(canonical, FindIdentifier(firstType.UnattributedIdentifiers!, shared));
        Assert.Same(canonical, FindIdentifier(secondType.UnattributedIdentifiers!, shared));
        Assert.Same(Assert.Single(firstType.Members).Name, Assert.Single(secondType.Members).Name);

        var unpooledFirst = Assert.Single(Parse(first).DeclaredTypes);
        var unpooledSecond = Assert.Single(Parse(second).DeclaredTypes);
        var unpooledIdentifier = FindIdentifier(unpooledFirst.ReferencedIdentifiers, shared);
        var otherUnpooledIdentifier = FindIdentifier(unpooledSecond.ReferencedIdentifiers, shared);
        Assert.Equal(canonical, unpooledIdentifier);
        Assert.Equal(unpooledIdentifier, otherUnpooledIdentifier);
        Assert.NotSame(unpooledIdentifier, otherUnpooledIdentifier);
    }

    [Fact]
    public void Parse_MultipleTypesAndMembers_PreservesSymbolValues()
    {
        var source = """
            public partial record Scenario(Input Value) : SharedBase
            {
                public Input Property => Value;
                public Input Method(Input argument) => argument;
                public class Nested { public int Count => 1; }
            }
            public class ScenarioTests
            {
                [Xunit.Fact] public void Runs() { }
            }
            """;
        var pool = new IdentifierStringPool();

        var pooled = Parse(source, pool);
        var unpooled = Parse(source);

        Assert.Equal(["Scenario", "ScenarioTests"], pooled.DeclaredTypes.Select(type => type.Name));
        var scenario = pooled.DeclaredTypes[0];
        Assert.Equal(["Value", "Property", "Method", "Nested"], scenario.Members.Select(member => member.Name));
        Assert.Equal("Nested", Assert.Single(scenario.NestedTypes).Name);
        Assert.Equal("ScenarioTests", Assert.Single(pooled.TestClassNames));
        Assert.NotEmpty(scenario.UnattributedLines!);
        Assert.Same(pool.GetOrAdd("SharedBase"), FindIdentifier(scenario.UnattributedIdentifiers!, "SharedBase"));
        Assert.Equal(JsonSerializer.Serialize(unpooled), JsonSerializer.Serialize(pooled));
    }

    [Fact]
    public void Read_TwoSnapshotsAndClear_SharesThenReplacesInstances()
    {
        using var first = Repository.Create();
        using var second = Repository.Create();
        second.Write(ConsumerSource, """
            public sealed class RunGoalService
            {
                public DispatchFailureClassifier CreateClassifier() => new();
            }
            """);
        var cache = new ReverseDependencyIndexCache();

        var (firstReceipt, firstIndex) = BuildIndex(first, cache);
        var (secondReceipt, secondIndex) = BuildIndex(second, cache);
        Assert.NotEqual(firstReceipt.Fingerprint, secondReceipt.Fingerprint);
        Assert.Equal(2, secondReceipt.RetainedSnapshotCount);

        var canonical = Assert.Single(firstIndex.Files[first.GetPath(Repository.CoreSource)].Symbols!.DeclaredTypes).Name;
        Assert.Equal("DispatchFailureClassifier", canonical);
        var firstConsumer = Assert.Single(firstIndex.Files[first.GetPath(ConsumerSource)].Symbols!.DeclaredTypes);
        var secondConsumer = Assert.Single(secondIndex.Files[second.GetPath(ConsumerSource)].Symbols!.DeclaredTypes);
        Assert.Same(canonical, FindIdentifier(firstConsumer.ReferencedIdentifiers, canonical));
        Assert.Same(canonical, FindIdentifier(secondConsumer.ReferencedIdentifiers, canonical));

        cache.Clear();
        Assert.Equal(0, cache.Count);
        var (rebuiltReceipt, rebuiltIndex) = BuildIndex(first, cache);
        Assert.Equal(firstReceipt.Fingerprint, rebuiltReceipt.Fingerprint);
        var rebuiltConsumer = Assert.Single(rebuiltIndex.Files[first.GetPath(ConsumerSource)].Symbols!.DeclaredTypes);
        Assert.NotSame(canonical, FindIdentifier(rebuiltConsumer.ReferencedIdentifiers, canonical));
    }

    [Fact]
    public async Task Parse_ConcurrentSources_CanonicalizesEachOrdinalIdentifier()
    {
        var pool = new IdentifierStringPool();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parses = Enumerable.Range(0, 32).Select(async index =>
        {
            var source = $$"""
                public class Type{{index}} : SharedBase
                {
                    public SharedResult SharedMethod(SharedInput input)
                    {
                        return SharedFactory.Create(input, SharedValue, sharedValue);
                    }
                }
                """;
            await start.Task.ConfigureAwait(false);
            return Assert.Single(Parse(source, pool).DeclaredTypes);
        }).ToArray();

        start.SetResult();
        var declarations = await Task.WhenAll(parses);
        var identifiers = declarations.SelectMany(type => type.ReferencedIdentifiers
            .Concat(type.UnattributedIdentifiers!)
            .Concat(type.Members.Select(member => member.Name))
            .Concat(type.Members.SelectMany(member => member.ReferencedIdentifiers!))
            .Append(type.Name));

        var byText = identifiers.ToLookup(identifier => identifier, StringComparer.Ordinal);
        Assert.All(declarations, type =>
        {
            Assert.Contains("SharedValue", type.ReferencedIdentifiers);
            Assert.Contains("sharedValue", type.ReferencedIdentifiers);
        });
        Assert.All(byText, group => Assert.Single(group.Distinct(ReferenceEqualityComparer.Instance)));
    }

    private static CSharpTestClassScanner.SourceSymbols Parse(string source, IdentifierStringPool? pool = null)
    {
        var parsed = pool is null
            ? CSharpTestClassScanner.TryReadSourceSymbols(source, out var symbols)
            : CSharpTestClassScanner.TryReadSourceSymbols(source, pool, out symbols);
        Assert.True(parsed);
        return symbols;
    }

    private static string FindIdentifier(IEnumerable<string> identifiers, string text) =>
        identifiers.Single(identifier => string.Equals(identifier, text, StringComparison.Ordinal));

    private static (ReverseDependencyCacheReceipt Receipt, ReverseDependencyTestImpactReader.ReverseDependencyIndex Index)
        BuildIndex(Repository repository, ReverseDependencyIndexCache cache)
    {
        var selection = ReverseDependencyTestImpactReader.Read(repository.Root, [Repository.CoreSource], cache: cache);
        var receipt = Assert.IsType<ReverseDependencyCacheReceipt>(selection.CacheReceipt);
        Assert.Equal(ReverseDependencyCacheDisposition.Miss, receipt.Disposition);
        Assert.True(cache.TryGet(receipt.Fingerprint, out var index, out _));
        return (receipt, index);
    }
}
