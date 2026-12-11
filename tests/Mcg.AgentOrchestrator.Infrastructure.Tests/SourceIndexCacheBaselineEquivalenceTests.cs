using System.Text.Json;
using System.Text.Json.Nodes;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = RepositoryTestReachTests.RepositoryFixture;

// Parallel-safe: fixture paths and caches are private; scanner overrides are async-local.
public sealed class SourceIndexCacheBaselineEquivalenceTests
{
    private const string BaseCommit = "fc1544632ada552ffc23ea7a7102df109c6d7bc8";
    private const string Target = Repository.TestDirectory + "/ChangedSourceTests.cs";
    private const string Other = Repository.TestDirectory + "/UnrelatedTests.cs";

    [Fact]
    public void SelectionsAndDeclarations_MatchBaseAcrossOneFileRewrite()
    {
        using var repository = new Repository();
        for (var index = 0; index < 200; index++)
        {
            repository.Write($"{Repository.TestDirectory}/Support/Helper{index}.cs",
                $"namespace Fixture; public class Helper{index} {{ }}");
        }

        repository.Write(Other, "namespace Fixture; public class UnrelatedTests { [Fact] public void Runs() {} }");
        repository.Write(Target, """
            using Xunit;
            namespace Fixture;
            public class ChangedSourceTests { [Fact] public void Before() { _ = new ChangedSource(); } }
            """);
        var paths = new[] { Target, Other }.Select(path => Path.Combine(repository.Root, path)).ToArray();
        var reverse = new ReverseDependencyIndexCache();
        var acceptance = new AcceptanceTestClassSourceCache(storeDirectory: null);
        var facts = new FocusedEvidenceDeclarationFactStore(new FocusedEvidenceParsedRootCache.Store(
            FocusedEvidenceParsedRootCache.Capacity));
        using var acceptanceScope = AcceptanceTestClassSourceCache.Use(acceptance);
        using var factsScope = FocusedEvidenceDeclarationFactStore.Use(facts);

        var before = Capture(repository.Root, paths, reverse, acceptance, facts);
        repository.Write(Target, """
            using Xunit;
            namespace Fixture;
            public partial class ChangedSourceTests
            {
                [Theory, InlineData(1)] public void AfterRewrite(int value) {}
            }
            """);
        var after = Capture(repository.Root, paths, reverse, acceptance, facts);
        var actual = JsonSerializer.Serialize(new { BaseCommit, Before = before, After = after },
            new JsonSerializerOptions { WriteIndented = true });
        if (Environment.GetEnvironmentVariable("MCG_TEST_INPUT_SOURCE_INDEX_BASELINE_WRITE") is { } writePath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(writePath))!);
            File.WriteAllText(writePath, actual + "\n");
            return;
        }

        var expectedPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "SourceIndexCacheBaseline", "fc1544632.json");
        var expected = JsonNode.Parse(File.ReadAllText(expectedPath));
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(actual)), actual);
    }

    private static object Capture(string root, string[] paths, ReverseDependencyIndexCache reverse,
        AcceptanceTestClassSourceCache acceptance, FocusedEvidenceDeclarationFactStore facts)
    {
        var selection = ReverseDependencyTestImpactReader.Read(root, [Repository.Source], cache: reverse);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved, selection.Outcome);
        Assert.NotNull(selection.CacheReceipt);
        Assert.True(reverse.TryGet(selection.CacheReceipt.Fingerprint, out var index, out _));
        Assert.True(index.Files.Count >= 200);
        return new
        {
            ChangedPaths = new[] { Repository.Source },
            Outcome = selection.Outcome.ToString(),
            selection.TestClassNames,
            selection.Reason,
            FocusedMethods = FocusedEvidenceMethodResolver.FindTestMethodNames(paths, "ChangedSourceTests", root),
            Declarations = paths.Select(path => new
            {
                Path = Path.GetRelativePath(root, path).Replace('\\', '/'),
                index.Files[Path.GetFullPath(path)].Symbols,
                FocusedFacts = facts.Read(path, root)
            }).ToArray(),
            AcceptanceExtracts = acceptance.Extract(root, paths),
            AcceptanceClasses = AcceptanceTestClassSourceScanner.Scan(root, paths)
        };
    }
}
