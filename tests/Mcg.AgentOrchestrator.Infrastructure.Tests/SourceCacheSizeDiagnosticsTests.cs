using System.Globalization;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;
using Repository = RepositoryTestReachTests.RepositoryFixture;

// Parallel-safe: private caches establish exact counts; the tick check exercises the live emitter.
public sealed class SourceCacheSizeDiagnosticsTests
{
    [Fact]
    public void Publish_ReportsCountsAndEstimatedBytesForAllFourCaches()
    {
        using var repository = new Repository();
        const string test = Repository.TestDirectory + "/SizeTests.cs";
        repository.Write(test, "public class SizeTests { [Fact] public void Runs() {} }");
        var path = Path.Combine(repository.Root, test);
        var reverse = new ReverseDependencyIndexCache();
        var roots = new FocusedEvidenceParsedRootCache.Store(16);
        var acceptance = new AcceptanceTestClassSourceCache(storeDirectory: null);
        var declarations = new FocusedEvidenceDeclarationFactStore(roots);
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved,
            ReverseDependencyTestImpactReader.Read(repository.Root, [Repository.Source], cache: reverse).Outcome);
        repository.Write(Repository.Source, "public class ChangedSource { public int Value; }");
        Assert.Equal(ReverseDependencySelectionOutcome.Resolved,
            ReverseDependencyTestImpactReader.Read(repository.Root, [Repository.Source], cache: reverse).Outcome);
        acceptance.Extract(repository.Root, [path]);
        declarations.Read(path, repository.Root);

        var formatted = SourceCacheSizeDiagnostics.Format(7, reverse, roots, acceptance, declarations);
        var sizes = Parse(formatted);
        AssertSize(sizes, "reverse_dependency_index", 4);
        AssertSize(sizes, "focused_evidence_parsed_roots", 1);
        AssertSize(sizes, "acceptance_test_class_sources", 1);
        AssertSize(sizes, "focused_evidence_declaration_facts", 1);

        using var accounting = GoalSnapshotByteAccounting.Begin();
        var output = AsyncLocalConsoleRouter.Capture(() => ConductorTickPusher.Publish(
            new BatchTickSummary(7, 0, 0, 0, 0, 0, WatchSleeping: false), accounting, null, pendingReadWork: false));
        var emitted = Assert.Single(output.Split('\n').Where(line => line.StartsWith("SOURCE_CACHE_SIZES tick=7 ")));
        var emittedSizes = Parse(emitted);
        foreach (var field in sizes.Keys)
            Assert.True(emittedSizes.TryGetValue(field, out var value) && value >= 0, field);
        Assert.True(ConductProgressEventClassifier.TryClassify(emitted, out var eventKind, out _));
        Assert.Equal("source-cache-sizes", eventKind);
    }

    private static Dictionary<string, long> Parse(string line) =>
        line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(2)
            .Select(field => field.Split('=', 2))
            .Where(pair => pair[0] != "ts")
            .ToDictionary(pair => pair[0], pair => long.Parse(pair[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static void AssertSize(Dictionary<string, long> sizes, string name, int entries)
    {
        Assert.Equal(entries, sizes[name + "_entries"]);
        Assert.True(sizes[name + "_estimated_bytes"] > 0, name);
    }
}
