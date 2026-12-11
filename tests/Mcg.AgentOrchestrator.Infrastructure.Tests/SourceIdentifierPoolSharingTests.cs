using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = RepositoryTestReachTests.RepositoryFixture;

// Parallel-safe: the fixture's memory caches and persistent stores use a private root.
public sealed class SourceIdentifierPoolSharingTests
{
    [Fact]
    public void Scan_FiftyClassesAndDiskReloads_ShareIdentifierInstances()
    {
        using var repository = new Repository();
        const string fixtureNamespace = "SourcePoolFixture";
        var state = Directory.CreateDirectory(Path.Combine(repository.Root, ".orchestrator")).FullName;
        var extractDirectory = Path.Combine(state, AcceptanceTestClassSourceExtractStore.DirectoryName);
        var paths = Enumerable.Range(0, 50).Select(number =>
        {
            var relative = $"{Repository.TestDirectory}/Scenario{number}Tests.cs";
            repository.Write(relative, $$"""
                using Xunit;
                using {{fixtureNamespace}};
                namespace {{fixtureNamespace}};
                public class Scenario{{number}}Tests
                {
                    [Fact] public void Runs() { _ = new {{fixtureNamespace}}.SharedType(); }
                    [Theory, InlineData(1)] public void GivenData(int value) { }
                }
                """);
            return Path.Combine(repository.Root, relative);
        }).ToArray();

        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            Assert.True(CSharpTestClassScanner.TryReadSourceSymbols(File.ReadAllText(path),
                IdentifierStringPool.Process, out var symbols));
            var type = Assert.Single(symbols.DeclaredTypes);
            Check(type.ReferencedIdentifiers.Concat(type.Members.SelectMany(member => member.ReferencedIdentifiers!)));
        }

        var withoutDisk = new AcceptanceTestClassSourceCache(storeDirectory: null);
        VerifyAcceptance(withoutDisk);
        VerifyAcceptance(new AcceptanceTestClassSourceCache(extractDirectory));
        var acceptanceReload = new AcceptanceTestClassSourceCache(extractDirectory);
        VerifyAcceptance(acceptanceReload);
        Assert.Equal(0, acceptanceReload.ParsedFileCount);

        var writerRoots = new FocusedEvidenceParsedRootCache.Store(64);
        VerifyFacts(new FocusedEvidenceDeclarationFactStore(writerRoots));
        Assert.Equal(paths.Length, writerRoots.Count);
        var readerRoots = new FocusedEvidenceParsedRootCache.Store(64);
        VerifyFacts(new FocusedEvidenceDeclarationFactStore(readerRoots));
        Assert.Equal(0, readerRoots.Count);

        void VerifyAcceptance(AcceptanceTestClassSourceCache cache)
        {
            var extracts = cache.Extract(repository.Root, paths);
            Assert.Equal(paths.Length, extracts.Count);
            foreach (var extract in extracts)
            {
                var type = Assert.Single(extract.Ancestry!.Classes);
                Check(type.Attributes.Concat(type.Scopes.Select(scope => scope.Prefix))
                    .Concat(type.Scopes.SelectMany(scope => scope.Usings.Select(directive => directive.Target))));
            }
        }

        void VerifyFacts(FocusedEvidenceDeclarationFactStore store)
        {
            foreach (var path in paths)
            {
                var facts = store.ReadSnapshot(path, repository.Root, File.ReadAllText(path));
                var type = Assert.Single(facts.Types);
                Check(type.MethodAttributeNames.Concat(type.Shape.Methods.SelectMany(method =>
                    method.Attributes.Select(attribute => attribute.Name)))
                    .Concat(facts.Usings.Select(directive => directive.Name!)));
            }
        }

        void Check(IEnumerable<string> identifiers)
        {
            var occurrences = identifiers.ToArray();
            foreach (var name in new[] { "Fact", "InlineData", fixtureNamespace })
            {
                var matches = occurrences.Where(value => value == name).ToArray();
                Assert.NotEmpty(matches);
                if (canonical.TryAdd(name, matches[0]))
                    Assert.Same(IdentifierStringPool.Process.GetOrAdd(name), canonical[name]);
                Assert.All(matches, value => Assert.Same(canonical[name], value));
            }
        }
    }
}
