using Mcg.AgentOrchestrator.Infrastructure;
using static Mcg.AgentOrchestrator.Infrastructure.GoalAcceptanceVerifier;

public sealed class FocusedEvidenceBareSelectorIndexTests : IDisposable
{
    private const string Project = "Suite.Tests.csproj";
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    public FocusedEvidenceBareSelectorIndexTests()
    {
        File.WriteAllText(Path.Combine(_root, Project), "<Project />");
        for (var i = 0; i < 30; i++)
            Write($"Case{i:D2}", $"namespace Suite; class Case{i:D2} {{ [Xunit.Fact] public void Run{i:D2}() {{ }} }}");
        Write("Global", "class Probe { [Xunit.Fact] public void probe() {} }");
        Write("Other", "namespace Alpha; class Probe {}");
        Write("Nested", "namespace Suite.Outer; class Outer { class Inner { [Xunit.Fact] public void Execute() {} } }");
        Write("Duplicates", "class B { [Fact] void Shared() {} } class A { [Fact] void Shared() {} }");
    }

    private void Write(string name, string source) => File.WriteAllText(Path.Combine(_root, name + ".cs"), source);

    [Fact]
    public void ManySelectorsShareTextAndDeclarationsAcrossOwnerDiscovery()
    {
        var texts = new Dictionary<string, int>();
        var snapshots = new Dictionary<string, string>();
        var facts = new Dictionary<string, int>();
        var enumerations = 0;
        var index = new FocusedEvidenceSourceIndex(_root,
            (tree, project) =>
            {
                enumerations++;
                return FocusedEvidenceRequestResolver.EnumerateFocusedEvidenceSourceFiles(tree, project);
            },
            (path, tree) =>
            {
                facts[path] = facts.GetValueOrDefault(path) + 1;
                return FocusedEvidenceDeclarationFactStore.Current.ReadSnapshot(path, tree, snapshots[path]);
            },
            path =>
            {
                texts[path] = texts.GetValueOrDefault(path) + 1;
                return snapshots[path] = File.ReadAllText(path);
            });
        using var parses = FocusedEvidenceParsedRootCache.Observe(_root);
        for (var i = 0; i < 30; i++)
        {
            var method = $"Run{i:D2}";
            Assert.True(FocusedEvidenceRequestResolver.TryResolveFocusedEvidenceSelection(
                _root, Project, method, method, out var token, out _, index));
            Assert.Equal($"FullyQualifiedName=Suite.Case{i:D2}&Name~{method}", token.CanonicalToken);
        }

        Assert.Equal(new[] { "Alpha" }, Resolve(index, "probe").Selection.OtherMethodOwnerNamespaces);
        Assert.Equal("FullyQualifiedName=Suite.Outer.Outer+Inner&Name~Execute", Resolve(index, "Execute").Selection.CanonicalToken);
        Assert.True(Resolve(index, "Case").Success);
        Assert.EndsWith("candidates: A, B", Resolve(index, "Shared").Rejection.Detail);
        Assert.False(Resolve(index, "Missing").Success);
        Assert.Equal(1, enumerations);
        var paths = Directory.GetFiles(_root, "*.cs");
        Assert.Equal(34, paths.Length);
        Assert.All(paths, path =>
        {
            Assert.Equal(1, texts[path]);
            Assert.Equal(1, facts[path]);
            Assert.InRange(parses.CountFor(path), 0L, 1L);
        });
    }

    [Fact]
    public void SharedIndexMatchesFreshSelectionsAndRejections()
    {
        var shared = new FocusedEvidenceSourceIndex(_root);
        foreach (var selector in new[] { "Case", "Run01", "probe", "Missing", "Shared" })
        {
            var actual = Resolve(shared, selector);
            var expected = Resolve(new FocusedEvidenceSourceIndex(_root), selector);
            Assert.Equal(expected.Success, actual.Success);
            Assert.Equal(expected.Rejection, actual.Rejection);
            if (actual.Success)
            {
                Assert.Equal(expected.Selection.OtherMethodOwnerNamespaces, actual.Selection.OtherMethodOwnerNamespaces);
                Assert.Equal(expected.Selection with { OtherMethodOwnerNamespaces = null },
                    actual.Selection with { OtherMethodOwnerNamespaces = null });
            }
            else
                Assert.Null(actual.Selection);
        }

        Assert.Equal("FullyQualifiedName~Case", Resolve(shared, "Case").Selection.CanonicalToken);
        Assert.Equal("FullyQualifiedName=Suite.Case01&Name~Run01", Resolve(shared, "Run01").Selection.CanonicalToken);
        Assert.Equal("FullyQualifiedName=Probe&Name~probe", Resolve(shared, "probe").Selection.CanonicalToken);
        Assert.Equal(new FocusedEvidenceRejection(FocusedEvidenceRejectionCode.UnresolvableSelection, "Missing",
            $"focused evidence selection 'Missing' does not resolve to a class or method in {ProjectLabel(Project)}"),
            Resolve(shared, "Missing").Rejection);
        Assert.EndsWith("candidates: A, B", Resolve(shared, "Shared").Rejection.Detail);
    }

    private static (bool Success, FocusedEvidenceFilterToken Selection, FocusedEvidenceRejection Rejection)
        Resolve(FocusedEvidenceSourceIndex index, string selector)
    {
        var success = FocusedEvidenceBareSelectorResolution.TryResolve(
            index, Project, selector, selector, out var selection, out var rejection);
        return (success, selection, rejection);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
